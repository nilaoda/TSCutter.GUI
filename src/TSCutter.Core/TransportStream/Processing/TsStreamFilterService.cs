using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.Core.TransportStream.Repair;

namespace TSCutter.Core.TransportStream.Processing;

public sealed class TsStreamFilterService
{
    private const int PacketSize = TsStreamAnalyzer.PacketSize;
    private const int ReadBufferSize = PacketSize * 32_768;

    public TsFilterPlan BuildPlan(
        TsCheckResult catalog,
        IReadOnlySet<int> selectedPids,
        bool includeServiceInformation = true)
    {
        var plan = new TsFilterPlan { IncludeServiceInformation = includeServiceInformation };
        plan.ExplicitPids.UnionWith(selectedPids);
        plan.EffectivePids.UnionWith(selectedPids);

        if (includeServiceInformation)
        {
            foreach (var pid in catalog.Pids.Keys)
            {
                if (!IsServiceInformationPid(pid, catalog.Programs.Values))
                    continue;
                plan.ServiceInformationPids.Add(pid);
                plan.EffectivePids.Add(pid);
            }
        }

        foreach (var program in catalog.Programs.Values)
        {
            if (!Selects(program, selectedPids))
                continue;

            AddProgram(plan, program);
        }

        // PAT 是兼容输出的入口；即使只选择私有 PID，也输出一个合法的空 PAT。
        plan.EffectivePids.Add(0);
        plan.PsiSections[0] = BuildPatSection(catalog, plan.SelectedPrograms);

        foreach (var pid in plan.EffectivePids)
        {
            if (catalog.Pids.TryGetValue(pid, out var summary))
                plan.EstimatedPacketCount += summary.PacketCount;
        }
        return plan;
    }

    /// <summary>
    /// 节目当前的 PMT 列出了选中的流，或选中了它的 PMT PID，或选中了它单独的 PCR PID（PMT 的流列表不列 PCR 专用 PID）。
    /// 只看当前版本的流定义：旧版 PMT 曾列出、当前版本已撤销的流不再使节目入选。
    /// </summary>
    private static bool Selects(TsCheckProgramSummary program, IReadOnlySet<int> selectedPids)
    {
        if (selectedPids.Contains(program.PmtPid) ||
            TsProgramTableTracker.HasPcr(program.PcrPid) && selectedPids.Contains(program.PcrPid))
            return true;
        foreach (var pid in program.StreamDefinitions.Keys)
            if (selectedPids.Contains(pid))
                return true;
        return false;
    }

    private static void AddProgram(TsFilterPlan plan, TsCheckProgramSummary program)
    {
        plan.SelectedPrograms.Add(program.ProgramNumber);
        plan.EffectivePids.Add(program.PmtPid);
        if (TsProgramTableTracker.HasPcr(program.PcrPid))
        {
            plan.EffectivePids.Add(program.PcrPid);
            if (!plan.ExplicitPids.Contains(program.PcrPid))
                plan.PcrOnlyPids.Add(program.PcrPid);
        }
        plan.PsiSections[program.PmtPid] = BuildPmtSection(program, plan.ExplicitPids);
    }

    /// <summary>
    /// 源中生效的节目表变化后重算路由与输出表：按当前各节目的 PMT 重新确定入选节目、其 PMT 与 PCR 路由，
    /// 重建输出 PMT 与 PAT（PAT 内容变化时版本号递增）。显式选择与服务信息 PID 保持不变。
    /// </summary>
    private static void ApplyTables(TsFilterPlan plan, TsProgramTableTracker tables, DynamicTables state)
    {
        var selected = new List<TsCheckProgramSummary>();
        foreach (var program in tables.Programs.Values)
            if (program.PcrPid >= 0 && Selects(program, plan.ExplicitPids))
                selected.Add(program);
        selected.Sort(static (left, right) => left.ProgramNumber.CompareTo(right.ProgramNumber));

        plan.ServiceInformationPids.RemoveWhere(pid => !IsServiceInformationPid(pid, tables.Programs.Values));
        plan.EffectivePids.Clear();
        plan.EffectivePids.UnionWith(plan.ExplicitPids);
        plan.EffectivePids.UnionWith(plan.ServiceInformationPids);
        plan.EffectivePids.Add(0);
        plan.PcrOnlyPids.Clear();
        plan.SelectedPrograms.Clear();
        plan.PsiSections.Clear();
        var entries = new TsPsiSectionBuilder.PatProgram[selected.Count];
        for (var index = 0; index < selected.Count; index++)
        {
            var program = selected[index];
            entries[index] = new(program.ProgramNumber, program.PmtPid);
            AddProgram(plan, program);
        }
        if (!entries.AsSpan().SequenceEqual(state.PatEntries) || state.TransportStreamId != tables.TransportStreamId)
        {
            state.PatEntries = entries;
            state.TransportStreamId = tables.TransportStreamId;
            state.PatVersion = (byte)((state.PatVersion + 1) & 0x1F);
        }
        plan.PsiSections[0] = TsPsiSectionBuilder.BuildPat(tables.TransportStreamId, state.PatVersion, entries);
        state.Programs.UnionWith(plan.SelectedPrograms);
        state.PcrOnlyPids.UnionWith(plan.PcrOnlyPids);
    }

    /// <summary>按 PID 过滤写出时随源中换表维护的输出状态：当前 PAT 内容与版本号，以及写出期间入选过的节目与只保留 PCR 的 PID。</summary>
    private sealed class DynamicTables(TsCheckResult catalog)
    {
        public byte PatVersion = (byte)((catalog.PatVersion + 1) & 0x1F);
        public int TransportStreamId = catalog.TransportStreamId;
        public TsPsiSectionBuilder.PatProgram[] PatEntries = [];
        public HashSet<int> Programs { get; } = [];
        public HashSet<int> PcrOnlyPids { get; } = [];
        public bool[] Written { get; } = new bool[8192];
    }

    public static bool IsServiceInformationPid(int pid) => pid is
        0x0010 or // DVB NIT
        0x0011 or // DVB SDT / BAT
        0x0012 or // DVB EIT
        0x0013 or // DVB RST
        0x0014 or // DVB TDT / TOT
        0x1FFB;   // ATSC PSIP

    /// <summary>
    /// 不按 DVB 分配 PID 的录像会把这些 PID 用于节目自己的节目表和音视频；节目占用的 PID 不是服务信息。
    /// </summary>
    public static bool IsServiceInformationPid(int pid, IEnumerable<TsCheckProgramSummary> programs) =>
        IsServiceInformationPid(pid) && !programs.Any(program => program.Uses(pid));

    /// <summary>目标与输入相同时抛出 <see cref="TsFilterErrorCode.SameFile"/>；宿主须在创建输出之前调用。</summary>
    public static void ValidateOutputPath(string sourcePath, string outputPath)
    {
        if (Path.GetFullPath(sourcePath) == Path.GetFullPath(outputPath))
            throw new TsFilterException(TsFilterErrorCode.SameFile);
    }

