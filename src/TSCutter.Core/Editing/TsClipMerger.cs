using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;

namespace TSCutter.Core.Editing;

/// <summary>规范化后的合并区间：按起点排序，重叠或相接的区间已合并，位置为源文件字节偏移。</summary>
public readonly record struct TsClipMergeSegment(
    long StartPosition,
    long EndPosition,
    double StartTimeSeconds,
    double EndTimeSeconds);

/// <summary>合并时使用的流与时间参数；PID 与节目号都指源文件中的值。</summary>
public sealed class TsClipMergeOptions
{
    /// <summary>用于接续时间线的视频 PID；-1 表示没有视频，只按音频和 PCR 接续。</summary>
    public int VideoPid { get; init; } = -1;

    /// <summary>需要按帧补齐片尾、参与接缝计算的音轨；为空且有多个区间时按切点附近的 PMT 补齐。</summary>
    public IReadOnlyList<int> AudioPids { get; init; } = [];

    /// <summary>按 PMT 补齐音轨时只取该节目；null 表示全部节目。</summary>
    public int? ProgramId { get; init; }

    /// <summary>音频相对视频的延迟（90 kHz，正数推后），只改写音轨 PES 的 PTS/DTS。</summary>
    public long AudioOffset90k { get; init; }

    /// <summary>音频延迟作用的节目号；null 表示全部音轨，只适用于单节目输入。</summary>
    public int? AudioDelayProgramId { get; init; }

    /// <summary>
    /// 源文件开头的节目清单（<see cref="TsProgramFilterWriter.ReadCatalogAsync"/> 的结果）。切点附近读不到延迟目标节目的 PMT 时，
    /// 用其中该节目的音轨；为 null 时需要才从源文件开头读取。
    /// </summary>
    public TsCheckResult? SourceCatalog { get; init; }

    /// <summary>
    /// 在写入每个区间的任何包之前调用，参数为区间在源文件中的起点，以及该区间时间戳的校正量（90 kHz，不含音频延迟）。
    /// </summary>
    public Action<long, long>? SegmentStarting { get; init; }

    /// <summary>在 <see cref="SegmentStarting"/> 之后调用，参数为区间序号，返回该区间的 DVB 字幕；null 表示原样复制。</summary>
    public Func<int, TsClipMergeDvbSubtitles?>? DvbSubtitles { get; init; }

    /// <summary>在写入第二个及之后的区间之前调用，给出接缝处各轨道在输出中的位置；没有视频时不调用。</summary>
    public Action<TsClipMergeJoin>? JoinStarting { get; init; }
}

/// <summary>接缝之后的区间在输出中的起点（90 kHz）：首个画面与各音轨最早的 PTS，音轨按 PID 给出，含音频延迟。</summary>
public sealed record TsClipMergeJoin(long VideoStart, IReadOnlyDictionary<int, long> AudioStarts);

/// <summary>合并结果统计；<see cref="PacketBytes"/> 是写给输出的包字节数，不含输出自身另加的内容。</summary>
public sealed class TsClipMergeStatistics
{
    public required long PacketBytes { get; init; }
    public required int SegmentCount { get; init; }
    public required long RewrittenPcrCount { get; init; }
    public required long RewrittenTimestampCount { get; init; }
    public required long RewrittenContinuityCount { get; init; }
    public required TimeSpan Elapsed { get; init; }
}

/// <summary>
/// 合并输出。宿主负责创建文件、节目筛选和导出检测；合并按顺序写入整包，结束时调用 <see cref="CompleteAsync"/>。
/// </summary>
public interface ITsClipMergeOutput
{
    /// <summary>
    /// 开始写入一个从 <paramref name="position"/> 起的新区间，在该区间的任何包之前调用。
    /// 需要按切点处节目表筛选的输出可从 <paramref name="source"/> 回读切点之前的内容；读取会移动其位置。
    /// </summary>
    ValueTask BeginSegmentAsync(Stream source, long position, CancellationToken cancellationToken);

    /// <summary>写入按包长紧密排列的若干包；<paramref name="sourcePosition"/> 是首包对应的源偏移，仅用于诊断。</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> packets, long sourcePosition, CancellationToken cancellationToken);

    /// <summary>
    /// 上一次 <see cref="WriteAsync"/> 交来的第 <paramref name="index"/> 个包是否原样写入了输出；接缝时钟只统计实际写出的 PCR。
    /// 按节目筛选的输出在块内随源中换表调整路由，结果须在整块写入后逐包取得。
    /// </summary>
    bool Wrote(int index);

    ValueTask CompleteAsync(CancellationToken cancellationToken);
}

/// <summary>把全部包原样写入一个流的合并输出。</summary>
public sealed class TsClipMergeStreamOutput(Stream stream) : ITsClipMergeOutput
{
    public ValueTask BeginSegmentAsync(Stream source, long position, CancellationToken cancellationToken) => default;

    public ValueTask WriteAsync(ReadOnlyMemory<byte> packets, long sourcePosition, CancellationToken cancellationToken) =>
        stream.WriteAsync(packets, cancellationToken);

    public bool Wrote(int index) => true;

    public ValueTask CompleteAsync(CancellationToken cancellationToken) => new(stream.FlushAsync(cancellationToken));
}

