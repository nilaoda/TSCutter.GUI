using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.Core.TransportStream.Processing;

namespace TSCutter.Core.TransportStream.Repair;

public sealed partial class TsTimelineRepairService
{
    private const int PacketSize = TsStreamAnalyzer.PacketSize;
    private const int ReadPacketCount = 32_768;
    private const long BoundaryThreshold90k = TsPcrCadence.BoundaryThreshold90k;
    private const long PairMinimumTolerance90k = 9_000;
    private const double MaximumPairedDurationSeconds = 120;
    private const int MinimumDriftIntervals = 20;

    public async Task<TsTimelineRepairAnalysis> AnalyzeAsync(
        string filePath,
        TsCheckResult? existingCheckResult = null,
        IProgress<TsTimelineRepairProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool joinClockSwitches = true)
    {
        var fullPath = Path.GetFullPath(filePath);
        var layout = await Task.Run(() => TsSourceFiles.DetectLayout(fullPath, cancellationToken, Math.Max(0, existingCheckResult?.SyncOffset ?? 0)), cancellationToken).ConfigureAwait(false);
        if (layout.PacketSize != 0) layout.EnsureSupported(standardOnly: true);
        var fileSize = new FileInfo(fullPath).Length;
        var stopwatch = Stopwatch.StartNew();
        var checkResult = existingCheckResult;
        var performsBaseAnalysis = checkResult is null ||
                                   !Path.GetFullPath(checkResult.FilePath).Equals(fullPath, PathComparison) ||
                                   checkResult.FileSize != fileSize || checkResult.WasCancelled;
        if (performsBaseAnalysis)
        {
            var analyzerProgress = progress is null
                ? null
                : new Progress<TsCheckProgress>(value => progress.Report(new TsTimelineRepairProgress(
                    value.BytesScanned / 2, fileSize, value.BytesPerSecond, value.Elapsed, false)));
            var analyzer = new TsStreamAnalyzer();
            checkResult = await TsSourceFiles.AnalyzeAsync(
                analyzer, fullPath, analyzerProgress, cancellationToken,
                new TsStreamAnalyzeOptions
                {
                    Features = TsStreamAnalyzeFeatures.ContinuityValidation |
                               TsStreamAnalyzeFeatures.TimestampValidation |
                               TsStreamAnalyzeFeatures.DetailedEvents
                }).ConfigureAwait(false);
        }

        var finalCheckResult = checkResult!;
        if (finalCheckResult.SyncOffset < 0)
            throw new TsTimelineRepairException(TsTimelineRepairErrorCode.NoSync);

        finalCheckResult.PacketLayout.EnsureSupported(standardOnly: true);
        var samples = await CollectPcrSamplesAsync(
            fullPath, finalCheckResult.SyncOffset, fileSize, performsBaseAnalysis,
            stopwatch, progress, cancellationToken)
            .ConfigureAwait(false);
        return BuildAnalysisFromPcrSamples(fullPath, finalCheckResult, samples, joinClockSwitches);
    }

    // 多源修复的参考源会在主扫描中同时收集 PCR 样本，因此不能再从网络盘单独读取一遍。
    // 这里复用同一套候选判定逻辑，在主扫描完成后从已收集的样本构造时间轴方案。
    internal static TsTimelineRepairAnalysis BuildAnalysisFromPcrSamples(
        string filePath,
        TsCheckResult checkResult,
        IReadOnlyDictionary<int, List<PcrSample>> samples,
        bool joinClockSwitches = true)
    {
        var fullPath = Path.GetFullPath(filePath);
        checkResult.PacketLayout.EnsureSupported(standardOnly: true);
        var analysis = new TsTimelineRepairAnalysis
        {
            FilePath = fullPath,
            FileSize = checkResult.FileSize,
            SyncOffset = checkResult.SyncOffset,
            CheckResult = checkResult
        };
        foreach (var pair in samples)
        {
            var hasSwitches = BuildPidPlan(pair.Key, pair.Value, checkResult, analysis, joinClockSwitches);
            var valid = ValidatePidPlan(pair.Key, pair.Value, analysis);
            // 含时钟切换的方案没有通过预演时，退回只处理各个独立异常的方案。
            if (!valid && hasSwitches)
            {
                analysis.KeptGaps.RemoveAll(item => item.PcrPid == pair.Key);
                BuildPidPlan(pair.Key, pair.Value, checkResult, analysis, false);
                valid = ValidatePidPlan(pair.Key, pair.Value, analysis);
            }
            // 方案已移除时按原始时钟换算保留缺口的位置。
            if (!valid)
                ValidatePidPlan(pair.Key, pair.Value, analysis);
        }
        analysis.Issues.Sort(static (left, right) => left.StartPacket.CompareTo(right.StartPacket));
        return analysis;
    }

    /// <summary>目标与源文件相同时抛出 <see cref="TsTimelineRepairErrorCode.OutputMatchesSource"/>；宿主须在创建输出之前调用。</summary>
    public static void ValidateOutputPath(TsTimelineRepairAnalysis analysis, string outputPath)
    {
        if (Path.GetFullPath(analysis.FilePath).Equals(Path.GetFullPath(outputPath), PathComparison))
            throw new TsTimelineRepairException(TsTimelineRepairErrorCode.OutputMatchesSource);
    }