    /// <summary>
    /// 按计划过滤写出。输出由 <paramref name="openOutput"/> 在输入检查通过后才打开，写完即关闭；本方法不创建或删除文件，
    /// 失败或取消后由宿主清理。<paramref name="outputPath"/> 只用于核对目标不是输入。
    /// 写出时跟踪源中生效的 PAT/PMT（<see cref="TsProgramTableTracker"/>）：节目表更新后随即按新表重选节目、调整 PMT 与 PCR 路由
    /// 并重建输出表；计划保留服务信息时，录制后段才出现的服务信息 PID 也一并写出。结果给出实际写出的 PID 与入选过的节目。
    /// </summary>
    public Task<TsFilterResult> FilterAsync(
        string sourcePath,
        string outputPath,
        Func<Stream> openOutput,
        TsCheckResult catalog,
        TsFilterPlan plan,
        IProgress<TsFilterProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        FilterCoreAsync(sourcePath, outputPath, openOutput, catalog, plan, null, null, null, null, null, null,
            progress, cancellationToken, new TsProgramTableTracker(catalog, seedStreams: false));

    internal Task<TsFilterResult> FilterWithInsertionsAsync(
        string sourcePath,
        string outputPath,
        Func<Stream> openOutput,
        TsCheckResult catalog,
        TsFilterPlan plan,
        IReadOnlyDictionary<long, List<TsPacketInsertion>> insertions,
        IReadOnlyDictionary<long, List<TsLargeGapInsertion>> largeGapInsertions,
        IReadOnlyList<TsPacketReplacement> replacements,
        IReadOnlySet<long> discardPacketOffsets,
        TsRepairOutputValidator outputValidator,
        TsTimelineRepairService.OutputPacketRewriter? timelineRewriter,
        IReadOnlyDictionary<int, (long Start, long End)>? coverageRanges = null,
        IProgress<TsFilterProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        FilterCoreAsync(sourcePath, outputPath, openOutput, catalog, plan, insertions, largeGapInsertions, replacements,
            discardPacketOffsets, outputValidator, timelineRewriter, progress, cancellationToken, coverageRanges: coverageRanges);

    private async Task<TsFilterResult> FilterCoreAsync(
        string sourcePath,
        string outputPath,
        Func<Stream> openOutput,
        TsCheckResult catalog,
        TsFilterPlan plan,
        IReadOnlyDictionary<long, List<TsPacketInsertion>>? insertions,
        IReadOnlyDictionary<long, List<TsLargeGapInsertion>>? largeGapInsertions,
        IReadOnlyList<TsPacketReplacement>? replacements,
        IReadOnlySet<long>? discardPacketOffsets,
        TsRepairOutputValidator? outputValidator,
        TsTimelineRepairService.OutputPacketRewriter? timelineRewriter,
        IProgress<TsFilterProgress>? progress,
        CancellationToken cancellationToken,
        TsProgramTableTracker? tables = null,
        IReadOnlyDictionary<int, (long Start, long End)>? coverageRanges = null)
    {
        ValidateOutputPath(sourcePath, outputPath);
        if (insertions is not null)
        {
            var ranges = BuildAnchoredPacketInsertions(catalog, insertions, out var grouped);
            if (ranges.Count > 0)
            {
                insertions = insertions.ToDictionary(pair => pair.Key,
                    pair => pair.Value.Where(item => !grouped.Contains(item)).ToList());
                var combined = largeGapInsertions?.ToDictionary(pair => pair.Key,
                    pair => new List<TsLargeGapInsertion>(pair.Value)) ?? [];
                foreach (var (offset, values) in ranges)
                {
                    if (!combined.TryGetValue(offset, out var existing))
                        combined[offset] = existing = [];
                    existing.AddRange(values);
                }
                largeGapInsertions = combined;
            }
        }
        DynamicTables? dynamicTables = null;
        if (tables is not null)
        {
            var selection = plan;
            plan = new TsFilterPlan { IncludeServiceInformation = selection.IncludeServiceInformation };
            plan.ExplicitPids.UnionWith(selection.ExplicitPids);
            dynamicTables = new DynamicTables(catalog);
            ApplyTables(plan, tables, dynamicTables);
        }

        var sourceLayout = await Task.Run(() => TsSourceFiles.DetectLayout(sourcePath, cancellationToken, Math.Max(0, catalog.SyncOffset)), cancellationToken).ConfigureAwait(false);
        sourceLayout.EnsureSupported(standardOnly: true);
        var inputBuffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize + PacketSize);
        var outputBuffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize + PacketSize * 16);
        var stopwatch = Stopwatch.StartNew();
        var lastProgressTicks = 0L;
        var buffered = 0;
        var outputLength = 0;
        var bytesProcessed = Math.Max(0, catalog.SyncOffset);
        var bytesWritten = 0L;
        var packetsWritten = 0L;
        var psiContinuity = new int[8192];
        Array.Fill(psiContinuity, -1);
        var donorStreams = new Dictionary<string, FileStream>(StringComparer.Ordinal);
        var repairPacket = new byte[PacketSize];
        var interleavedReplacementGroups = BuildInterleavedReplacementGroups(catalog, replacements);
        var interleavedReplacements = interleavedReplacementGroups
            .SelectMany(item => item.Replacements)
            .ToHashSet();
        var replacementByStart = replacements?
            .Where(item => !interleavedReplacements.Contains(item))
            .ToDictionary(item => item.ReferenceStartOffset) ?? [];
        var interleavedGroupsByStart = interleavedReplacementGroups
            .GroupBy(item => item.ReferenceInsertOffset)
            .ToDictionary(item => item.Key, item => item.ToArray());
        var precedingDiscardRanges = interleavedReplacementGroups
            .SelectMany(item => item.Replacements)
            .Select(item => (item.TargetPid, item.ReferenceStartOffset, item.ReferenceEndOffset))
            // 大段缺口的补入位置之后，由 largeGapDiscardRanges 丢弃参考包；这里只处理各轨道更早的部分。
            .Concat(largeGapInsertions?.SelectMany(item => item.Value
                .Where(insertion => !insertion.IsCoverageExtension)
                .SelectMany(insertion => insertion.Tracks)
                .Where(track => track.ReferenceDiscardStartOffset < item.Key)
                .Select(track => (
                    track.TargetPid,
                    ReferenceStartOffset: track.ReferenceDiscardStartOffset,
                    ReferenceEndOffset: item.Key))) ?? [])
            .GroupBy(item => item.TargetPid)
            .ToDictionary(
                item => item.Key,
                item => item.Select(range => (range.ReferenceStartOffset, range.ReferenceEndOffset))
                    .OrderBy(range => range.ReferenceStartOffset)
                    .ToArray());
        var pendingContinuity = new int[8192];
        Array.Fill(pendingContinuity, -1);
        var continuityOffsets = new int[8192];
        var hasContinuityOffset = new bool[8192];
        var nextServiceInformationContinuity = new int[8192];
        var hasServiceInformationContinuity = new bool[8192];
        var activeReplacements = new Dictionary<int, ActiveReplacementWriter>();
        var activeElementaryReplacements = new Dictionary<int, ActiveElementaryReplacementWriter>();
        var largeGapDiscardRanges = new Dictionary<int, (long StartOffset, long EndOffset)>();
        var largeGapBoundaryOffsets = largeGapInsertions?.Keys.Order().ToArray() ?? [];
        var nextWrittenContinuity = new int[8192];
        var hasWrittenContinuity = new bool[8192];
        var continuityTrackedLength = 0;


        void CompletePacket(
            long referenceFileOffset,
            bool applyPcrCorrection,
            bool applyTimestampCorrection)
        {
            // 辅助包已经在计划阶段落到修复后的参考时间轴，这里只参与最终 PCR
            // 连续性复核；保留的参考包才应用校正，二者共同维护同一个输出时钟状态。
            timelineRewriter?.ProcessPacket(
                outputBuffer.AsSpan(outputLength, PacketSize), referenceFileOffset,
                applyPcrCorrection, applyTimestampCorrection);
            outputValidator?.ObserveTimestamp(
                outputBuffer.AsSpan(outputLength, PacketSize), fromReference: applyTimestampCorrection);
            outputLength += PacketSize;
            packetsWritten++;
        }

        try
        {
            await using var input = MediaFileUtil.OpenRead(
                sourcePath,
                ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            cancellationToken.ThrowIfCancellationRequested();
            await using var output = openOutput();
            input.Position = Math.Max(0, catalog.SyncOffset);

            async ValueTask FlushAsync()
            {
                if (outputLength == 0)
                    return;
                if (dynamicTables is not null)
                {
                    var written = dynamicTables.Written;
                    for (var packetOffset = 0; packetOffset < outputLength; packetOffset += PacketSize)
                        written[((outputBuffer[packetOffset + 1] & 0x1F) << 8) | outputBuffer[packetOffset + 2]] = true;
                }
                TrackWrittenContinuity(
                    outputBuffer.AsSpan(continuityTrackedLength, outputLength - continuityTrackedLength),
                    nextWrittenContinuity, hasWrittenContinuity);
                await output.WriteAsync(outputBuffer.AsMemory(0, outputLength), cancellationToken)
                    .ConfigureAwait(false);
                // 对刚写出的最终字节同步做轻量复检，避免输出完成后再次读取整个文件。
                outputValidator?.ProcessPackets(outputBuffer.AsSpan(0, outputLength));
                bytesWritten += outputLength;
                outputLength = 0;
                continuityTrackedLength = 0;
            }

            async ValueTask EnsurePacketSpaceAsync()
            {
                if (outputLength + PacketSize > outputBuffer.Length)
                    await FlushAsync().ConfigureAwait(false);
            }

            async ValueTask WriteTableAsync(int pid, byte[] section, int sourceCounter, long absoluteOffset)
            {
                if (psiContinuity[pid] < 0)
                    psiContinuity[pid] = sourceCounter;
                var sectionOffset = 0;
                var firstPacket = true;
                while (sectionOffset < section.Length)
                {
                    await EnsurePacketSpaceAsync().ConfigureAwait(false);
                    var packet = outputBuffer.AsSpan(outputLength, PacketSize);
                    packet.Fill(0xFF);
                    packet[0] = 0x47;
                    packet[1] = (byte)((firstPacket ? 0x40 : 0) | ((pid >> 8) & 0x1F));
                    packet[2] = (byte)pid;
                    packet[3] = (byte)(0x10 | psiContinuity[pid]);
                    psiContinuity[pid] = (psiContinuity[pid] + 1) & 0x0F;
                    var payloadOffset = 4;
                    if (firstPacket)
                        packet[payloadOffset++] = 0;
                    var copyLength = Math.Min(PacketSize - payloadOffset, section.Length - sectionOffset);
                    section.AsSpan(sectionOffset, copyLength).CopyTo(packet[payloadOffset..]);
                    sectionOffset += copyLength;
                    CompletePacket(absoluteOffset, false, false);
                    firstPacket = false;
                }
            }

            async ValueTask WriteInsertionsAsync(
                IReadOnlyList<TsPacketInsertion> packetInsertions,
                long referenceFileOffset)
            {
                foreach (var insertion in packetInsertions)
                {
                    if (insertion.ElementaryPayload is { Length: > 0 } elementaryPayload)
                    {
                        var packetCount = insertion.SynthesizedPacketCount;
                        if (!TsElementaryRepairPacketizer.TryCreateLayout(
                                elementaryPayload.Length, insertion.PesBoundaries,
                                packetCount, out var layout))
                        {
                            throw new TsRepairException(TsRepairErrorCode.InvalidRepairData);
                        }

                        var synthesizedContinuityCounter = (insertion.StartContinuityCounter +
                            (hasContinuityOffset[insertion.TargetPid] ? continuityOffsets[insertion.TargetPid] : 0)) & 15;
                        foreach (var segment in layout)
                        {
                            var segmentPayloadOffset = 0;
                            for (var packetIndex = 0; packetIndex < segment.PacketCount; packetIndex++)
                            {
                                await EnsurePacketSpaceAsync().ConfigureAwait(false);
                                var packet = outputBuffer.AsSpan(outputLength, PacketSize);
                                packet.Fill(0xFF);
                                packet[0] = 0x47;
                                var payloadStart = packetIndex == 0 && segment.PesHeader is not null;
                                packet[1] = (byte)((payloadStart ? 0x40 : 0) |
                                                  ((insertion.TargetPid >> 8) & 0x1F));
                                packet[2] = (byte)insertion.TargetPid;

                                var copyLength = TsElementaryRepairPacketizer.GetNextPayloadLength(
                                    segment, segmentPayloadOffset, packetIndex);
                                if (copyLength <= 0)
                                    throw new TsRepairException(TsRepairErrorCode.InvalidRepairData);
                                var targetPayloadOffset = 4;
                                if (copyLength == 184)
                                {
                                    packet[3] = (byte)(0x10 | synthesizedContinuityCounter);
                                }
                                else
                                {
                                    // 使用 adaptation stuffing 将同一段 PES/ES 精确摊入参考缺失的包数；
                                    // 每个包仍至少携带一个字节，因此连续计数器可以逐包递增。
                                    packet[3] = (byte)(0x30 | synthesizedContinuityCounter);
                                    var adaptationLength = 183 - copyLength;
                                    packet[4] = (byte)adaptationLength;
                                    if (adaptationLength > 0)
                                        packet[5] = 0;
                                    targetPayloadOffset = 5 + adaptationLength;
                                }
                                TsElementaryRepairPacketizer.CopyPayload(
                                    elementaryPayload, segment, segmentPayloadOffset,
                                    packet.Slice(targetPayloadOffset, copyLength));
                                if (payloadStart)
                                    TsTimestampFieldCodec.RewritePesTimestamps(
                                        packet, insertion.TimestampOffset90k,
                                        preserveFirstMarkerBit: false);
                                segmentPayloadOffset += copyLength;
                                synthesizedContinuityCounter =
                                    (synthesizedContinuityCounter + 1) & 0x0F;
                                CompletePacket(referenceFileOffset, false, false);
                            }
                        }
                        continue;
                    }

                    if (!donorStreams.TryGetValue(insertion.SourcePath, out var donor))
                    {
                        donor = MediaFileUtil.OpenRead(
                            insertion.SourcePath,
                            PacketSize * 256, FileOptions.Asynchronous | FileOptions.RandomAccess);
                        donorStreams[insertion.SourcePath] = donor;
                    }
                    var continuityCounter = (insertion.StartContinuityCounter +
                        (hasContinuityOffset[insertion.TargetPid] ? continuityOffsets[insertion.TargetPid] : 0)) & 15;
                    foreach (var sourceOffset in insertion.SourcePacketOffsets)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        donor.Position = sourceOffset;
                        await donor.ReadExactlyAsync(repairPacket.AsMemory(0, PacketSize), cancellationToken)
                            .ConfigureAwait(false);
                        var sourcePid = ((repairPacket[1] & 0x1F) << 8) | repairPacket[2];
                        if (repairPacket[0] != 0x47 || sourcePid != insertion.SourcePid ||
                            (repairPacket[1] & 0x80) != 0)
                        {
                            throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                        }

                        await EnsurePacketSpaceAsync().ConfigureAwait(false);
                        var packet = outputBuffer.AsSpan(outputLength, PacketSize);
                        repairPacket.CopyTo(packet);
                        // PID 与 CC 按目标流重写；负载、PUSI 和 adaptation field 保持来源原值，
                        // PCR、PTS/DTS 仅应用匹配阶段已经确认的固定时间偏移。
                        packet[1] = (byte)((packet[1] & 0x60) | ((insertion.TargetPid >> 8) & 0x1F));
                        packet[2] = (byte)insertion.TargetPid;
                        packet[3] = (byte)((packet[3] & 0xF0) | continuityCounter);
                        if (((packet[3] >> 4) & 0x01) != 0)
                            continuityCounter = (continuityCounter + 1) & 0x0F;
                        if ((packet[1] & 0x40) != 0)
                            TsTimestampFieldCodec.RewritePesTimestamps(
                                packet, insertion.TimestampOffset90k,
                                preserveFirstMarkerBit: false);
                        TsTimestampFieldCodec.RewritePcr(
                            packet, insertion.PcrTimestampOffset90k);
                        CompletePacket(referenceFileOffset, true, false);
                    }
                }
            }

            async ValueTask WriteLargeGapInsertionsAsync(
                IReadOnlyList<TsLargeGapInsertion> rangeInsertions,
                long referenceFileOffset)
            {
                // 计划阶段只能从缺口后的参考包反推 CC；不同录制工具的封包数量可能
                // 模 16 不一致。插入前以实际已写出的最后一包为准，避免在接缝起点造出 miss。
                TrackWrittenContinuity(
                    outputBuffer.AsSpan(continuityTrackedLength, outputLength - continuityTrackedLength),
                    nextWrittenContinuity, hasWrittenContinuity);
                continuityTrackedLength = outputLength;

                // 整段媒体缺失时不复制辅助源的业务表，以免把其他录制源的节目元数据混入输出。
                // 缺口结束后业务表的首个包仍需接上参考源缺口前的 CC 序列。
                foreach (var pid in plan.ServiceInformationPids)
                {
                    if (hasServiceInformationContinuity[pid])
                        pendingContinuity[pid] = nextServiceInformationContinuity[pid];
                }

                foreach (var insertion in rangeInsertions)
                {
                    if (insertion.IsCoverageExtension)
                    {
                        foreach (var (pid, section) in plan.PsiSections.OrderBy(pair => pair.Key))
                            await WriteTableAsync(pid, section, 0, referenceFileOffset).ConfigureAwait(false);
                    }
                    if (!donorStreams.TryGetValue(insertion.SourcePath, out var donor))
                    {
                        donor = MediaFileUtil.OpenRead(
                            insertion.SourcePath,
                            ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        donorStreams[insertion.SourcePath] = donor;
                    }

                    var tracks = insertion.Tracks.GroupBy(item => item.SourcePid)
                        .ToDictionary(group => group.Key, group => group.ToArray());
                    var outputTracks = insertion.Tracks.DistinctBy(item => item.TargetPid).ToArray();
                    var continuityCounters = outputTracks.ToDictionary(
                        item => item.TargetPid,
                        item => hasWrittenContinuity[item.TargetPid]
                            ? nextWrittenContinuity[item.TargetPid]
                            : item.StartContinuityCounter);
                    var packetCounts = outputTracks.ToDictionary(item => item.TargetPid, _ => 0);
                    var payloadPacketCounts = outputTracks.ToDictionary(item => item.TargetPid, _ => 0);
                    donor.Position = insertion.SourceStartOffset;
                    var extensionPackets = 0;
                    while (donor.Position < insertion.SourceEndOffset)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var sourceOffset = donor.Position;
                        await donor.ReadExactlyAsync(
                                repairPacket.AsMemory(0, PacketSize), cancellationToken)
                            .ConfigureAwait(false);
                        if (repairPacket[0] != 0x47)
                            throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                        if (insertion.IsCoverageExtension && ++extensionPackets % 8192 == 0)
                        {
                            foreach (var (tablePid, section) in plan.PsiSections.OrderBy(pair => pair.Key))
                                await WriteTableAsync(tablePid, section, 0, referenceFileOffset).ConfigureAwait(false);
                        }
                        var sourcePid = ((repairPacket[1] & 0x1F) << 8) | repairPacket[2];
                        if (!tracks.TryGetValue(sourcePid, out var routes))
                            continue;
                        foreach (var track in routes)
                        {
                            if (sourceOffset < track.SourceStartOffset || sourceOffset >= track.SourceEndOffset)
                                continue;
                            if ((repairPacket[1] & 0x80) != 0)
                                throw new TsRepairException(TsRepairErrorCode.SourceChanged);

                            await EnsurePacketSpaceAsync().ConfigureAwait(false);
                            var packet = outputBuffer.AsSpan(outputLength, PacketSize);
                            repairPacket.CopyTo(packet);
                            if (track.PcrOnly)
                            {
                                if (!TryWritePcrOnlyPacket(repairPacket, outputBuffer, ref outputLength))
                                    continue;
                                outputLength -= PacketSize;
                                packet = outputBuffer.AsSpan(outputLength, PacketSize);
                            }
                            packet[1] = (byte)((packet[1] & 0x60) | ((track.TargetPid >> 8) & 0x1F));
                            packet[2] = (byte)track.TargetPid;
                            var continuityCounter = continuityCounters[track.TargetPid];
                            var hasPayload = (((packet[3] >> 4) & 0x03) & 0x01) != 0;
                            // 独立 PCR 包没有负载，CC 应沿用上一负载包，而不是提前使用下一包的 CC。
                            packet[3] = (byte)((packet[3] & 0xF0) |
                                (hasPayload ? continuityCounter : (continuityCounter + 15) & 15));
                            if (hasPayload)
                            {
                                continuityCounters[track.TargetPid] = (continuityCounter + 1) & 0x0F;
                                payloadPacketCounts[track.TargetPid]++;
                            }
                            if ((packet[1] & 0x40) != 0)
                                TsTimestampFieldCodec.RewritePesTimestamps(
                                    packet, track.TimestampOffset90k,
                                    preserveFirstMarkerBit: false);
                            TsTimestampFieldCodec.RewritePcr(
                                packet, track.PcrTimestampOffset90k);
                            packetCounts[track.TargetPid]++;
                            CompletePacket(referenceFileOffset, true, false);
                        }
                    }
                    // 同一位置可能串接多个来源，下一段必须接续本段实际写出的 CC。
                    TrackWrittenContinuity(
                        outputBuffer.AsSpan(continuityTrackedLength, outputLength - continuityTrackedLength),
                        nextWrittenContinuity, hasWrittenContinuity);
                    continuityTrackedLength = outputLength;

                    foreach (var track in insertion.Tracks)
                    {
                        if (!insertion.IsCoverageExtension &&
                            (packetCounts[track.TargetPid] != track.SourcePacketCount ||
                             payloadPacketCounts[track.TargetPid] != track.SourcePayloadPacketCount))
                        {
                            throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                        }
                        // 大段补入结束后沿用实际写出的下一个 CC；后续参考包只应用固定偏移，
                        // 不会顺手重编号并掩盖参考源中原本存在的其他 continuity 异常。
                        pendingContinuity[track.TargetPid] = continuityCounters[track.TargetPid];
                        if (largeGapDiscardRanges.TryGetValue(track.TargetPid, out var existingRange))
                        {
                            largeGapDiscardRanges[track.TargetPid] = (
                                Math.Min(existingRange.StartOffset, track.ReferenceDiscardStartOffset),
                                Math.Max(existingRange.EndOffset, track.ReferenceDiscardEndOffset));
                        }
                        else
                        {
                            largeGapDiscardRanges[track.TargetPid] = (
                                track.ReferenceDiscardStartOffset,
                                track.ReferenceDiscardEndOffset);
                        }
                    }
                }
            }

            async ValueTask<byte[]> LoadReplacementPacketsAsync(TsPacketReplacement replacement)
            {
                if (!donorStreams.TryGetValue(replacement.SourcePath, out var donor))
                {
                    donor = MediaFileUtil.OpenRead(
                        replacement.SourcePath,
                        PacketSize * 256, FileOptions.Asynchronous | FileOptions.RandomAccess);
                    donorStreams[replacement.SourcePath] = donor;
                }

                donor.Position = replacement.SourceStartOffset;
                var packets = new byte[replacement.PacketCount * PacketSize];
                var copiedPackets = 0;
                while (donor.Position < replacement.SourceEndOffset)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await donor.ReadExactlyAsync(repairPacket.AsMemory(0, PacketSize), cancellationToken)
                        .ConfigureAwait(false);
                    var sourcePid = ((repairPacket[1] & 0x1F) << 8) | repairPacket[2];
                    if (repairPacket[0] != 0x47)
                    {
                        throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                    }
                    if (sourcePid != replacement.SourcePid)
                        continue;
                    if ((repairPacket[1] & 0x80) != 0)
                        throw new TsRepairException(TsRepairErrorCode.SourceChanged);

                    var packet = packets.AsSpan(copiedPackets * PacketSize, PacketSize);
                    repairPacket.CopyTo(packet);
                    packet[1] = (byte)((packet[1] & 0x60) | ((replacement.TargetPid >> 8) & 0x1F));
                    packet[2] = (byte)replacement.TargetPid;
                    if ((packet[1] & 0x40) != 0)
                        TsTimestampFieldCodec.RewritePesTimestamps(
                            packet, replacement.TimestampOffset90k,
                            preserveFirstMarkerBit: false);
                    TsTimestampFieldCodec.RewritePcr(
                        packet, replacement.PcrTimestampOffset90k);
                    copiedPackets++;
                }
                if (copiedPackets != replacement.PacketCount)
                    throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                return packets;
            }

            async ValueTask<byte[]> LoadReplacementElementaryPayloadAsync(TsPacketReplacement replacement)
            {
                if (!donorStreams.TryGetValue(replacement.SourcePath, out var donor))
                {
                    donor = MediaFileUtil.OpenRead(
                        replacement.SourcePath,
                        PacketSize * 256, FileOptions.Asynchronous | FileOptions.RandomAccess);
                    donorStreams[replacement.SourcePath] = donor;
                }

                var elementary = new byte[replacement.ElementaryLength];
                var elementaryOffset = 0;
                donor.Position = replacement.SourceStartOffset;
                while (donor.Position < replacement.SourceEndOffset)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await donor.ReadExactlyAsync(repairPacket.AsMemory(0, PacketSize), cancellationToken)
                        .ConfigureAwait(false);
                    if (repairPacket[0] != 0x47)
                        throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                    var sourcePid = ((repairPacket[1] & 0x1F) << 8) | repairPacket[2];
                    if (sourcePid != replacement.SourcePid)
                        continue;
                    if ((repairPacket[1] & 0x80) != 0)
                        throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                    if (!TryGetElementaryPayload(repairPacket, out var payload))
                        continue;
                    if (elementaryOffset + payload.Length > elementary.Length)
                        throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                    payload.CopyTo(elementary.AsSpan(elementaryOffset));
                    elementaryOffset += payload.Length;
                }
                if (elementaryOffset != elementary.Length)
                    throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                return elementary;
            }