/// <summary>
/// 将同一 TS/M2TS 源中的多个区间合并为连续输出：在接缝处接续 PCR、PTS/DTS、连续计数器和 M2TS 到达时间戳，
/// 并按帧补齐被切断的音频。先用 <see cref="PrepareAsync"/> 校验区间并确定音轨，再由宿主创建输出后调用 <see cref="WriteAsync"/>。
/// </summary>
public sealed class TsClipMerger
{
    /// <summary>切点前后为读取完整 PES 头、音频帧和下一帧时间戳最多额外扫描的字节数。</summary>
    public const long MaximumScanBytes = 64L * 1024 * 1024;

    /// <summary>从切点起读取 PMT 以确定音轨时的最大字节数。</summary>
    public const int ProgramTableProbeBytes = 4 * 1024 * 1024;

    private const int ReadPacketCount = 4096;

    private readonly Stream _source;
    private readonly TsPacketLayout _layout;
    private readonly TsClipMergeOptions _options;
    private readonly IReadOnlyList<int> _audioPids;
    private readonly bool[]? _delayedPids;
    private readonly long _sourceLength;

    private TsClipMerger(Stream source, TsPacketLayout layout, IReadOnlyList<TsClipMergeSegment> segments,
        TsClipMergeOptions options, IReadOnlyList<int> audioPids, IReadOnlyList<int> delayedAudioPids)
    {
        _source = source;
        _layout = layout;
        Segments = segments;
        _options = options;
        _audioPids = audioPids;
        DelayedAudioPids = delayedAudioPids;
        if (options.AudioOffset90k != 0)
        {
            _delayedPids = new bool[8192];
            foreach (var pid in delayedAudioPids)
                _delayedPids[pid & 0x1FFF] = true;
        }
        _sourceLength = source.Length;
    }

    public IReadOnlyList<TsClipMergeSegment> Segments { get; }

    /// <summary>施加音频延迟的音轨 PID，按数值排序；没有延迟时为空。</summary>
    public IReadOnlyList<int> DelayedAudioPids { get; }

    public long TotalBytes => Segments.Sum(item => item.EndPosition - item.StartPosition);

    /// <summary>
    /// 校验并规范化区间、确定参与接缝的音轨。没有可用区间时抛出 <see cref="TsClipMergeErrorCode.InvalidRange"/>；
    /// 不写任何输出。<paramref name="source"/> 须可定位，合并期间由调用方保持打开。
    /// </summary>
    public static async Task<TsClipMerger> PrepareAsync(Stream source, TsPacketLayout layout,
        IReadOnlyList<TsClipMergeRange> ranges, TsClipMergeOptions options, CancellationToken cancellationToken = default)
    {
        layout.EnsureSupported();
        var length = source.Length;
        var segments = NormalizeRanges(ranges, length, layout);
        if (!layout.IsM2ts && segments.Count > 0 && segments[^1].EndPosition == length)
        {
            var end = TsPacketRecovery.CompleteEnd(source, layout, length);
            if (end <= segments[^1].StartPosition)
                segments.RemoveAt(segments.Count - 1);
            else
                segments[^1] = segments[^1] with { EndPosition = end };
        }
        if (segments.Count == 0)
            throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);

        // 片段长度不是整包时，在创建输出前核对实际出点，避免把标在包内的出点当作中途失步。
        foreach (var segment in segments)
        {
            if ((segment.EndPosition - segment.StartPosition) % layout.PacketSize == 0)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (segment.EndPosition - segment.StartPosition < layout.PacketSize)
                throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
            source.Position = segment.EndPosition - layout.PacketSize;
            if (source.ReadByte() != TsPacket.SyncByte)
                throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
        }