    /// <summary>
    /// 按分析结果写出修复后的文件。输出由 <paramref name="openOutput"/> 在输入检查通过后才打开，写完即关闭；
    /// 本方法不创建或删除文件，失败或取消后由宿主清理。<paramref name="outputPath"/> 用于核对目标并写入结果。
    /// </summary>
    public async Task<TsTimelineRepairResult> RepairAsync(
        TsTimelineRepairAnalysis analysis,
        string outputPath,
        Func<Stream> openOutput,
        bool synchronizePtsDts,
        IProgress<TsTimelineRepairProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sourcePath = Path.GetFullPath(analysis.FilePath);
        var sourceLayout = await Task.Run(() => TsSourceFiles.DetectLayout(sourcePath, cancellationToken, Math.Max(0, analysis.CheckResult.SyncOffset)), cancellationToken).ConfigureAwait(false);
        sourceLayout.EnsureSupported(standardOnly: true);
        var targetPath = Path.GetFullPath(outputPath);
        ValidateOutputPath(analysis, targetPath);
        if (!File.Exists(sourcePath) || new FileInfo(sourcePath).Length != analysis.FileSize)
            throw new TsTimelineRepairException(TsTimelineRepairErrorCode.SourceChanged);

        var stopwatch = Stopwatch.StartNew();
        var readBufferSize = PacketSize * ReadPacketCount;
        var buffer = ArrayPool<byte>.Shared.Rent(readBufferSize + PacketSize);
        var pcrStates = new Dictionary<int, OutputPcrState>();
        var streamSegments = BuildStreamSegmentMap(analysis);
        var lastTimestamps = new Dictionary<int, long>();
        long bytesProcessed = 0;
        long packetIndex = 0;
        long rewrittenPcrCount = 0;
        long rewrittenTimestampCount = 0;
        var remainingErrors = 0;
        var remainingWarnings = 0;
        var buffered = 0;
        try
        {
            await using var input = MediaFileUtil.OpenRead(
                sourcePath,
                buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan);
            cancellationToken.ThrowIfCancellationRequested();
            await using var output = openOutput();

            if (analysis.SyncOffset > 0)
            {
                var prefix = new byte[analysis.SyncOffset];
                await input.ReadExactlyAsync(prefix, cancellationToken).ConfigureAwait(false);
                await output.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
                bytesProcessed += prefix.Length;
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 固定读取 188 的整数倍，并保留最多 187 字节尾部，不能使用池化数组的实际容量
                // 作为块大小；ArrayPool 可能返回更大的数组，末块补齐时会因此越界。
                var read = await input.ReadAsync(buffer.AsMemory(buffered, readBufferSize), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    break;
                buffered += read;
                var completeBytes = buffered / PacketSize * PacketSize;

                for (var offset = 0; offset < completeBytes; offset += PacketSize, packetIndex++)
                {
                    var packet = buffer.AsSpan(offset, PacketSize);
                    if (packet[0] != 0x47)
                        throw new TsTimelineRepairException(TsTimelineRepairErrorCode.SyncLost, packetIndex);
                    var pid = ((packet[1] & 0x1F) << 8) | packet[2];
                    var transportError = (packet[1] & 0x80) != 0;
                    if (!transportError && TsTimestampFieldCodec.TryReadPcr(
                            packet, out var rawPcr90k, out var pcrOffset, out var discontinuity))
                    {
                        var state = GetOutputPcrState(pcrStates, pid);
                        var unwrapped = TsTimestampFieldCodec.UnwrapTimestamp(
                            rawPcr90k, state.LastRawPcr90k, state.WrapOffset90k);
                        state.LastRawPcr90k = rawPcr90k;
                        state.WrapOffset90k = unwrapped - rawPcr90k;
                        var correction = FindCorrection(analysis.Segments, pid, packetIndex);
                        var corrected = unwrapped + correction;
                        if (correction % TimestampWrap != 0)
                        {
                            TsTimestampFieldCodec.WritePcrBase(
                                packet.Slice(pcrOffset, 5), corrected);
                            rewrittenPcrCount++;
                        }
                        ValidateOutputPcr(state, corrected, discontinuity,
                            ref remainingErrors, ref remainingWarnings);
                    }

                    // TEI 包的 payload 已被发送端标记为不可靠；即使字节形状恰好像 PES，也不能改写其中的时间戳。
                    if (!transportError && synchronizePtsDts && streamSegments.TryGetValue(pid, out var segments))
                        rewrittenTimestampCount += PatchPacketTimestamps(packet, packetIndex, pid, segments, lastTimestamps);
                }

                await output.WriteAsync(buffer.AsMemory(0, completeBytes), cancellationToken).ConfigureAwait(false);
                bytesProcessed += completeBytes;
                buffered -= completeBytes;
                if (buffered > 0)
                    buffer.AsSpan(completeBytes, buffered).CopyTo(buffer);
                progress?.Report(new TsTimelineRepairProgress(
                    bytesProcessed, analysis.FileSize,
                    bytesProcessed / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds), stopwatch.Elapsed, true));
            }

            // 源文件尾部若有非完整 TS 数据则保持原样；分析器会继续将其报告为残缺尾包。
            if (buffered > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, buffered), cancellationToken).ConfigureAwait(false);
                bytesProcessed += buffered;
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new TsTimelineRepairResult
        {
            OutputPath = targetPath,
            FileSize = bytesProcessed,
            RepairedIssueCount = analysis.RepairableIssueCount,
            RewrittenPcrCount = rewrittenPcrCount,
            RewrittenTimestampCount = rewrittenTimestampCount,
            RemainingPcrErrorCount = remainingErrors,
            RemainingPcrWarningCount = remainingWarnings,
            Elapsed = stopwatch.Elapsed
        };
    }

    public static long GetVirtualTimestampCorrection90k(
        TsTimelineRepairAnalysis analysis,
        int pcrPid,
        long packetIndex)
    {
        long correction = 0;
        foreach (var segment in analysis.Segments)
        {
            if (!segment.AffectsStreamTimestamps || segment.PcrPid != pcrPid ||
                packetIndex < segment.StartPacket ||
                packetIndex >= segment.EndPacketExclusive)
            {
                continue;
            }
            correction += GetTimestampCorrection(segment, packetIndex);
        }
        return correction;
    }

    /// <summary>
    /// 在其他工具的单遍输出管线中复用时间轴修复规则。调用方负责先把辅助包换算到
    /// 参考源原始时钟，再按该包在参考文件中的目标位置调用本类，避免重复应用校正量。
    /// </summary>
    internal sealed class OutputPacketRewriter
    {
        private readonly TsTimelineRepairAnalysis _analysis;
        private readonly List<TsTimelineCorrectionSegment> _segments;
        private readonly Dictionary<int, List<TsTimelineCorrectionSegment>> _streamSegments;
        private readonly Dictionary<int, OutputPcrState> _pcrStates = [];
        private readonly Dictionary<int, long> _lastTimestamps = [];