            async ValueTask WriteInterleavedReplacementGroupsAsync(
                IReadOnlyList<InterleavedReplacementGroup> groups,
                long referenceFileOffset)
            {
                // 联合替换从各轨都已进入损坏区的位置开始。先读取尚在输出缓冲中的实际
                // CC，再按辅助源物理包顺序写出，不能让每个 PID 独立决定自己的输出节奏。
                TrackWrittenContinuity(
                    outputBuffer.AsSpan(continuityTrackedLength, outputLength - continuityTrackedLength),
                    nextWrittenContinuity, hasWrittenContinuity);
                continuityTrackedLength = outputLength;

                foreach (var group in groups)
                {
                    if (!donorStreams.TryGetValue(group.SourcePath, out var donor))
                    {
                        donor = MediaFileUtil.OpenRead(
                            group.SourcePath,
                            ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        donorStreams[group.SourcePath] = donor;
                    }

                    var replacementsBySourcePid = group.Replacements.ToDictionary(
                        item => item.SourcePid);
                    var continuityCounters = group.Replacements.ToDictionary(
                        item => item.TargetPid,
                        item => hasWrittenContinuity[item.TargetPid]
                            ? nextWrittenContinuity[item.TargetPid]
                            : item.StartContinuityCounter);
                    var packetCounts = group.Replacements.ToDictionary(
                        item => item.TargetPid, _ => 0);

                    donor.Position = group.SourceStartOffset;
                    while (donor.Position < group.SourceEndOffset)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var sourceOffset = donor.Position;
                        await donor.ReadExactlyAsync(
                                repairPacket.AsMemory(0, PacketSize), cancellationToken)
                            .ConfigureAwait(false);
                        if (repairPacket[0] != 0x47)
                            throw new TsRepairException(TsRepairErrorCode.SourceChanged);

                        var sourcePid = ((repairPacket[1] & 0x1F) << 8) | repairPacket[2];
                        if (!replacementsBySourcePid.TryGetValue(sourcePid, out var replacement) ||
                            sourceOffset < replacement.SourceStartOffset ||
                            sourceOffset >= replacement.SourceEndOffset)
                        {
                            continue;
                        }
                        if ((repairPacket[1] & 0x80) != 0)
                            throw new TsRepairException(TsRepairErrorCode.SourceChanged);

                        await EnsurePacketSpaceAsync().ConfigureAwait(false);
                        var packet = outputBuffer.AsSpan(outputLength, PacketSize);
                        repairPacket.CopyTo(packet);
                        packet[1] = (byte)((packet[1] & 0x60) |
                                          ((replacement.TargetPid >> 8) & 0x1F));
                        packet[2] = (byte)replacement.TargetPid;
                        var continuityCounter = continuityCounters[replacement.TargetPid];
                        packet[3] = (byte)((packet[3] & 0xF0) | continuityCounter);
                        if ((((packet[3] >> 4) & 0x03) & 0x01) != 0)
                        {
                            continuityCounters[replacement.TargetPid] =
                                (continuityCounter + 1) & 0x0F;
                        }
                        if ((packet[1] & 0x40) != 0)
                        {
                            TsTimestampFieldCodec.RewritePesTimestamps(
                                packet, replacement.TimestampOffset90k,
                                preserveFirstMarkerBit: false);
                        }
                        TsTimestampFieldCodec.RewritePcr(
                            packet, replacement.PcrTimestampOffset90k);
                        packetCounts[replacement.TargetPid]++;
                        CompletePacket(referenceFileOffset, true, false);
                    }

                    foreach (var replacement in group.Replacements)
                    {
                        if (packetCounts[replacement.TargetPid] != replacement.PacketCount)
                            throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                        pendingContinuity[replacement.TargetPid] =
                            continuityCounters[replacement.TargetPid];
                    }

                    // 后续联合组可能复用同一 PID，必须让它看到本组刚写出的实际 CC。
                    TrackWrittenContinuity(
                        outputBuffer.AsSpan(
                            continuityTrackedLength, outputLength - continuityTrackedLength),
                        nextWrittenContinuity, hasWrittenContinuity);
                    continuityTrackedLength = outputLength;
                }
            }