        // 私有音频（如 DRA）未必被解复用器识别成音轨；无音轨清单时从切点附近的 PMT 补齐。
        var audioPids = segments.Count > 1 && options.AudioPids.Count == 0
            ? await ReadAudioPidsAsync(source, segments[0].StartPosition, options.ProgramId, cancellationToken).ConfigureAwait(false)
            : options.AudioPids;
        // 未设置延迟时，无需额外查找要调整延迟的音轨；接缝处仍会校正时间戳。
        var delayedAudioPids = options.AudioOffset90k == 0
            ? []
            : await ResolveDelayedAudioPidsAsync(source, segments[0].StartPosition, options, audioPids, cancellationToken)
                .ConfigureAwait(false);
        return new TsClipMerger(source, layout, segments, options, audioPids, delayedAudioPids);
    }

    /// <summary>
    /// 确定施加音频延迟的音轨。参与接缝计算的音轨可以跨节目，延迟只作用于目标节目：先按切点附近的 PMT 取该节目的音轨，
    /// 读不到时用源文件开头节目清单中该节目的音轨（排除切点附近已归属其他节目的 PID），仍无法确定时抛出
    /// <see cref="TsClipMergeErrorCode.AudioDelayTracksUnavailable"/>。未指定节目时作用于全部音轨，切点附近有多个节目的音轨或找不到音轨时同样报错。
    /// </summary>
    private static async Task<IReadOnlyList<int>> ResolveDelayedAudioPidsAsync(Stream source, long start,
        TsClipMergeOptions options, IReadOnlyList<int> knownAudioPids, CancellationToken token)
    {
        var inventory = await ReadStreamInventoryAsync(source, start, token).ConfigureAwait(false);
        var nearAudio = inventory.Pids.Values.Where(pid => pid.StreamType is { } type &&
            TsStreamTypes.IsAudio(type, pid.SupplementaryStreamType)).ToArray();
        if (options.AudioDelayProgramId is not { } target)
        {
            if (nearAudio.Select(pid => pid.ProgramNumber).OfType<int>().Distinct().Skip(1).Any())
                throw new TsClipMergeException(TsClipMergeErrorCode.AudioDelayTracksUnavailable);
            // 缺少节目表的片段读不到 PMT，沿用调用方已知的音轨。
            var all = (nearAudio.Length > 0 ? nearAudio.Select(pid => pid.Pid) : knownAudioPids).Distinct().Order().ToArray();
            return all.Length > 0 ? all : throw new TsClipMergeException(TsClipMergeErrorCode.AudioDelayTracksUnavailable);
        }

        var near = nearAudio.Where(pid => pid.ProgramNumber == target).Select(pid => pid.Pid).Order().ToArray();
        if (near.Length > 0)
            return near;        var catalog = options.SourceCatalog;
        if (catalog is null)
        {
            source.Position = 0;
            catalog = await TsProgramFilterWriter.ReadCatalogAsync(source, "", token).ConfigureAwait(false);
        }
        var fallback = catalog.Programs.TryGetValue(target, out var program)
            ? program.GetAudioPids().Where(pid => !inventory.Pids.TryGetValue(pid, out var summary) ||
                summary.ProgramNumber is null || summary.ProgramNumber == target).ToArray()
            : [];
        return fallback.Length > 0
            ? fallback
            : throw new TsClipMergeException(TsClipMergeErrorCode.AudioDelayTracksUnavailable, target);
    }

    /// <summary>
    /// 按起点排序并合并重叠或相接的区间。起点 0 表示首包，终点不大于 0 表示文件末尾；
    /// M2TS 两端须对齐包边界；普通 TS 可能在中途失步，按实际包头读取。时间不递增的区间被忽略。
    /// </summary>
    public static List<TsClipMergeSegment> NormalizeRanges(IReadOnlyList<TsClipMergeRange> source,
        long fileLength, TsPacketLayout layout)
    {
        var fileStart = layout.PacketOffset;
        var ranges = new List<TsClipMergeSegment>(source.Count);
        foreach (var item in source)
        {
            var start = item.StartPosition == 0 ? fileStart : item.StartPosition;
            if (start < 0 || start > fileLength || layout.IsM2ts && !layout.IsAligned(start))
                throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
            var end = item.EndPosition > 0 ? Math.Min(item.EndPosition, fileLength) : fileLength;
            if (layout.IsM2ts && end == fileLength)
                end = layout.AlignPosition(fileLength);
            if (end <= start || item.EndTimeSeconds <= item.StartTimeSeconds)
                continue;
            if (layout.IsM2ts && !layout.IsAligned(end))
                throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
            ranges.Add(new TsClipMergeSegment(start, end, item.StartTimeSeconds, item.EndTimeSeconds));
        }

        ranges.Sort(static (left, right) => left.StartPosition.CompareTo(right.StartPosition));
        var merged = new List<TsClipMergeSegment>(ranges.Count);
        foreach (var item in ranges)
        {
            if (merged.Count == 0 || item.StartPosition > merged[^1].EndPosition)
            {
                merged.Add(item);
                continue;
            }

            var previous = merged[^1];
            merged[^1] = previous with
            {
                EndPosition = Math.Max(previous.EndPosition, item.EndPosition),
                EndTimeSeconds = Math.Max(previous.EndTimeSeconds, item.EndTimeSeconds)
            };
        }

        return merged;
    }

    /// <summary>
    /// 依次写出各区间。<paramref name="programTables"/> 非空时先补写这些节目表 section，其 CC 与原表包衔接。
    /// 源文件变短或区间内无法恢复同步时抛出 <see cref="TsClipMergeErrorCode.SourceChanged"/>。
    /// </summary>
    public async Task<TsClipMergeStatistics> WriteAsync(ITsClipMergeOutput output,
        IReadOnlyList<(int Pid, byte[] Data)>? programTables = null,
        IProgress<TsClipMergeProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var source = _source;
        var layout = _layout;
        var ranges = Segments;
        var audioPids = _audioPids;
        var delayedPids = _delayedPids;
        var audioOffset = _options.AudioOffset90k;
        var stride = layout.PacketSize;
        var stopwatch = Stopwatch.StartNew();
        using var splitHeaderReader = new TsSplitPesHeaderReader();
        var splitTimestampRewriter = new TsSplitPesTimestampRewriter();
        var totalBytes = TotalBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(stride * ReadPacketCount);
        var lastPayloadContinuity = new int[8192];
        var segmentContinuityOffsets = new int[8192];
        Array.Fill(lastPayloadContinuity, -1);
        long processedBytes = 0;
        long rewrittenPcrCount = 0;
        long rewrittenTimestampCount = 0;
        long rewrittenContinuityCount = 0;
        var pcrTimeline = new TsClipMergePcrTimeline();
        var previousTimeline = new TsClipMergeTimeline();
        previousTimeline.Reset(_options.VideoPid);
        // 只为实际音轨保留定额统计，不按全部 8192 个 PID 分配状态。
        TsClipMergeTimeline[] audioTimelines = audioPids.Count == 0 ? [] : new TsClipMergeTimeline[audioPids.Count];
        TsClipMergeTimeline[] audioHeads = audioPids.Count == 0 ? [] : new TsClipMergeTimeline[audioPids.Count];
        for (var index = 0; index < audioTimelines.Length; index++)
            audioTimelines[index].Reset(audioPids[index]);
        var previousCorrection = 0L;
        var expectedStartTime = ranges[0].StartTimeSeconds;

        uint lastArrivalTimestamp = 0;
        uint lastArrivalPermissions = 0;
        var hasArrivalTimestamp = false;
        long writtenBytes = 0;
        var insertedPackets = programTables is not null;
        var pesBoundary = new TsClipMergePesBoundary(ranges.Count > 1 ? audioPids : [], _options.VideoPid);
        try
        {
            if (programTables is not null)
            {
                uint arrivalHeader = 0;
                if (layout.IsM2ts)
                {
                    source.Position = ranges[0].StartPosition;
                    await source.ReadExactlyAsync(buffer.AsMemory(0, layout.PrefixSize), cancellationToken).ConfigureAwait(false);
                    arrivalHeader = BinaryPrimitives.ReadUInt32BigEndian(buffer);
                }
                // 新增表包与原始表包的 CC 连续衔接，音视频载荷保持原样。
                var prefix = TsProgramTablePacketizer.Create(programTables, layout, arrivalHeader, lastPayloadContinuity);
                await output.WriteAsync(prefix, ranges[0].StartPosition, cancellationToken).ConfigureAwait(false);
                writtenBytes += prefix.Length;
            }

            for (var rangeIndex = 0; rangeIndex < ranges.Count; rangeIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var range = ranges[rangeIndex];
                await output.BeginSegmentAsync(source, range.StartPosition, cancellationToken).ConfigureAwait(false);
                var audioFrames = ranges.Count > 1
                    ? await TsClipMergeAudioFrames.ReadAsync(source, range.StartPosition, range.EndPosition,
                        audioPids, layout, cancellationToken).ConfigureAwait(false)
                    : new TsClipMergeAudioFrames();
                var correction = (long)Math.Round((expectedStartTime - range.StartTimeSeconds) * 90_000.0);
                if (rangeIndex > 0 && (previousTimeline.HasPts || pcrTimeline.HasClocks ||
                    audioTimelines.Any(item => item.HasPts)))
                {
                    var head = await ReadTimelineHeadAsync(source, range, buffer, splitHeaderReader,
                            previousTimeline.Pid, audioTimelines, audioHeads, cancellationToken, layout,
                            pcrTimeline, previousTimeline.HasPts)
                        .ConfigureAwait(false);
                    if (previousTimeline.HasPts && head.HasPts)
                    {
                        // HEVC 前导帧可能早于起点关键帧，按实际最早 PTS 接续上一段末帧。
                        correction = previousTimeline.EndPts + previousCorrection - head.MinimumPts;
                        if (previousTimeline.HasDts && head.HasDts)
                            correction = LaterCorrection(correction,
                                previousTimeline.EndDts + previousCorrection - head.MinimumDts);
                    }
                    // 音频 PES 可能覆盖多帧并超过视频终点；同一偏移应用于全部音视频，
                    // 既保留片段内的音画关系，也避免接缝音轨倒退或重叠。
                    for (var index = 0; index < audioTimelines.Length; index++)
                        if (audioTimelines[index].HasPts && audioHeads[index].HasPts)
                            correction = LaterCorrection(correction,
                                audioTimelines[index].EndPts + previousCorrection - audioHeads[index].MinimumPts);
                    correction = pcrTimeline.ConstrainCorrection(correction);
                    if (_options.JoinStarting is { } joinStarting && previousTimeline.HasPts && head.HasPts)
                        joinStarting(new TsClipMergeJoin(head.FirstPts + correction, audioHeads.Where(item => item.HasPts)
                            .ToDictionary(item => item.Pid, item => item.MinimumPts + correction +
                                (delayedPids?[item.Pid] == true ? _options.AudioOffset90k : 0))));
                }
                _options.SegmentStarting?.Invoke(range.StartPosition, correction);
                if (rangeIndex > 0)
                {
                    var clockPrefix = pcrTimeline.CreateSwitchPrefix(layout, previousTimeline.Pid,
                        lastPayloadContinuity, ref lastArrivalTimestamp, lastArrivalPermissions);
                    if (clockPrefix.Length > 0)
                    {
                        await output.WriteAsync(clockPrefix, range.StartPosition, cancellationToken).ConfigureAwait(false);
                        writtenBytes += clockPrefix.Length;
                        hasArrivalTimestamp |= layout.IsM2ts;
                    }
                }
                var subtitles = _options.DvbSubtitles?.Invoke(rangeIndex);
                if (subtitles is { Start.Count: > 0 })
                {
                    if (layout.IsM2ts && !hasArrivalTimestamp)
                    {
                        // 首个区间沿用起点包的到达时间。
                        source.Position = range.StartPosition;
                        await source.ReadExactlyAsync(buffer.AsMemory(0, layout.PrefixSize), cancellationToken).ConfigureAwait(false);
                        var arrival = BinaryPrimitives.ReadUInt32BigEndian(buffer);
                        lastArrivalTimestamp = arrival & (1u << 30) - 1;
                        lastArrivalPermissions = arrival & ~((1u << 30) - 1);
                        hasArrivalTimestamp = true;
                    }
                    foreach (var subtitle in subtitles.Start)
                    {
                        var inserted = CreateInsertedPackets(subtitle.Pid, TsDvbSubtitle.CreatePes(subtitle.Data, subtitle.Pts + correction),
                            layout, lastPayloadContinuity, ref lastArrivalTimestamp, lastArrivalPermissions);
                        await output.WriteAsync(inserted, range.StartPosition, cancellationToken).ConfigureAwait(false);
                        writtenBytes += inserted.Length;
                        insertedPackets = true;
                    }
                }
                // 起点之前开始的字幕已完整补写，起点处余下的部分不写出；终点处不完整的补齐。
                pesBoundary.Include(subtitles?.Pids ?? [], _options.VideoPid);
                var endedSubtitles = new HashSet<int>();
                var timeline = new TsClipMergeTimeline();
                timeline.Reset(previousTimeline.Pid);
                for (var index = 0; index < audioTimelines.Length; index++)
                    audioTimelines[index].Reset(audioPids[index]);
                Array.Fill(segmentContinuityOffsets, int.MinValue);
                source.Position = range.StartPosition;
                var position = range.StartPosition;
                // 只在切点后局部读取缺少的音频续包，不延长所选视频，也不复制后续新 PES。
                var scanEnd = range.EndPosition + Math.Min(_sourceLength - range.EndPosition, MaximumScanBytes);
                scanEnd -= (scanEnd - range.EndPosition) % stride;
                pesBoundary.BeginSegment();
                long arrivalCorrection = 0;
                var firstArrival = true;

                while (position < range.EndPosition || pesBoundary.HasPending && position < scanEnd)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var inRange = position < range.EndPosition;
                    var requested = (int)Math.Min(inRange ? buffer.Length : stride * 512,
                        (inRange ? range.EndPosition : scanEnd) - position);
                    requested -= requested % stride;
                    if (requested == 0)
                        throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
                    await source.ReadExactlyAsync(buffer.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
                    var chunkStart = position;
                    var gapStart = -1L;
                    var outputCount = 0;
                    for (var offset = 0; offset < requested; offset += stride)
                    {
                        if (layout.GetPacketBody(buffer.AsSpan(), offset)[0] != TsPacket.SyncByte)
                        {
                            gapStart = chunkStart + offset;
                            if (layout.IsM2ts || gapStart == range.StartPosition || !inRange)
                                throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged, gapStart);
                            break;
                        }
                        if (chunkStart + offset >= range.EndPosition && !pesBoundary.HasPending)
                            break;
                        audioFrames.RewriteHead(layout.GetPacketBody(buffer.AsSpan(), offset), chunkStart + offset);
                        if (subtitles?.IsAfterEnd(layout.GetPacketBody(buffer.AsSpan(), offset), endedSubtitles) == true ||
                            !pesBoundary.KeepPacket(layout.GetPacketBody(buffer.AsSpan(), offset),
                                chunkStart + offset >= range.EndPosition))
                            continue;
                        TsSplitPesHeader splitHeader = default;
                        if ((rangeIndex + 1 < ranges.Count || correction != 0 || audioOffset != 0) &&
                            TsSplitPesHeaderReader.NeedsRead(layout.GetPacketBody(buffer.AsSpan(), offset)))
                            splitHeader = await splitHeaderReader.ReadAsync(source, buffer, chunkStart,
                                requested, offset, scanEnd, cancellationToken, layout).ConfigureAwait(false);
                        var packet = layout.GetPacketBody(buffer.AsSpan(), offset);
                        // 音轨的 PES 时间戳另加音频延迟；PCR 只按片段校正。
                        var pesCorrection = delayedPids is not null && delayedPids[((packet[1] & 31) << 8) | packet[2]]
                            ? correction + audioOffset : correction;

                        var transportError = (packet[1] & 0x80) != 0;
                        // 最后一段之后没有接缝；单段导出也无需统计时间戳。
                        if (rangeIndex + 1 < ranges.Count)
                        {
                            if (splitHeader.IsValid)
                                ObserveSplitHeader(splitHeader, ref timeline, audioTimelines);
                            else
                            {
                                timeline.Observe(packet);
                                ObserveAudio(packet, audioTimelines);
                            }
                        }
                        if (!transportError && (correction != 0 || pesCorrection != 0))
                        {
                            // 完整头在前读时已取得，分片在写入输出前完成改写。
                            // 重复包使用同一头片段，不能让重复的部分仍保留旧时间戳。
                            var continuation = splitTimestampRewriter.RewriteContinuation(packet);
                            if (!continuation && splitHeader.IsValid)
                            {
                                splitTimestampRewriter.Start(packet, splitHeader, pesCorrection);
                                rewrittenTimestampCount += splitHeader.Length == 19 ? 2 : 1;
                            }
                            else if (!continuation)
                                rewrittenTimestampCount += TsTimestampFieldCodec.RewritePesTimestamps(packet, pesCorrection);
                            if (correction != 0 && TsTimestampFieldCodec.RewritePcr(packet, correction))
                                rewrittenPcrCount++;
                        }

                        if (rangeIndex > 0)
                            pcrTimeline.MarkOutputStart(packet);

                        // 每个后续片段对各 PID 只计算一次固定 CC 偏移。这样既能消除人为
                        // 剪切产生的接缝跳号，又会完整保留片段内部原有的跳号、重复包和 TEI。
                        rewrittenContinuityCount += RewriteContinuity(
                            packet, rangeIndex + (insertedPackets ? 1 : 0), segmentContinuityOffsets, lastPayloadContinuity);
                        if (layout.IsM2ts)
                        {
                            var header = buffer.AsSpan(offset, layout.PrefixSize);
                            var arrival = BinaryPrimitives.ReadUInt32BigEndian(header);
                            const uint mask = (1u << 30) - 1;
                            // 后续片段的 ATS 接续上一包，并保留片段内间隔、30 位回绕和复制许可位。
                            if (firstArrival && hasArrivalTimestamp)
                                arrivalCorrection = (long)lastArrivalTimestamp + 1 - (arrival & mask);
                            firstArrival = false;
                            lastArrivalPermissions = arrival & ~mask;
                            lastArrivalTimestamp = (uint)((arrival & mask) + arrivalCorrection) & mask;
                            BinaryPrimitives.WriteUInt32BigEndian(header, (arrival & ~mask) | lastArrivalTimestamp);
                            hasArrivalTimestamp = true;
                        }
                        // 在原缓冲内压紧保留包，不为片头丢弃及片尾补齐另建媒体缓冲。
                        if (outputCount != offset)
                            buffer.AsSpan(offset, stride).CopyTo(buffer.AsSpan(outputCount, stride));
                        outputCount += stride;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, outputCount), chunkStart, cancellationToken).ConfigureAwait(false);
                    // 输出逐包决定是否写出（按节目筛选时路由可在块内随换表改变），写入后只观察实际写出的 PCR。
                    for (var offset = 0; offset < outputCount; offset += stride)
                    {
                        var packet = layout.GetPacketBody(buffer.AsSpan(), offset);
                        if ((packet[3] & 0x20) != 0 && packet[4] >= 1 && (packet[5] & 0x90) != 0 && output.Wrote(offset / stride))
                            pcrTimeline.ObserveOutput(packet);
                    }
                    position += requested;
                    writtenBytes += outputCount;
                    if (gapStart >= 0)
                    {
                        var copy = output as TsClipMergeStreamOutput;
                        position = await TsPacketRecovery.ResumeAsync(source, gapStart, range.EndPosition,
                            cancellationToken, copy).ConfigureAwait(false);
                        if (copy is not null)
                            writtenBytes += position - gapStart;
                    }
                    processedBytes += Math.Max(0, Math.Min(position, range.EndPosition) - chunkStart);
                    progress?.Report(new TsClipMergeProgress(
                        processedBytes,
                        totalBytes,
                        processedBytes / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds),
                        stopwatch.Elapsed));
                }
                splitTimestampRewriter.CompleteSegment();
                foreach (var tail in audioFrames.Tails)
                {
                    if (lastPayloadContinuity[tail.Pid] < 0)
                        continue;
                    var suffix = CreateInsertedPackets(tail.Pid, tail.Data, layout, lastPayloadContinuity,
                        ref lastArrivalTimestamp, lastArrivalPermissions);
                    await output.WriteAsync(suffix, range.EndPosition, cancellationToken).ConfigureAwait(false);
                    writtenBytes += suffix.Length;
                }
                for (var index = 0; index < audioTimelines.Length; index++)
                    if (audioFrames.EndPts.TryGetValue(audioTimelines[index].Pid, out var audioEnd))
                        audioTimelines[index].IncludeAudioFrameEnd(audioEnd);
                previousTimeline = timeline;
                previousCorrection = correction;
                expectedStartTime = range.EndTimeSeconds + correction / 90_000.0;
            }

            await output.CompleteAsync(cancellationToken).ConfigureAwait(false);
            // 正在录制的文件会在末尾继续追加，不影响已读取的区间；文件变短才说明来源被改动。
            if (source.Length < _sourceLength)
                throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);

            progress?.Report(new TsClipMergeProgress(
                totalBytes,
                totalBytes,
                totalBytes / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds),
                stopwatch.Elapsed));
            return new TsClipMergeStatistics
            {
                PacketBytes = writtenBytes,
                SegmentCount = ranges.Count,
                RewrittenPcrCount = rewrittenPcrCount,
                RewrittenTimestampCount = rewrittenTimestampCount,
                RewrittenContinuityCount = rewrittenContinuityCount,
                Elapsed = stopwatch.Elapsed
            };
        }
        catch (EndOfStreamException)
        {
            throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>把片尾补齐的音频帧或补写的 PES 打包成新包，CC 与 ATS 接续该 PID 和输出的上一包。</summary>
    private static byte[] CreateInsertedPackets(int pid, byte[] data, TsPacketLayout layout, int[] lastPayloadContinuity,
        ref uint lastArrivalTimestamp, uint lastArrivalPermissions)
    {
        var stride = layout.PacketSize;
        var packetCount = (data.Length + 183) / 184;
        var suffix = new byte[packetCount * stride];
        suffix.AsSpan().Fill(0xFF);
        var copied = 0;
        for (var index = 0; index < packetCount; index++)
        {
            var packet = layout.GetPacketBody(suffix.AsSpan(), index * stride);
            var count = Math.Min(184, data.Length - copied);
            packet[0] = 0x47;
            packet[1] = (byte)((pid >> 8) | (index == 0 ? 0x40 : 0));
            packet[2] = (byte)pid;
            var continuity = (lastPayloadContinuity[pid] + 1) & 15;
            lastPayloadContinuity[pid] = continuity;
            packet[3] = (byte)((count == 184 ? 0x10 : 0x30) | continuity);
            if (count < 184)
            {
                packet[4] = (byte)(183 - count);
                if (packet[4] > 0)
                    packet[5] = 0;
            }
            data.AsSpan(copied, count).CopyTo(packet[(188 - count)..]);
            copied += count;
            if (layout.IsM2ts)
            {
                lastArrivalTimestamp = (lastArrivalTimestamp + 1) & ((1u << 30) - 1);
                BinaryPrimitives.WriteUInt32BigEndian(suffix.AsSpan(index * stride, layout.PrefixSize),
                    lastArrivalPermissions | lastArrivalTimestamp);
            }
        }
        return suffix;
    }

    /// <summary>
    /// 从 <paramref name="start"/> 起读取 PMT，返回第一个视频流的 PID（按节目号、再按 PID 排序）；
    /// <paramref name="programId"/> 非空时只看该节目。找不到时返回 -1。
    /// </summary>
    public static async Task<int> FindVideoPidAsync(Stream source, long start, int? programId,
        CancellationToken cancellationToken = default)
    {
        var catalog = await ReadStreamInventoryAsync(source, start, cancellationToken).ConfigureAwait(false);
        return catalog.Pids.Values
            .Where(pid => pid.StreamType is { } type && TsStreamTypes.IsVideo(type) &&
                (programId is null || pid.ProgramNumber == programId))
            .OrderBy(pid => pid.ProgramNumber ?? int.MaxValue).ThenBy(pid => pid.Pid)
            .Select(pid => pid.Pid).DefaultIfEmpty(-1).First();
    }

    /// <summary>从 <paramref name="start"/> 起读取 PMT，返回指定 PID 的流类型；找不到时返回 null。</summary>
    public static async Task<int?> FindStreamTypeAsync(Stream source, long start, int pid, CancellationToken cancellationToken = default)
    {
        var catalog = await ReadStreamInventoryAsync(source, start, cancellationToken).ConfigureAwait(false);
        return catalog.Pids.TryGetValue(pid, out var summary) ? summary.StreamType : null;
    }

    private static async Task<IReadOnlyList<int>> ReadAudioPidsAsync(Stream source, long start,
        int? programId, CancellationToken token)
    {
        var catalog = await ReadStreamInventoryAsync(source, start, token).ConfigureAwait(false);
        return catalog.Pids.Values.Where(pid => pid.StreamType is { } type &&
            TsStreamTypes.IsAudio(type, pid.SupplementaryStreamType) &&
            (programId is null || pid.ProgramNumber == programId)).Select(pid => pid.Pid).ToArray();
    }

    /// <summary>从切点起最多读取 <see cref="ProgramTableProbeBytes"/>，按 PAT/PMT 列出各 PID 的流类型和所属节目。</summary>
    private static async Task<TsCheckResult> ReadStreamInventoryAsync(Stream source, long start, CancellationToken token)
    {
        const int maximumBytes = ProgramTableProbeBytes;
        using var analyzer = new TsStreamAnalyzer();
        analyzer.BeginSession("", new TsStreamAnalyzeOptions
        {
            InventoryOnly = true, MaxBytes = maximumBytes, Features = TsStreamAnalyzeFeatures.None
        });
        var buffer = ArrayPool<byte>.Shared.Rent(maximumBytes);
        try
        {
            source.Position = start;
            var count = (int)Math.Min(maximumBytes, source.Length - start);
            await source.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            analyzer.AppendOutput(buffer.AsSpan(0, count), token);
            return analyzer.CompleteSession(token);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task<TsClipMergeTimeline> ReadTimelineHeadAsync(
        Stream source, TsClipMergeSegment range, byte[] buffer, TsSplitPesHeaderReader splitHeaderReader, int videoPid,
        TsClipMergeTimeline[] previousAudio, TsClipMergeTimeline[] audioHeads,
        CancellationToken cancellationToken, TsPacketLayout layout,
        TsClipMergePcrTimeline pcrTimeline, bool requireVideoClock)
    {
        pcrTimeline.BeginHead();
        var stride = layout.PacketSize;
        var timeline = new TsClipMergeTimeline();
        timeline.Reset(videoPid);
        var headerScanEnd = range.EndPosition + Math.Min(source.Length - range.EndPosition, MaximumScanBytes);
        for (var index = 0; index < audioHeads.Length; index++)
            audioHeads[index].Reset(previousAudio[index].Pid);
        source.Position = range.StartPosition;
        // 只读起点及其前导帧，复用复制缓冲；异常素材最多额外读取 64 MiB。
        var end = range.StartPosition + Math.Min(range.EndPosition - range.StartPosition, MaximumScanBytes);
        while (source.Position <= end - stride)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunkStart = source.Position;
            var requested = (int)Math.Min(buffer.Length, end - chunkStart);
            requested -= requested % stride;
            await source.ReadExactlyAsync(buffer.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
            for (var offset = 0; offset < requested; offset += stride)
            {
                if (layout.GetPacketBody(buffer.AsSpan(), offset)[0] != TsPacket.SyncByte)
                {
                    var lost = chunkStart + offset;
                    if (layout.IsM2ts || lost == range.StartPosition)
                        throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged, lost);
                    await TsPacketRecovery.ResumeAsync(source, lost, end, cancellationToken).ConfigureAwait(false);
                    break;
                }
                TsSplitPesHeader splitHeader = default;
                if (TsSplitPesHeaderReader.NeedsRead(layout.GetPacketBody(buffer.AsSpan(), offset)))
                    splitHeader = await splitHeaderReader.ReadAsync(source, buffer, chunkStart,
                        requested, offset, headerScanEnd, cancellationToken, layout).ConfigureAwait(false);
                var packet = layout.GetPacketBody(buffer.AsSpan(), offset);
                pcrTimeline.ObserveHead(packet);
                if (splitHeader.IsValid)
                    ObserveSplitHeader(splitHeader, ref timeline, audioHeads);
                else
                {
                    timeline.Observe(packet);
                    ObserveAudio(packet, audioHeads);
                }
                if ((!requireVideoClock || timeline.HasSuccessor) && HasAudioHeads(previousAudio, audioHeads) &&
                    pcrTimeline.HasAllHeads)
                    return timeline;
            }
        }
        if (requireVideoClock && !timeline.HasSuccessor &&
            range.EndPosition - range.StartPosition > MaximumScanBytes)
            throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
        return timeline;
    }

    internal static long LaterCorrection(long current, long candidate)
    {
        const long wrap = 1L << 33;
        // 不同音轨在回绕两侧起步时可能相差一个完整周期，先对齐到视频的周期。
        var difference = ((candidate - current + wrap / 2) & (wrap - 1)) - wrap / 2;
        return current + Math.Max(0, difference);
    }

    private static void ObserveAudio(ReadOnlySpan<byte> packet, TsClipMergeTimeline[] timelines)
    {
        if ((packet[1] & 0x40) == 0)
            return;
        var pid = ((packet[1] & 31) << 8) | packet[2];
        for (var index = 0; index < timelines.Length; index++)
            if (timelines[index].Pid == pid)
                timelines[index].Observe(packet);
    }

    private static void ObserveSplitHeader(TsSplitPesHeader header, ref TsClipMergeTimeline video,
        TsClipMergeTimeline[] audio)
    {
        Span<byte> bytes = stackalloc byte[19];
        header.CopyTo(bytes);
        var data = bytes[..header.Length];
        video.ObserveHeader(header.Pid, data);
        for (var index = 0; index < audio.Length; index++)
            if (audio[index].Pid == header.Pid)
                audio[index].ObserveHeader(header.Pid, data);
    }

    private static bool HasAudioHeads(TsClipMergeTimeline[] previous, TsClipMergeTimeline[] heads)
    {
        for (var index = 0; index < previous.Length; index++)
            if (previous[index].HasPts && !heads[index].HasPts)
                return false;
        return true;
    }

    private static int RewriteContinuity(
        Span<byte> packet,
        int rangeIndex,
        int[] segmentOffsets,
        int[] lastPayloadContinuity)
    {
        var pid = ((packet[1] & 0x1F) << 8) | packet[2];
        var adaptationControl = (packet[3] >> 4) & 0x03;
        var hasPayload = (adaptationControl & 0x01) != 0;
        if (pid == 0x1FFF || adaptationControl == 0)
            return 0;

        var original = packet[3] & 0x0F;
        var changed = 0;
        if (rangeIndex > 0)
        {
            var offset = segmentOffsets[pid];
            if (offset == int.MinValue && (hasPayload || lastPayloadContinuity[pid] >= 0))
            {
                // 片头先出现无载荷包时也要应用同一偏移；它不推进 payload 的连续计数器。
                offset = lastPayloadContinuity[pid] < 0
                    ? 0
                    : (lastPayloadContinuity[pid] + (hasPayload ? 1 : 0) - original + 16) & 0x0F;
                segmentOffsets[pid] = offset;
            }
            if (offset != int.MinValue)
            {
                var rewritten = (original + offset) & 0x0F;
                if (rewritten != original)
                {
                    packet[3] = (byte)((packet[3] & 0xF0) | rewritten);
                    changed = 1;
                }
            }
        }

        if (hasPayload)
            lastPayloadContinuity[pid] = packet[3] & 0x0F;
        return changed;
    }
}