        public OutputPacketRewriter(
            TsTimelineRepairAnalysis analysis,
            IReadOnlyList<(int Pid, long StartOffset, long EndOffset)>? replacedRanges = null)
        {
            _analysis = analysis;
            _segments = analysis.Segments.Where(segment =>
            {
                var startAnchorOffset = analysis.SyncOffset + segment.StartAnchorPacket * PacketSize;
                var startBoundaryOffset = analysis.SyncOffset + segment.StartPacket * PacketSize;
                var endBoundaryOffset = segment.EndPacketExclusive == long.MaxValue
                    ? long.MaxValue
                    : analysis.SyncOffset + segment.EndPacketExclusive * PacketSize;
                return replacedRanges is null || !replacedRanges.Any(range =>
                    range.Pid == segment.PcrPid &&
                    (IsInsideReplacedRange(startAnchorOffset, range) ||
                     IsInsideReplacedRange(startBoundaryOffset, range) ||
                     IsInsideReplacedRange(endBoundaryOffset, range)));
            }).ToList();
            // 若大段内容缺失本身造成 PCR 跨越，补回完整内容已经消除了该断点。
            // PCR 异常由前后两个采样点共同确定；整段替换只覆盖前置锚点时，原校正也
            // 已经失效。段首、前置锚点和渐进漂移闭合端都要判断，避免重复校正在接缝
            // 处制造反向跳变。补段边界采用闭区间，与输出替换计划的边界语义一致。
            _streamSegments = BuildStreamSegmentMap(analysis, _segments);
        }

        private static bool IsInsideReplacedRange(
            long boundaryOffset,
            (int Pid, long StartOffset, long EndOffset) range) =>
            boundaryOffset >= range.StartOffset && boundaryOffset <= range.EndOffset;

        public int RepairedIssueCount => _segments.Count;
        public long RewrittenPcrCount { get; private set; }
        public long RewrittenTimestampCount { get; private set; }
        public int RemainingPcrErrorCount { get; private set; }
        public int RemainingPcrWarningCount { get; private set; }

        public void ProcessPacket(
            Span<byte> packet,
            long referenceFileOffset,
            bool applyPcrCorrection,
            bool applyTimestampCorrection)
        {
            if (packet[0] != 0x47 || (packet[1] & 0x80) != 0)
                return;

            var packetIndex = Math.Max(
                0, (referenceFileOffset - _analysis.SyncOffset) / PacketSize);
            var pid = ((packet[1] & 0x1F) << 8) | packet[2];
            if (TsTimestampFieldCodec.TryReadPcr(
                    packet, out var rawPcr90k, out var pcrOffset, out var discontinuity))
            {
                var state = GetOutputPcrState(_pcrStates, pid);
                var unwrapped = TsTimestampFieldCodec.UnwrapTimestamp(
                    rawPcr90k, state.LastRawPcr90k, state.WrapOffset90k);
                state.LastRawPcr90k = rawPcr90k;
                state.WrapOffset90k = unwrapped - rawPcr90k;
                var correction = applyPcrCorrection
                    ? FindCorrection(_segments, pid, packetIndex)
                    : 0;
                var corrected = unwrapped + correction;
                if (correction % TimestampWrap != 0)
                {
                    TsTimestampFieldCodec.WritePcrBase(packet.Slice(pcrOffset, 5), corrected);
                    RewrittenPcrCount++;
                }
                var errors = RemainingPcrErrorCount;
                var warnings = RemainingPcrWarningCount;
                ValidateOutputPcr(state, corrected, discontinuity, ref errors, ref warnings);
                RemainingPcrErrorCount = errors;
                RemainingPcrWarningCount = warnings;
            }

            if (applyTimestampCorrection && _streamSegments.TryGetValue(pid, out var segments))
                RewrittenTimestampCount += PatchPacketTimestamps(packet, packetIndex, pid, segments, _lastTimestamps);
        }
    }