            async ValueTask WriteReplacementPacketAsync(
                ActiveReplacementWriter writer,
                long referenceFileOffset)
            {
                await EnsurePacketSpaceAsync().ConfigureAwait(false);
                var packet = outputBuffer.AsSpan(outputLength, PacketSize);
                writer.CopyNextPacket(packet);
                CompletePacket(referenceFileOffset, true, false);
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await input.ReadAsync(inputBuffer.AsMemory(buffered, ReadBufferSize), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    break;

                buffered += read;
                var completeLength = buffered / PacketSize * PacketSize;
                for (var offset = 0; offset < completeLength; offset += PacketSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (inputBuffer[offset] != 0x47)
                        throw new TsFilterException(TsFilterErrorCode.SyncLost, bytesProcessed + offset);

                    var absoluteOffset = bytesProcessed + offset;
                    var pid = ((inputBuffer[offset + 1] & 0x1F) << 8) | inputBuffer[offset + 2];
                    if (activeReplacements.TryGetValue(pid, out var endingWriter) &&
                        absoluteOffset >= endingWriter.Replacement.ReferenceEndOffset)
                    {
                        while (endingWriter.PacketsWritten < endingWriter.Replacement.PacketCount)
                            await WriteReplacementPacketAsync(endingWriter, absoluteOffset)
                                .ConfigureAwait(false);
                        pendingContinuity[pid] = endingWriter.NextContinuityCounter;
                        activeReplacements.Remove(pid);
                    }
                    if (activeElementaryReplacements.TryGetValue(pid, out var endingElementaryWriter) &&
                        absoluteOffset >= endingElementaryWriter.Replacement.ReferenceEndOffset)
                    {
                        if (!endingElementaryWriter.IsComplete)
                            throw new TsRepairException(TsRepairErrorCode.ReferenceChanged);
                        activeElementaryReplacements.Remove(pid);
                    }
                    // 区域结束点与下一处缺口可能位于同一个参考包。必须先写完前一区域，
                    // 再插入属于当前包之前的缺失内容，才能保持媒体字节的先后顺序。
                    if (largeGapInsertions is not null &&
                        largeGapInsertions.TryGetValue(absoluteOffset, out var rangeInsertions))
                    {
                        await WriteLargeGapInsertionsAsync(rangeInsertions, absoluteOffset)
                            .ConfigureAwait(false);
                    }
                    if (coverageRanges is not null && coverageRanges.TryGetValue(pid, out var retained) &&
                        (absoluteOffset < retained.Start || absoluteOffset >= retained.End))
                        continue;
                    if (insertions is not null &&
                        insertions.TryGetValue(absoluteOffset, out var packetInsertions))
                    {
                        await WriteInsertionsAsync(packetInsertions, absoluteOffset)
                            .ConfigureAwait(false);
                    }
                    if (interleavedGroupsByStart.TryGetValue(
                            absoluteOffset, out var replacementGroups))
                    {
                        await WriteInterleavedReplacementGroupsAsync(
                                replacementGroups, absoluteOffset)
                            .ConfigureAwait(false);
                    }

                    // TEI 包仍占据参考文件的物理包位。候选补包已在同一位置写入后，
                    // 必须跳过这些已确认损坏的原包，否则输出仍会携带坏负载和 TEI 标志。
                    if (discardPacketOffsets?.Contains(absoluteOffset) == true)
                        continue;
                    if (largeGapDiscardRanges.TryGetValue(pid, out var discardRange) &&
                        absoluteOffset >= discardRange.StartOffset)
                    {
                        if (absoluteOffset < discardRange.EndOffset)
                            continue;
                        largeGapDiscardRanges.Remove(pid);
                    }
                    if (IsInsideDiscardRange(precedingDiscardRanges, pid, absoluteOffset))
                    {
                        continue;
                    }

                    // 先结束前一区域，再启动同一位置开始的新区域，避免相邻替换互相覆盖状态。
                    if (replacementByStart.TryGetValue(absoluteOffset, out var replacement))
                    {
                        if (replacement.ElementaryPayloadOnly)
                        {
                            var elementary = await LoadReplacementElementaryPayloadAsync(replacement)
                                .ConfigureAwait(false);
                            activeElementaryReplacements[pid] =
                                new ActiveElementaryReplacementWriter(replacement, elementary);
                        }
                        else
                        {
                            var packets = await LoadReplacementPacketsAsync(replacement).ConfigureAwait(false);
                            var startContinuityCounter = pendingContinuity[pid] >= 0
                                ? pendingContinuity[pid]
                                : hasContinuityOffset[pid]
                                    ? (replacement.StartContinuityCounter + continuityOffsets[pid]) & 0x0F
                                    : replacement.StartContinuityCounter;
                            // 辅助源整段数据先载入有界缓冲，再按参考 PID 原包位比例输出，避免将数秒
                            // 音视频数据一次性挤在替换起点，保持原复用流的交织节奏。
                            activeReplacements[pid] = new ActiveReplacementWriter(
                                replacement, packets, startContinuityCounter);
                        }
                    }
                    // 活动字典只包含当前 PID 正在覆盖的区间，热路径无需让每个 TS 包遍历全部替换范围。
                    if (activeReplacements.TryGetValue(pid, out var writer))
                    {
                        writer.ReferencePacketsSeen++;
                        // 替换区间的 TS 封包数量可能因录制工具不同而变化；按累计比例决定此包位
                        // 应输出到第几个辅助包，既覆盖全部内容，也让码率分布贴近参考流。
                        var targetWritten = (int)Math.Ceiling(
                            writer.ReferencePacketsSeen * writer.Replacement.PacketCount /
                            (double)writer.Replacement.ReferencePacketCount);
                        targetWritten = Math.Min(targetWritten, writer.Replacement.PacketCount);
                        while (writer.PacketsWritten < targetWritten)
                            await WriteReplacementPacketAsync(writer, absoluteOffset)
                                .ConfigureAwait(false);
                        continue;
                    }
                    if (activeElementaryReplacements.TryGetValue(pid, out var elementaryWriter))
                    {
                        // ES 级替换保留参考包的 TS 头、adaptation field、PCR、PES 头和时间戳，
                        // 只覆盖经前后锚点确认的编码负载，因此不会改变原复用节奏与时钟关系。
                        await EnsurePacketSpaceAsync().ConfigureAwait(false);
                        var packet = outputBuffer.AsSpan(outputLength, PacketSize);
                        inputBuffer.AsSpan(offset, PacketSize).CopyTo(packet);
                        elementaryWriter.ReplacePayload(packet);
                        CompletePacket(absoluteOffset, true, true);
                        continue;
                    }
                    var payloadStart = (inputBuffer[offset + 1] & 0x40) != 0;
                    if (dynamicTables is not null)
                    {
                        // 有效的 PAT/PMT 更新随即生效；后段才出现的服务信息 PID 按计划自动加入。
                        if (tables!.IsTablePid(pid) && tables.Observe(inputBuffer.AsSpan(offset, PacketSize)))
                        {
                            var version = dynamicTables.PatVersion;
                            ApplyTables(plan, tables, dynamicTables);
                            if (pid != 0 && version != dynamicTables.PatVersion)
                                await WriteTableAsync(0, plan.PsiSections[0], 0, absoluteOffset);
                            payloadStart = true;
                        }
                        else if (plan.IncludeServiceInformation && IsServiceInformationPid(pid, tables.Programs.Values) &&
                                 plan.ServiceInformationPids.Add(pid))
                            plan.EffectivePids.Add(pid);
                    }
                    if (plan.PsiSections.TryGetValue(pid, out var section))
                    {
                        // 表重复时按源 PUSI 重发；更新在完整 section 被接受的包上立即写出。
                        if (!payloadStart)
                            continue;

                        await WriteTableAsync(pid, section, inputBuffer[offset + 3] & 0x0F, absoluteOffset);
                    }
                    else if (tables?.IsTablePid(pid) == true)
                        continue;
                    else if (plan.PcrOnlyPids.Contains(pid))
                    {
                        await EnsurePacketSpaceAsync().ConfigureAwait(false);
                        if (!TryWritePcrOnlyPacket(inputBuffer.AsSpan(offset, PacketSize), outputBuffer, ref outputLength))
                            continue;
                        timelineRewriter?.ProcessPacket(
                            outputBuffer.AsSpan(outputLength - PacketSize, PacketSize), absoluteOffset,
                            applyPcrCorrection: true, applyTimestampCorrection: true);
                        packetsWritten++;
                    }
                    else if (plan.EffectivePids.Contains(pid))
                    {
                        await EnsurePacketSpaceAsync().ConfigureAwait(false);
                        var packet = outputBuffer.AsSpan(outputLength, PacketSize);
                        inputBuffer.AsSpan(offset, PacketSize).CopyTo(packet);
                        if (plan.ServiceInformationPids.Contains(pid) &&
                            HasUnexpectedServiceInformationContinuity(
                                packet, pid, nextServiceInformationContinuity,
                                hasServiceInformationContinuity) &&
                            IsNearLargeGapBoundary(absoluteOffset, largeGapBoundaryOffsets))
                        {
                            // SI 包可能在复用顺序上位于首个媒体包之前。只在选中缺口附近且
                            // 实际观察到 CC 跳变时校正，避免把其他位置的真实 SI 错误抹掉。
                            pendingContinuity[pid] = nextServiceInformationContinuity[pid];
                        }
                        if (pendingContinuity[pid] >= 0 || hasContinuityOffset[pid])
                        {
                            RewriteContinuityPreservingGaps(
                                packet, pid, pendingContinuity, continuityOffsets, hasContinuityOffset);
                        }
                        if (plan.ServiceInformationPids.Contains(pid))
                        {
                            TrackServiceInformationContinuity(
                                packet, pid, nextServiceInformationContinuity,
                                hasServiceInformationContinuity);
                        }
                        CompletePacket(absoluteOffset, true, true);
                    }
                }

                bytesProcessed += completeLength;
                buffered -= completeLength;
                if (buffered > 0)
                    inputBuffer.AsSpan(completeLength, buffered).CopyTo(inputBuffer);

                var elapsedTicks = stopwatch.ElapsedTicks;
                if (progress is not null && elapsedTicks - lastProgressTicks >= Stopwatch.Frequency / 10)
                {
                    lastProgressTicks = elapsedTicks;
                    progress.Report(new TsFilterProgress(
                        Math.Min(bytesProcessed, catalog.FileSize), catalog.FileSize,
                        bytesWritten + outputLength, packetsWritten,
                        Math.Max(0, bytesProcessed - catalog.SyncOffset) / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds),
                        stopwatch.Elapsed));
                }
            }

            if (activeReplacements.Count > 0 || activeElementaryReplacements.Count > 0)
                throw new TsRepairException(TsRepairErrorCode.ReferenceChanged);

            await FlushAsync().ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var donor in donorStreams.Values)
                await donor.DisposeAsync().ConfigureAwait(false);
            ArrayPool<byte>.Shared.Return(inputBuffer);
            ArrayPool<byte>.Shared.Return(outputBuffer);
        }

        var writtenPids = dynamicTables is null
            ? []
            : Enumerable.Range(0, 8192).Where(pid => dynamicTables.Written[pid]).ToArray();
        var result = new TsFilterResult
        {
            BytesProcessed = Math.Min(bytesProcessed, catalog.FileSize),
            BytesWritten = bytesWritten,
            PacketsWritten = packetsWritten,
            Elapsed = stopwatch.Elapsed,
            WrittenPids = writtenPids,
            Programs = dynamicTables is null ? [] : [.. dynamicTables.Programs.Order()],
            PcrOnlyPids = dynamicTables is null ? [] : [.. dynamicTables.PcrOnlyPids.Where(pid => dynamicTables.Written[pid]).Order()]
        };
        progress?.Report(new TsFilterProgress(
            result.BytesProcessed, catalog.FileSize, result.BytesWritten, result.PacketsWritten,
            Math.Max(0, result.BytesProcessed - catalog.SyncOffset) / Math.Max(0.001, result.Elapsed.TotalSeconds),
            result.Elapsed));
        return result;
    }

    internal static Dictionary<long, List<TsLargeGapInsertion>> BuildAnchoredPacketInsertions(
        TsCheckResult catalog,
        IReadOnlyDictionary<long, List<TsPacketInsertion>> insertions,
        out HashSet<TsPacketInsertion> grouped)
    {
        grouped = [];
        var selected = grouped;
        var result = new Dictionary<long, List<TsLargeGapInsertion>>();
        var candidates = insertions.SelectMany(pair => pair.Value
            .Where(item => item.SourcePacketRange is not null && item.ReferencePacketRangeStartOffset >= 0)
            .Select(item => (Offset: pair.Key, Insertion: item,
                Program: catalog.Pids.GetValueOrDefault(item.TargetPid)?.ProgramNumber)));
        foreach (var source in candidates.Where(item => item.Program is not null)
                     .GroupBy(item => (item.Insertion.SourcePath, item.Program)))
        {
            var group = new List<(long Offset, TsPacketInsertion Insertion)>();
            var pids = new HashSet<int>();
            var sourcePids = new HashSet<int>();
            long referenceStart = 0, referenceEnd = 0, sourceStart = 0, sourceEnd = 0;
            void CompleteGroup()
            {
                // 小缺口继续使用原有逐包路径；含大区间时才按源顺序联合写入，保留独立 PCR 包。
                if (!group.Any(item => item.Insertion.SourcePacketOffsets.Length == 0))
                    return;
                var insertion = new TsLargeGapInsertion
                {
                    SourcePath = source.Key.SourcePath,
                    SourceStartOffset = group.Min(item => item.Insertion.SourcePacketRange!.StartOffset),
                    SourceEndOffset = group.Max(item => item.Insertion.SourcePacketRange!.EndOffset),
                    Duration90k = 0
                };
                foreach (var (_, item) in group)
                {
                    var range = item.SourcePacketRange!;
                    insertion.Tracks.Add(new TsLargeGapTrackInsertion
                    {
                        SourcePid = item.SourcePid, TargetPid = item.TargetPid,
                        StartContinuityCounter = item.StartContinuityCounter,
                        SourcePacketCount = range.PacketCount, SourcePayloadPacketCount = range.PayloadPacketCount,
                        TimestampOffset90k = item.TimestampOffset90k, PcrTimestampOffset90k = item.PcrTimestampOffset90k,
                        SourceStartOffset = range.StartOffset, SourceEndOffset = range.EndOffset,
                        ReferenceDiscardStartOffset = referenceEnd, ReferenceDiscardEndOffset = referenceEnd
                    });
                    selected.Add(item);
                }
                if (!result.TryGetValue(referenceEnd, out var values))
                    result[referenceEnd] = values = [];
                values.Add(insertion);
            }
            foreach (var item in source.OrderBy(item => item.Offset))
            {
                var range = item.Insertion.SourcePacketRange!;
                // 每条轨道都须证明该位置在前后参考包之间，且辅助源缺失区间有共同交集。
                // 因此不会把邻近但独立的丢包合并，也不覆盖已收到的媒体或独立 PCR 包。
                if (group.Count > 0 && (pids.Contains(item.Insertion.TargetPid) || sourcePids.Contains(item.Insertion.SourcePid) ||
                    Math.Max(referenceStart, item.Insertion.ReferencePacketRangeStartOffset) > Math.Min(referenceEnd, item.Offset) ||
                    Math.Max(sourceStart, range.StartOffset) >= Math.Min(sourceEnd, range.EndOffset)))
                {
                    CompleteGroup();
                    group.Clear();
                    pids.Clear();
                    sourcePids.Clear();
                }
                if (group.Count == 0)
                {
                    referenceStart = item.Insertion.ReferencePacketRangeStartOffset;
                    referenceEnd = item.Offset;
                    sourceStart = range.StartOffset;
                    sourceEnd = range.EndOffset;
                }
                else
                {
                    referenceStart = Math.Max(referenceStart, item.Insertion.ReferencePacketRangeStartOffset);
                    referenceEnd = Math.Min(referenceEnd, item.Offset);
                    sourceStart = Math.Max(sourceStart, range.StartOffset);
                    sourceEnd = Math.Min(sourceEnd, range.EndOffset);
                }
                group.Add((item.Offset, item.Insertion));
                pids.Add(item.Insertion.TargetPid);
                sourcePids.Add(item.Insertion.SourcePid);
            }
            CompleteGroup();
        }
        return result;
    }

    private static List<InterleavedReplacementGroup> BuildInterleavedReplacementGroups(
        TsCheckResult catalog,
        IReadOnlyList<TsPacketReplacement>? replacements)
    {
        if (replacements is null || replacements.Count < 2)
            return [];

        var candidates = replacements
            .Where(item => item.PreserveSourceInterleaving && !item.ElementaryPayloadOnly)
            .Select(item =>
            {
                if (!catalog.Pids.TryGetValue(item.TargetPid, out var summary) ||
                    summary.StreamType is not { } streamType ||
                    summary.ProgramNumber is not { } programNumber)
                {
                    return null;
                }
                var isVideo = TsStreamTypes.IsVideo(streamType);
                var isAudio = TsStreamTypes.IsAudio(
                    streamType, summary.SupplementaryStreamType);
                return isVideo || isAudio
                    ? new InterleavedReplacementCandidate(item, programNumber, isVideo)
                    : null;
            })
            .Where(item => item is not null)
            .Cast<InterleavedReplacementCandidate>()
            .ToArray();

        var result = new List<InterleavedReplacementGroup>();
        foreach (var sourceProgram in candidates.GroupBy(item => (
                     item.Replacement.SourcePath, item.ProgramNumber)))
        {
            var remaining = sourceProgram
                .OrderBy(item => item.Replacement.ReferenceStartOffset)
                .ToList();
            while (remaining.Count > 0)
            {
                var seed = remaining[0];
                remaining.RemoveAt(0);
                var cluster = new List<InterleavedReplacementCandidate> { seed };
                var referenceIntersectionStart = seed.Replacement.ReferenceStartOffset;
                var referenceIntersectionEnd = seed.Replacement.ReferenceEndOffset;
                var sourceIntersectionStart = seed.Replacement.SourceStartOffset;
                var sourceIntersectionEnd = seed.Replacement.SourceEndOffset;

                for (var index = 0; index < remaining.Count;)
                {
                    var candidate = remaining[index];
                    var replacement = candidate.Replacement;
                    var nextReferenceStart = Math.Max(
                        referenceIntersectionStart, replacement.ReferenceStartOffset);
                    var nextReferenceEnd = Math.Min(
                        referenceIntersectionEnd, replacement.ReferenceEndOffset);
                    var nextSourceStart = Math.Max(
                        sourceIntersectionStart, replacement.SourceStartOffset);
                    var nextSourceEnd = Math.Min(
                        sourceIntersectionEnd, replacement.SourceEndOffset);
                    if (nextReferenceStart >= nextReferenceEnd ||
                        nextSourceStart >= nextSourceEnd)
                    {
                        index++;
                        continue;
                    }

                    cluster.Add(candidate);
                    referenceIntersectionStart = nextReferenceStart;
                    referenceIntersectionEnd = nextReferenceEnd;
                    sourceIntersectionStart = nextSourceStart;
                    sourceIntersectionEnd = nextSourceEnd;
                    remaining.RemoveAt(index);
                }

                // 只有同时包含视频与音频时，跨 PID 的来源交织才有明确意义。单轨或
                // 纯音频替换继续沿用原路径，避免无收益地改变既有输出行为。
                // 歧义轨道可能让同一辅助 PID 暂时映射到多个目标 PID；联合写出无法用
                // 一个来源包同时表达多条目标轨，遇到这种情况回退到原有独立替换路径。
                var replacementsInCluster = cluster
                    .Select(item => item.Replacement)
                    .ToArray();
                var hasUniqueSourcePids = replacementsInCluster
                    .Select(item => item.SourcePid)
                    .Distinct()
                    .Count() == replacementsInCluster.Length;
                var hasUniqueTargetPids = replacementsInCluster
                    .Select(item => item.TargetPid)
                    .Distinct()
                    .Count() == replacementsInCluster.Length;
                if (cluster.Exists(item => item.IsVideo) &&
                    cluster.Exists(item => !item.IsVideo) &&
                    hasUniqueSourcePids && hasUniqueTargetPids)
                {
                    result.Add(new InterleavedReplacementGroup(replacementsInCluster));
                }
            }
        }
        return result;
    }

    private static bool IsInsideDiscardRange(
        IReadOnlyDictionary<int, (long ReferenceStartOffset, long ReferenceEndOffset)[]> rangesByPid,
        int pid,
        long fileOffset)
    {
        if (!rangesByPid.TryGetValue(pid, out var ranges))
            return false;
        foreach (var range in ranges)
        {
            if (fileOffset < range.ReferenceStartOffset)
                return false;
            if (fileOffset < range.ReferenceEndOffset)
                return true;
        }
        return false;
    }

    private sealed record InterleavedReplacementCandidate(
        TsPacketReplacement Replacement,
        int ProgramNumber,
        bool IsVideo);

    private sealed class InterleavedReplacementGroup(TsPacketReplacement[] replacements)
    {
        public TsPacketReplacement[] Replacements { get; } = replacements;
        public string SourcePath { get; } = replacements[0].SourcePath;
        // 选择各参考区间的交集起点：此前仍健康的轨道包先正常写出，已经进入损坏
        // 区域的轨道包暂时丢弃；到所有轨道都可安全替换时再一次写入来源复用片段。
        public long ReferenceInsertOffset { get; } = replacements.Max(
            item => item.ReferenceStartOffset);
        public long SourceStartOffset { get; } = replacements.Min(
            item => item.SourceStartOffset);
        public long SourceEndOffset { get; } = replacements.Max(
            item => item.SourceEndOffset);
    }

    private sealed class ActiveReplacementWriter(
        TsPacketReplacement replacement, byte[] packets, int startContinuityCounter)
    {
        public TsPacketReplacement Replacement { get; } = replacement;
        public int ReferencePacketsSeen { get; set; }
        public int PacketsWritten { get; private set; }
        public int NextContinuityCounter { get; private set; } = startContinuityCounter;

        public void CopyNextPacket(Span<byte> destination)
        {
            packets.AsSpan(PacketsWritten * PacketSize, PacketSize).CopyTo(destination);
            var hasPayload = ((((destination[3] >> 4) & 0x03) & 0x01) != 0);
            destination[3] = (byte)((destination[3] & 0xF0) | NextContinuityCounter);
            if (hasPayload)
                NextContinuityCounter = (NextContinuityCounter + 1) & 0x0F;
            PacketsWritten++;
        }
    }

    private sealed class ActiveElementaryReplacementWriter(
        TsPacketReplacement replacement, byte[] elementaryPayload)
    {
        public TsPacketReplacement Replacement { get; } = replacement;
        private int Offset { get; set; }
        public bool IsComplete => Offset == elementaryPayload.Length;

        public void ReplacePayload(Span<byte> packet)
        {
            if (!TryGetElementaryPayload(packet, out var payload))
                return;
            if (Offset + payload.Length > elementaryPayload.Length)
                throw new TsRepairException(TsRepairErrorCode.ReferenceChanged);
            elementaryPayload.AsSpan(Offset, payload.Length).CopyTo(payload);
            Offset += payload.Length;
        }
    }

    private static bool TryGetElementaryPayload(Span<byte> packet, out Span<byte> payload)
    {
        payload = default;
        var adaptationControl = (packet[3] >> 4) & 0x03;
        if ((adaptationControl & 0x01) == 0)
            return false;
        var payloadOffset = 4;
        if ((adaptationControl & 0x02) != 0)
            payloadOffset += packet[4] + 1;
        if (payloadOffset >= PacketSize)
            return false;
        if ((packet[1] & 0x40) != 0)
        {
            if (payloadOffset + 9 > PacketSize || packet[payloadOffset] != 0 ||
                packet[payloadOffset + 1] != 0 || packet[payloadOffset + 2] != 1)
            {
                return false;
            }
            payloadOffset += 9 + packet[payloadOffset + 8];
            if (payloadOffset > PacketSize)
                return false;
        }
        payload = packet[payloadOffset..];
        return !payload.IsEmpty;
    }

    private static void RewriteContinuityPreservingGaps(
        Span<byte> packet,
        int pid,
        int[] pendingContinuity,
        int[] continuityOffsets,
        bool[] hasContinuityOffset)
    {
        var adaptationControl = (packet[3] >> 4) & 0x03;
        var hasPayload = (adaptationControl & 0x01) != 0;
        var originalCounter = packet[3] & 0x0F;
        if (hasPayload)
        {
            if (pendingContinuity[pid] >= 0)
            {
                // 区域包数变化后只计算一个固定 CC 偏移。后续仍以参考包原始 CC 为基础，
                // 因而真实的重复包或跳号不会被顺序重编号掩盖。
                continuityOffsets[pid] =
                    (pendingContinuity[pid] - originalCounter + 16) & 0x0F;
                hasContinuityOffset[pid] = true;
                pendingContinuity[pid] = -1;
            }
            var counter = hasContinuityOffset[pid]
                ? (originalCounter + continuityOffsets[pid]) & 0x0F
                : originalCounter;
            packet[3] = (byte)((packet[3] & 0xF0) | counter);
        }
        else
        {
            var counter = pendingContinuity[pid] >= 0
                ? (pendingContinuity[pid] + 15) & 0x0F
                : hasContinuityOffset[pid]
                    ? (originalCounter + continuityOffsets[pid]) & 0x0F
                    : originalCounter;
            packet[3] = (byte)((packet[3] & 0xF0) | counter);
        }
    }

    private static void TrackServiceInformationContinuity(
        ReadOnlySpan<byte> packet,
        int pid,
        int[] nextContinuity,
        bool[] hasContinuity)
    {
        if ((packet[1] & 0x80) != 0)
        {
            hasContinuity[pid] = false;
            return;
        }

        var adaptationControl = (packet[3] >> 4) & 0x03;
        if ((adaptationControl & 0x02) != 0 && packet[4] > 0 &&
            (packet[5] & 0x80) != 0)
        {
            hasContinuity[pid] = false;
        }
        if ((adaptationControl & 0x01) == 0)
            return;

        nextContinuity[pid] = ((packet[3] & 0x0F) + 1) & 0x0F;
        hasContinuity[pid] = true;
    }

    private static void TrackWrittenContinuity(
        ReadOnlySpan<byte> packets,
        int[] nextContinuity,
        bool[] hasContinuity)
    {
        for (var offset = 0; offset + PacketSize <= packets.Length; offset += PacketSize)
        {
            var packet = packets.Slice(offset, PacketSize);
            if (packet[0] != 0x47)
                continue;
            var pid = ((packet[1] & 0x1F) << 8) | packet[2];
            var adaptationControl = (packet[3] >> 4) & 0x03;
            if ((packet[1] & 0x80) != 0 ||
                (adaptationControl & 0x02) != 0 && packet[4] > 0 &&
                (packet[5] & 0x80) != 0)
            {
                hasContinuity[pid] = false;
                continue;
            }
            if ((adaptationControl & 0x01) == 0)
                continue;

            nextContinuity[pid] = ((packet[3] & 0x0F) + 1) & 0x0F;
            hasContinuity[pid] = true;
        }
    }

    private static bool HasUnexpectedServiceInformationContinuity(
        ReadOnlySpan<byte> packet,
        int pid,
        int[] nextContinuity,
        bool[] hasContinuity)
    {
        var adaptationControl = (packet[3] >> 4) & 0x03;
        return (packet[1] & 0x80) == 0 &&
               (adaptationControl & 0x01) != 0 &&
               hasContinuity[pid] &&
               (packet[3] & 0x0F) != nextContinuity[pid] &&
               (packet[3] & 0x0F) != ((nextContinuity[pid] + 15) & 0x0F);
    }

    private static bool IsNearLargeGapBoundary(
        long fileOffset,
        long[] boundaries)
    {
        if (boundaries.Length == 0)
            return false;
        // SI 包数量很多而缺口数可能达到数千；对有序边界二分，仅检查插入点两侧，
        // 避免输出热路径退化为“SI 包数 × 缺口数”的线性扫描。
        var index = Array.BinarySearch(boundaries, fileOffset);
        if (index >= 0)
            return true;
        index = ~index;
        var tolerance = ReadBufferSize * 4L;
        return index < boundaries.Length && boundaries[index] - fileOffset <= tolerance ||
               index > 0 && fileOffset - boundaries[index - 1] <= tolerance;
    }

    internal static byte[] BuildPatSection(TsCheckResult catalog, HashSet<int> selectedPrograms) =>
        TsPsiSectionBuilder.BuildPatSection(catalog, selectedPrograms);

    private static bool TryWritePcrOnlyPacket(ReadOnlySpan<byte> source, byte[] outputBuffer, ref int outputLength)
    {
        var adaptationControl = (source[3] >> 4) & 0x03;
        var adaptationLength = source[4];
        // TEI 包中的 PCR 同样不可信；损坏包还可能声明超过 188 字节边界的
        // adaptation field。过滤时应直接丢弃，不能让纯音频输出携带坏时钟或切片越界。
        if ((source[1] & 0x80) != 0 ||
            (adaptationControl & 0x02) == 0 || adaptationLength is < 7 or > 183 ||
            5 + adaptationLength > source.Length || (source[5] & 0x10) == 0)
            return false;

        // PCR 可能与未选中的视频 payload 共用一个 PID。把该包改成仅含 adaptation field 的
        // PCR 包，既保留节目时钟，又不会把未选择的媒体数据带入输出文件。
        var packet = outputBuffer.AsSpan(outputLength, PacketSize);
        packet.Fill(0xFF);
        packet[0] = 0x47;
        packet[1] = (byte)(source[1] & ~0x40);
        packet[2] = source[2];
        packet[3] = (byte)(0x20 | (source[3] & 0x0F));
        packet[4] = 183;
        source.Slice(5, adaptationLength).CopyTo(packet[5..]);
        outputLength += PacketSize;
        return true;
    }

    internal static byte[] BuildPmtSection(TsCheckProgramSummary program, IReadOnlySet<int> selectedPids) =>
        TsPsiSectionBuilder.BuildPmtSection(program, selectedPids);

    internal static void WriteCrc(Span<byte> section) => TsPsiSectionBuilder.WriteCrc(section);
}