    private static async Task<Dictionary<int, List<PcrSample>>> CollectPcrSamplesAsync(
        string filePath,
        long syncOffset,
        long fileSize,
        bool followsBaseAnalysis,
        Stopwatch stopwatch,
        IProgress<TsTimelineRepairProgress>? progress,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, List<PcrSample>>();
        var states = new Dictionary<int, InputPcrState>();
        var pendingDiscontinuities = new HashSet<int>();
        var buffer = ArrayPool<byte>.Shared.Rent(PacketSize * ReadPacketCount + PacketSize);
        var buffered = 0;
        long packetIndex = 0;
        try
        {
            await using var stream = MediaFileUtil.OpenRead(
                filePath,
                buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan);
            stream.Position = Math.Max(0, syncOffset);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(buffer.AsMemory(buffered, buffer.Length - buffered), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    break;
                buffered += read;
                var completeBytes = buffered / PacketSize * PacketSize;
                for (var offset = 0; offset < completeBytes; offset += PacketSize, packetIndex++)
                {
                    var packet = buffer.AsSpan(offset, PacketSize);
                    if (packet[0] != 0x47)
                        throw new TsTimelineRepairException(TsTimelineRepairErrorCode.SyncLost, packetIndex);
                    // 不采信 TEI 或非法 adaptation field 中的时钟与切换标志。
                    if ((packet[1] & 0x80) != 0 ||
                        (packet[3] & 0x20) != 0 && packet[4] > 183)
                        continue;
                    var hasPcr = TsTimestampFieldCodec.TryReadPcr(
                        packet, out var rawPcr90k, out _, out var discontinuity);
                    if (!hasPcr && !discontinuity)
                        continue;
                    var pid = ((packet[1] & 0x1F) << 8) | packet[2];
                    if (discontinuity)
                        pendingDiscontinuities.Add(pid);
                    if (!hasPcr)
                        continue;
                    // 切换标记可以先于 PCR 出现在同 PID 的非 PCR 包中，只传递给随后第一个样本。
                    discontinuity |= pendingDiscontinuities.Remove(pid);
                    if (!states.TryGetValue(pid, out var state))
                    {
                        state = new InputPcrState();
                        states[pid] = state;
                        result[pid] = [];
                    }
                    var unwrapped = TsTimestampFieldCodec.UnwrapTimestamp(
                        rawPcr90k, state.LastRawPcr90k, state.WrapOffset90k);
                    state.LastRawPcr90k = rawPcr90k;
                    state.WrapOffset90k = unwrapped - rawPcr90k;
                    result[pid].Add(new PcrSample(packetIndex, unwrapped, discontinuity,
                        TsTimestampFieldCodec.ReadDecodeTimestamp90k(packet, unwrapped)));
                }

                buffered -= completeBytes;
                if (buffered > 0)
                    buffer.AsSpan(completeBytes, buffered).CopyTo(buffer);
                var bytesRead = Math.Min(fileSize, syncOffset + packetIndex * PacketSize);
                var progressBytes = followsBaseAnalysis
                    ? fileSize / 2 + bytesRead / 2
                    : bytesRead;
                progress?.Report(new TsTimelineRepairProgress(
                    progressBytes, fileSize,
                    bytesRead / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds), stopwatch.Elapsed, false));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return result;
    }

    /// <summary>返回方案中是否含有时钟切换。</summary>
    private static bool BuildPidPlan(
        int pid,
        List<PcrSample> samples,
        TsCheckResult checkResult,
        TsTimelineRepairAnalysis analysis,
        bool allowSwitches)
    {
        if (samples.Count < 3)
            return false;
        var intervals = new List<long>(samples.Count - 1);
        for (var index = 1; index < samples.Count; index++)
        {
            var clockDelta = samples[index].Pcr90k - samples[index - 1].Pcr90k;
            if (!samples[index].Discontinuity && clockDelta > 0 && clockDelta < 45_000)
                intervals.Add(clockDelta);
        }
        intervals.Sort();
        if (!TsPcrCadence.TryGetInterval(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(intervals),
                out var interval90k))
            return false;
        MarkTransportDamageIntervals(pid, samples, checkResult);
        var boundaries = new List<int>();
        // PCR 与同包 DTS 一起正向跨越的点：单独出现时按真实媒体缺口保留，不作为修复边界；
        // 只有紧跟在一次倒退之后、并恰好抵消它时，才是时钟恢复到原时间线的位置，用来结束前面的修正区间。
        HashSet<int>? forwardGaps = null;
        for (var index = 1; index < samples.Count; index++)
        {
            if (samples[index].Discontinuity)
                continue;
            if (Math.Abs(GetIntervalError(samples, index, interval90k)) >= BoundaryThreshold90k)
                boundaries.Add(index);
            else if (IsSynchronizedForwardGap(samples, index, interval90k))
            {
                boundaries.Add(index);
                (forwardGaps ??= []).Add(index);
            }
        }
        var jumps = CollectClockJumps(samples, interval90k);
        if (jumps is null)
            return false;
        var switches = allowSwitches
            ? AddClockSwitches(pid, samples, jumps, interval90k, checkResult, analysis)
            : [];
        // 部分广播流在规则采样之间还插入短 PCR，按中位周期累计会有系统性偏差。
        // 正常短间隔的均值仅用于估计回溯的不确定度，不用包速率推断时钟。
        long normalSum = 0;
        var normalCount = 0;
        var upperNormalInterval = interval90k + Math.Max(90, interval90k / 20);
        foreach (var interval in intervals)
        {
            if (interval > upperNormalInterval)
                break;
            normalSum += interval;
            normalCount++;
        }
        var cadenceBias90k = Math.Abs(interval90k - normalSum / (double)normalCount);
        var recovered = new HashSet<int>();
        var nextSwitch = 0;
        var lastBoundary = 0;
        var nextDiscontinuity = 0;
        for (var boundaryIndex = 0; boundaryIndex < boundaries.Count; boundaryIndex++)
        {
            var first = boundaries[boundaryIndex];
            while (nextSwitch < switches.Count && switches[nextSwitch].End < first)
                lastBoundary = Math.Max(lastBoundary, switches[nextSwitch++].End);
            if (nextSwitch < switches.Count && first >= switches[nextSwitch].Start)
                continue;
            if (forwardGaps?.Contains(first) == true)
                continue;
            var firstError = GetIntervalError(samples, first, interval90k);
            var paired = -1;
            if (boundaryIndex + 1 < boundaries.Count)
            {
                var candidate = boundaries[boundaryIndex + 1];
                var estimatedDuration = (candidate - first) * interval90k / 90_000.0;
                // 同步正向跨越只能闭合一次倒退：按它的实际跨越量参与配对。
                var recovery = forwardGaps?.Contains(candidate) == true;
                var candidateError = recovery
                    ? firstError < 0 ? samples[candidate].Pcr90k - samples[candidate - 1].Pcr90k - interval90k : 0
                    : GetIntervalError(samples, candidate, interval90k);
                var tolerance = Math.Max(PairMinimumTolerance90k,
                    Math.Max(Math.Abs(firstError), Math.Abs(candidateError)) * 0.05);
                // 只配对相邻边界，不能跨过其他独立异常寻找远处的闭合点。普通配对限于 MaximumPairedDurationSeconds；
                // PCR 与 DTS 一起回到原时间线的恢复点本身就是闭合证据，偏移持续多久都按恢复处结束。
                if ((nextSwitch >= switches.Count || candidate < switches[nextSwitch].Start) &&
                    (estimatedDuration <= MaximumPairedDurationSeconds || recovery) &&
                    Math.Sign(firstError) != Math.Sign(candidateError) &&
                    Math.Abs(firstError + candidateError) <= tolerance &&
                    !HasUncertainInterval(samples, first, candidate) &&
                    IsStableTemporaryOffset(samples, first, candidate, interval90k, tolerance))
                    paired = candidate;
            }

            if (paired > first)
            {
                AddInterpolatedSegment(pid, samples, first, paired,
                    TsTimelineIssueKind.TemporaryPcrOffset, firstError,
                    checkResult, analysis);
                recovered.Add(paired);
                boundaryIndex++;
                lastBoundary = paired;
                continue;
            }

            if (TryFindDriftStart(samples, interval90k, cadenceBias90k,
                    first, lastBoundary + 1, out var driftStart))
            {
                AddInterpolatedSegment(pid, samples, driftStart, first,
                    TsTimelineIssueKind.GradualPcrDrift, firstError,
                    checkResult, analysis);
                lastBoundary = first;
                continue;
            }

            // 下一显式边界只向前查找一次，避免每个持续段反复扫描文件余下样本。
            if (nextDiscontinuity >= 0 && nextDiscontinuity <= first)
                nextDiscontinuity = samples.FindIndex(first + 1, static sample => sample.Discontinuity);
            AddPersistentSegment(pid, samples, first, nextDiscontinuity, firstError,
                HasMatchingTimestampIssue(checkResult, pid, samples[first].PacketIndex, samples[first].PacketIndex, firstError),
                analysis);
            lastBoundary = first;
        }

        nextSwitch = 0;
        foreach (var jump in jumps)
        {
            while (nextSwitch < switches.Count && switches[nextSwitch].End < jump.Index)
                nextSwitch++;
            if (jump.Kept && jump.Error90k >= LongGapThreshold90k && !recovered.Contains(jump.Index) &&
                (nextSwitch >= switches.Count || jump.Index < switches[nextSwitch].Start))
                analysis.KeptGaps.Add(new TsTimelineKeptGap
                {
                    PcrPid = pid, PacketIndex = samples[jump.Index].PacketIndex, GapSeconds = jump.Error90k / 90_000.0
                });
        }
        return switches.Count > 0;
    }

    private static long GetIntervalError(List<PcrSample> samples, int index, long interval90k)
    {
        var clockDelta = samples[index].Pcr90k - samples[index - 1].Pcr90k;
        // 丢包会同时丢掉中间 PCR；长正向间隔不能作为压缩缺失内容的依据。
        if (clockDelta >= interval90k + BoundaryThreshold90k && samples[index].TransportDamage)
            return 0;
        // PCR 和同包 DTS 一起正向跨越时，可能只是缺少采样或媒体内容，不能压缩时间。
        if (clockDelta >= interval90k + BoundaryThreshold90k &&
            samples[index].DecodeTimestamp90k is { } dts &&
            samples[index - 1].DecodeTimestamp90k is { } previousDts &&
            Math.Abs(dts - previousDts - clockDelta) <= 90)
            return 0;
        return clockDelta - interval90k;
    }

    /// <summary>
    /// PCR 与同包 DTS 一起正向跨越（<see cref="GetIntervalError"/> 因此按媒体缺口记为 0），且区间内没有传输损伤。
    /// </summary>
    private static bool IsSynchronizedForwardGap(List<PcrSample> samples, int index, long interval90k)
    {
        var clockDelta = samples[index].Pcr90k - samples[index - 1].Pcr90k;
        return clockDelta >= interval90k + BoundaryThreshold90k && !samples[index].TransportDamage &&
               samples[index].DecodeTimestamp90k is { } dts && samples[index - 1].DecodeTimestamp90k is { } previousDts &&
               Math.Abs(dts - previousDts - clockDelta) <= 90;
    }

    private static void MarkTransportDamageIntervals(int pid, List<PcrSample> samples, TsCheckResult checkResult)
    {
        List<TsCheckEvent>? damage = null;
        foreach (var item in checkResult.Events)
        {
            if (!item.Type.IsTransportDamage())
                continue;
            var related = item.Pid < 0 || item.Pid == pid;
            if (!related)
                foreach (var program in checkResult.Programs.Values)
                    if (program.PcrPid == pid && program.Streams.ContainsKey(item.Pid))
                    {
                        related = true;
                        break;
                    }
            if (related)
                (damage ??= []).Add(item);
        }
        if (damage is null && checkResult.OmittedEventCount == 0)
            return;
        damage?.Sort(static (left, right) => left.StartPacket.CompareTo(right.StartPacket));
        var next = 0;
        long damagedThrough = -1;
        for (var index = 1; index < samples.Count; index++)
        {
            var sample = samples[index];
            while (damage is not null && next < damage.Count && damage[next].StartPacket <= sample.PacketIndex)
            {
                var item = damage[next++];
                damagedThrough = Math.Max(damagedThrough, Math.Max(item.StartPacket, item.EndPacket));
            }
            // 详情被截断时无法排除未记录的丢包，保守地保留正向缺口。
            if (damagedThrough > samples[index - 1].PacketIndex || checkResult.OmittedEventCount > 0)
                samples[index] = sample with { TransportDamage = true };
        }
    }

    private static bool HasUncertainInterval(List<PcrSample> samples, int start, int end)
    {
        for (var index = start; index <= end; index++)
            if (samples[index].Discontinuity || samples[index].TransportDamage)
                return true;
        return false;
    }

    private static bool IsStableTemporaryOffset(
        List<PcrSample> samples, int start, int end, long interval90k, double tolerance)
    {
        long accumulated = 0;
        for (var index = start + 1; index < end; index++)
        {
            accumulated += GetIntervalError(samples, index, interval90k);
            if (Math.Abs(accumulated) > tolerance)
                return false;
        }
        return true;
    }

    /// <summary>预演方案，同时把各问题和缺口的位置换算到修正后的时间线。方案会新增时钟异常时将其移除并返回 false。</summary>
    private static bool ValidatePidPlan(int pid, List<PcrSample> samples, TsTimelineRepairAnalysis analysis)
    {
        var segments = analysis.Segments.Where(item => item.PcrPid == pid).ToList();
        var issues = analysis.Issues.Where(item => item.PcrPid == pid).ToList();
        var gaps = analysis.KeptGaps.Where(item => item.PcrPid == pid).ToList();
        if (segments.Count == 0 && gaps.Count == 0)
            return true;
        var lastPacket = samples[^1].PacketIndex;
        var times = new Dictionary<long, double>();
        foreach (var issue in issues)
        {
            times[issue.StartPacket] = 0;
            times[Math.Min(issue.EndPacket, lastPacket)] = 0;
        }
        foreach (var gap in gaps)
            times[gap.PacketIndex] = 0;
        // 显式不连续标记之后的时钟与之前无关，位置从标记前接着计算。
        long timeOrigin = samples[0].Pcr90k, previousTime = 0;
        segments.Sort(static (left, right) => left.StartPacket.CompareTo(right.StartPacket));
        var nextSegment = 0;
        long constantCorrection = 0, constantTimestampCorrection = 0;
        // 常量段只在开始/结束边界更新累计值，持续到文件末尾的段不占用结束队列。
        var endingConstants = new PriorityQueue<TsTimelineCorrectionSegment, long>();
        List<TsTimelineCorrectionSegment>? interpolated = null;
        long? mediaOffset = null;
        long? previousCorrected = null;
        for (var index = 0; index < samples.Count; index++)
        {
            var sample = samples[index];
            while (endingConstants.TryPeek(out _, out var end) && end <= sample.PacketIndex)
            {
                var segment = endingConstants.Dequeue();
                constantCorrection -= segment.ConstantOffset90k;
                if (segment.AffectsStreamTimestamps)
                    constantTimestampCorrection -= segment.ConstantOffset90k;
            }
            while (nextSegment < segments.Count && segments[nextSegment].StartPacket <= sample.PacketIndex)
            {
                var segment = segments[nextSegment++];
                if (segment.EndPacketExclusive <= sample.PacketIndex)
                    continue;
                if (segment.UseInterpolation)
                {
                    (interpolated ??= []).Add(segment);
                    continue;
                }
                constantCorrection += segment.ConstantOffset90k;
                if (segment.AffectsStreamTimestamps)
                    constantTimestampCorrection += segment.ConstantOffset90k;
                if (segment.EndPacketExclusive != long.MaxValue)
                    endingConstants.Enqueue(segment, segment.EndPacketExclusive);
            }
            long correction = constantCorrection, timestampCorrection = constantTimestampCorrection;
            // 只遍历当前有效的渐进段；构造方案时已禁止渐进段互相重叠。
            for (var active = (interpolated?.Count ?? 0) - 1; active >= 0; active--)
            {
                var segment = interpolated![active];
                if (segment.EndPacketExclusive <= sample.PacketIndex)
                {
                    interpolated.RemoveAt(active);
                    continue;
                }
                var value = segment.GetCorrection90k(sample.PacketIndex);
                correction += value;
                if (segment.AffectsStreamTimestamps)
                    timestampCorrection += value;
            }
            var corrected = sample.Pcr90k + correction;
            if (sample.Discontinuity)
            {
                mediaOffset = null;
                timeOrigin = corrected - previousTime;
            }
            previousTime = corrected - timeOrigin;
            if (times.ContainsKey(sample.PacketIndex))
                times[sample.PacketIndex] = Math.Max(0, previousTime / 90_000.0);
            if (!sample.Discontinuity && previousCorrected is { } previous)
            {
                var rawDelta = sample.Pcr90k - samples[index - 1].Pcr90k;
                var correctedDelta = corrected - previous;
                if (correctedDelta < Math.Min(-90, rawDelta) || correctedDelta <= 0 && rawDelta > 0 ||
                    correctedDelta > Math.Max(45_000, rawDelta))
                {
                    Reject();
                    return false;
                }
            }
            if (sample.DecodeTimestamp90k is { } dts)
            {
                mediaOffset ??= dts - sample.Pcr90k;
                var rawError = Math.Abs(dts - sample.Pcr90k - mediaOffset.Value);
                var correctedError = Math.Abs(dts + timestampCorrection - corrected - mediaOffset.Value);
                if (correctedError > rawError + 90)
                {
                    Reject();
                    return false;
                }
            }
            previousCorrected = corrected;
        }
        foreach (var issue in issues)
        {
            issue.StartTimeSeconds = times[issue.StartPacket];
            issue.EndTimeSeconds = times[Math.Min(issue.EndPacket, lastPacket)];
        }
        foreach (var gap in gaps)
            gap.TimeSeconds = times[gap.PacketIndex];
        return true;

        void Reject()
        {
            // 使用已收集的样本预演，不再读取素材；不交付会新增时钟异常的自动方案。
            analysis.Segments.RemoveAll(item => item.PcrPid == pid);
            analysis.Issues.RemoveAll(item => item.PcrPid == pid);
        }
    }

    private static bool TryFindDriftStart(
        List<PcrSample> samples,
        long interval90k,
        double cadenceBias90k,
        int boundary,
        int minimumStart,
        out int start)
    {
        start = boundary;
        var boundaryError = GetIntervalError(samples, boundary, interval90k);
        if (boundary <= MinimumDriftIntervals || boundaryError == 0)
            return false;

        // 渐进漂移的每个 PCR 增量很小，录制抖动可能使个别增量短暂反号，不能要求整段
        // 逐点同号。向前累计“实际增量 - 正常增量”，寻找最能抵消末端跳变的位置；
        // 这样既能识别缓慢漂移，也不会把没有累计偏差的永久跳变误当成闭合区间。
        var accumulated = 0.0;
        var bestResidual = double.MaxValue;
        var bestStart = boundary;
        for (var index = boundary - 1; index >= minimumStart; index--)
        {
            if (samples[index].Discontinuity || samples[index].TransportDamage)
                break;
            var estimatedDuration = (boundary - index) * interval90k / 90_000.0;
            if (estimatedDuration > MaximumPairedDurationSeconds)
                break;
            accumulated += GetIntervalError(samples, index, interval90k);
            var count = boundary - index;
            if (count < MinimumDriftIntervals || Math.Sign(accumulated) == Math.Sign(boundaryError))
                continue;
            var residual = Math.Abs(accumulated + boundaryError);
            if (residual < bestResidual)
            {
                bestResidual = residual;
                bestStart = index;
            }
        }
        if (bestStart == boundary ||
            bestResidual > Math.Max(PairMinimumTolerance90k,
                Math.Abs(boundaryError) * 0.1 + cadenceBias90k * (boundary - bestStart + 1)))
        {
            return false;
        }
        start = bestStart;
        return true;
    }

    private static void AddInterpolatedSegment(
        int pid,
        List<PcrSample> samples,
        int startIndex,
        int endIndex,
        TsTimelineIssueKind kind,
        double boundaryError90k,
        TsCheckResult checkResult,
        TsTimelineRepairAnalysis analysis)
    {
        if (startIndex <= 0 || endIndex >= samples.Count || startIndex >= endIndex)
            return;
        var affectsTimestamps = HasMatchingTimestampIssue(
            checkResult, pid, samples[startIndex].PacketIndex, samples[endIndex].PacketIndex, boundaryError90k);
        var gradual = kind == TsTimelineIssueKind.GradualPcrDrift;
        var correctionPoints = gradual ? new TsTimelineCorrectionPoint[endIndex - startIndex + 2] : [];
        for (var index = startIndex - 1; gradual && index <= endIndex; index++)
        {
            // PCR 按采样序号构造目标时钟，包位置仅用于定位和跨包 PTS/DTS 插值。
            var ratio = (index - startIndex + 1) / (double)(endIndex - startIndex + 1);
            var expected = samples[startIndex - 1].Pcr90k +
                           (long)Math.Round((samples[endIndex].Pcr90k - samples[startIndex - 1].Pcr90k) * ratio);
            correctionPoints[index - startIndex + 1] =
                new TsTimelineCorrectionPoint(samples[index].PacketIndex, expected - samples[index].Pcr90k);
        }
        analysis.Segments.Add(new TsTimelineCorrectionSegment
        {
            PcrPid = pid,
            StartPacket = samples[startIndex].PacketIndex,
            EndPacketExclusive = samples[endIndex].PacketIndex,
            StartAnchorPacket = samples[startIndex - 1].PacketIndex,
            EndAnchorPacket = samples[endIndex].PacketIndex,
            ConstantOffset90k = gradual ? 0 : (long)Math.Round(-boundaryError90k),
            UseInterpolation = gradual,
            CorrectionPoints = correctionPoints,
            AffectsStreamTimestamps = affectsTimestamps
        });
        analysis.Issues.Add(new TsTimelineRepairIssue
        {
            Kind = kind,
            PcrPid = pid,
            StartPacket = samples[startIndex].PacketIndex,
            EndPacket = samples[endIndex].PacketIndex,
            CorrectionSeconds = kind == TsTimelineIssueKind.GradualPcrDrift
                ? boundaryError90k / 90_000.0
                : -boundaryError90k / 90_000.0,
            AffectsStreamTimestamps = affectsTimestamps
        });
    }

    private static void AddPersistentSegment(
        int pid,
        List<PcrSample> samples,
        int boundary,
        int end,
        double boundaryError90k,
        bool affectsTimestamps,
        TsTimelineRepairAnalysis analysis)
    {
        var correction = (long)Math.Round(-boundaryError90k);
        analysis.Segments.Add(new TsTimelineCorrectionSegment
        {
            PcrPid = pid,
            StartPacket = samples[boundary].PacketIndex,
            EndPacketExclusive = end < 0 ? long.MaxValue : samples[end].PacketIndex,
            StartAnchorPacket = samples[boundary - 1].PacketIndex,
            EndAnchorPacket = samples[boundary].PacketIndex,
            ConstantOffset90k = correction,
            UseInterpolation = false,
            AffectsStreamTimestamps = affectsTimestamps
        });
        analysis.Issues.Add(new TsTimelineRepairIssue
        {
            Kind = TsTimelineIssueKind.PersistentClockDiscontinuity,
            PcrPid = pid,
            StartPacket = samples[boundary].PacketIndex,
            EndPacket = end < 0 ? long.MaxValue : samples[end].PacketIndex,
            CorrectionSeconds = correction / 90_000.0,
            AffectsStreamTimestamps = affectsTimestamps
        });
    }

    private static bool HasMatchingTimestampIssue(
        TsCheckResult result,
        int pcrPid,
        long startPacket,
        long endPacket,
        double pcrError90k)
    {
        var magnitudeSeconds = Math.Abs(pcrError90k) / 90_000.0;
        var padding = 16_384L;
        foreach (var item in result.Events)
        {
            if (item.Type is not (TsCheckEventType.PtsJump or TsCheckEventType.PtsBackward or
                TsCheckEventType.DtsBackward))
                continue;
            if (pcrError90k > 0 && item.Type != TsCheckEventType.PtsJump ||
                pcrError90k < 0 && item.Type == TsCheckEventType.PtsJump)
                continue;
            var sameProgram = false;
            foreach (var program in result.Programs.Values)
                if (program.PcrPid == pcrPid && program.Streams.ContainsKey(item.Pid))
                {
                    sameProgram = true;
                    break;
                }
            if (!sameProgram)
                continue;
            if (item.StartPacket < startPacket - padding || item.StartPacket > endPacket + padding)
                continue;
            if (item.MessageArguments.Length > 0 && item.MessageArguments[0] is double value &&
                Math.Abs(value - magnitudeSeconds) <= Math.Max(0.25, magnitudeSeconds * 0.1))
            {
                return true;
            }
        }
        return false;
    }

    private static Dictionary<int, List<TsTimelineCorrectionSegment>> BuildStreamSegmentMap(
        TsTimelineRepairAnalysis analysis,
        IReadOnlyList<TsTimelineCorrectionSegment>? sourceSegments = null)
    {
        var result = new Dictionary<int, List<TsTimelineCorrectionSegment>>();
        var allSegments = sourceSegments ?? analysis.Segments;
        foreach (var program in analysis.CheckResult.Programs.Values)
        {
            var segments = allSegments
                .Where(item => item.PcrPid == program.PcrPid && item.AffectsStreamTimestamps)
                .ToList();
            if (segments.Count == 0)
                continue;
            foreach (var pid in program.Streams.Keys)
                result[pid] = segments;
        }
        return result;
    }

    // PES 在文件中的位置可能与 PCR 跳变点错开：音频通常比同一时刻的视频晚复用，跳变点之后还会出现几个
    // 跳变前的音频 PES（反之亦然）。只按包位置决定修正量会把它们改到另一条时间线上。跳变点附近、修正量
    // 超过 1 秒时，按该 PID 上一个时间戳判断这个 PES 属于跳变前还是跳变后，选择与之衔接的修正量。
    private const long BoundaryWindowPackets = 16_384;
    private const long BoundaryMinimumCorrection90k = 90_000;
    private const long TimestampWrap = 1L << 33;

    private static int PatchPacketTimestamps(
        Span<byte> packet,
        long packetIndex,
        int pid,
        List<TsTimelineCorrectionSegment> segments,
        Dictionary<int, long> lastTimestamps)
    {
        // 先确认当前包确实携带 PTS/DTS，再计算异常区段修正量，避免普通负载包
        // 在高码率文件中反复遍历时间轴方案。
        if (!TsTimestampFieldCodec.TryLocatePesTimestamps(
                packet, out var ptsOffset, out var dtsOffset))
        {
            return 0;
        }

        var correction = FindTimestampCorrection(segments, packetIndex);
        // 有 DTS 时按 DTS 衔接（视频的 PTS 随重排序前后跳动）。每个 PES 只查一次字典。
        var raw = TsTimestampFieldCodec.ReadPesTimestamp(packet.Slice(dtsOffset >= 0 ? dtsOffset : ptsOffset, 5));
        ref var previous = ref CollectionsMarshal.GetValueRefOrAddDefault(lastTimestamps, pid, out var known);
        if (known)
            correction = ChooseBoundaryCorrection(segments, packetIndex, raw, previous, correction);
        previous = Modulo(raw + correction);
        if (correction % TimestampWrap == 0)
            return 0;
        return TsTimestampFieldCodec.RewritePesTimestamps(
            packet, correction, ptsOffset, dtsOffset);
    }

    /// <summary>
    /// 跳变点附近的 PES：比较采用跳变点两侧修正量的两种结果，哪一种与同一 PID 上一个时间戳衔接得明显更好就用哪一种。
    /// 远离所有边界的 PES 只做边界距离判断，不分配内存。
    /// </summary>
    private static long ChooseBoundaryCorrection(
        List<TsTimelineCorrectionSegment> segments,
        long packetIndex,
        long raw,
        long previous,
        long correction)
    {
        var best = correction;
        var bestDistance = -1L;
        foreach (var segment in segments)
        {
            for (var side = 0; side < 2; side++)
            {
                var boundary = side == 0 ? segment.StartPacket : segment.EndPacketExclusive;
                if (boundary == long.MaxValue || Math.Abs(packetIndex - boundary) > BoundaryWindowPackets)
                    continue;
                // 边界两侧总修正量之差：前后区段首尾相接时，直接换到相邻区段的修正量。
                var value = FindTimestampCorrection(segments, boundary) - FindTimestampCorrection(segments, boundary - 1);
                if (Math.Abs(value) < BoundaryMinimumCorrection90k)
                    continue;
                if (bestDistance < 0)
                    bestDistance = Distance(raw + correction, previous);
                var alternative = packetIndex >= boundary ? correction - value : correction + value;
                var distance = Distance(raw + alternative, previous);
                if (distance < bestDistance && bestDistance - distance > Math.Abs(value) / 2)
                {
                    best = alternative;
                    bestDistance = distance;
                }
            }
        }
        return best;
    }

    private static long Modulo(long timestamp) => (timestamp % TimestampWrap + TimestampWrap) % TimestampWrap;

    /// <summary>两个 33 位时间戳的差 a − b，按回绕取绝对值最小的一个。</summary>
    internal static long Difference(long a, long b)
    {
        var difference = Modulo(a - b);
        return difference > TimestampWrap / 2 ? difference - TimestampWrap : difference;
    }

    /// <summary>两个 33 位时间戳之间的最短距离（考虑回绕）。</summary>
    internal static long Distance(long a, long b)
    {
        var difference = Modulo(a - b);
        return Math.Min(difference, TimestampWrap - difference);
    }

    private static long FindTimestampCorrection(List<TsTimelineCorrectionSegment> segments, long packetIndex)
    {
        long correction = 0;
        foreach (var segment in segments)
        {
            if (packetIndex < segment.StartPacket || packetIndex >= segment.EndPacketExclusive)
                continue;
            correction += GetTimestampCorrection(segment, packetIndex);
        }
        return correction;
    }

    private static long GetTimestampCorrection(TsTimelineCorrectionSegment segment, long packetIndex)
    {
        return segment.GetCorrection90k(packetIndex);
    }

    private static long FindCorrection(
        List<TsTimelineCorrectionSegment> segments,
        int pid,
        long packetIndex)
    {
        long correction = 0;
        foreach (var segment in segments)
        {
            if (segment.PcrPid == pid)
                correction += segment.GetCorrection90k(packetIndex);
        }
        return correction;
    }

    private static void ValidateOutputPcr(
        OutputPcrState state,
        long correctedPcr90k,
        bool discontinuity,
        ref int errors,
        ref int warnings)
    {
        if (!discontinuity && state.LastCorrectedPcr90k != long.MinValue)
        {
            var delta = (correctedPcr90k - state.LastCorrectedPcr90k) / 90_000.0;
            if (delta < -0.001 || delta > 10)
                errors++;
            else if (delta > 0.5)
                warnings++;
        }
        state.LastCorrectedPcr90k = correctedPcr90k;
    }

    private static OutputPcrState GetOutputPcrState(Dictionary<int, OutputPcrState> states, int pid)
    {
        if (states.TryGetValue(pid, out var state))
            return state;
        state = new OutputPcrState();
        states[pid] = state;
        return state;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal readonly record struct PcrSample(
        long PacketIndex, long Pcr90k, bool Discontinuity)
    {
        public bool TransportDamage { get; init; }
        private readonly int _decodeOffset90k = int.MinValue;
        // 保存相对 PCR 的 DTS 偏移，利用原结构的对齐空间；不增加每个样本的结构大小。
        // 超过 int 范围的时钟关系不作为自动修复依据。
        internal PcrSample(long packetIndex, long pcr90k, bool discontinuity, long? decodeTimestamp90k)
            : this(packetIndex, pcr90k, discontinuity)
        {
            _decodeOffset90k = decodeTimestamp90k is { } dts && dts - pcr90k is > int.MinValue and <= int.MaxValue
                ? (int)(dts - pcr90k)
                : int.MinValue;
        }

        public long? DecodeTimestamp90k => _decodeOffset90k == int.MinValue ? null : Pcr90k + _decodeOffset90k;
    }

    private sealed class InputPcrState
    {
        public long LastRawPcr90k = long.MinValue;
        public long WrapOffset90k;
    }

    private sealed class OutputPcrState
    {
        public long LastRawPcr90k = long.MinValue;
        public long WrapOffset90k;
        public long LastCorrectedPcr90k = long.MinValue;
    }
}
