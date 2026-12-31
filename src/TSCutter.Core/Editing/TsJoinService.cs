using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.Core.Editing;

/// <summary>
/// 一个源节目的半开字节区间。视频始终保留；<paramref name="TrackPids"/> 可另外指定同节目的轨道。
/// <paramref name="MatchTracksByOrder"/> 为 true 时，调用方已按与首段相同的顺序配对非主视频轨道。
/// </summary>
internal sealed record TsJoinSpan(string SourcePath, long StartPosition, long EndPosition, int ProgramId, int VideoPid,
    IReadOnlyList<int> TrackPids, bool MatchTracksByOrder = false, long? VideoLastFrameDuration90k = null)
{
    public (long Start90k, long End90k)? VideoPresentationWindow { get; init; }
    // 仅在原生写出器已经替换视频 PES 时使用。源节目校验始终读取原始 PMT。
    public TsStreamDefinition? EncodedVideo { get; init; }
    public IReadOnlyDictionary<int, TsStreamDefinition>? EncodedAudio { get; init; }
    public IReadOnlyList<int>? AudioWindowPids { get; init; }
    /// <summary>轨道由用户指定对应关系，语言可以与首段不同；输出的节目表沿用首段的语言。</summary>
    public bool IgnoreTrackLanguage { get; init; }
}

internal enum TsJoinError
{
    NoPcr, InvalidSelection, InvalidFrameDuration, MissingProgramTables, ScrambledOrUnselectedPcr, VideoTimestamps,
    TimestampEpoch, TracksOutsideProgram, ProgramLayout, TrackMapping, PcrPid, PcrTrack, DedicatedPcr, TrackSlot,
    TrackNotUnique, ProgramChanged, PcrEpoch, PcrGap, PcrPhase, PcrReset, PcrInterval, LatePes, PcrDiscontinuity,
    DtsUnknown, DtsPassed, MissingPcrSample, LeadingPes, TailPesLength, TailPesTrim, DolbyBoundary, NativeVideoEpoch,
    NativePackets, IncompletePacket, AudioWindow, AudioInterleave
}

internal sealed record TsJoinFailure(TsJoinError Code, string SourcePath, int? Pid, int? TrackNumber, bool Audio)
{
    // InvalidDataException 是密封类型；与 TS 包布局检查相同，保留异常类型并另附结构化诊断。
    public static InvalidDataException Create(TsJoinError code, string path, string diagnostic,
        int? pid = null, int? trackNumber = null, bool audio = false)
    {
        var exception = new InvalidDataException(diagnostic);
        exception.Data[typeof(TsJoinFailure)] = new TsJoinFailure(code, path, pid, trackNumber, audio);
        return exception;
    }

    public static TsJoinFailure? From(Exception exception) => exception.Data[typeof(TsJoinFailure)] as TsJoinFailure;
}

/// <summary>验证有序的 188 字节 TS 区间及其轨道映射。输出节目、轨道和 PCR PID 由首段确定。</summary>
internal sealed class TsJoinService(IMediaFileAccess mediaFileAccess)
{
    internal const int BufferSize = TsPacket.Size * 4096;
    private const long LargeClockReset90k = 10 * 90_000;

    /// <summary>按传入顺序预检各区间，不排序、不合并，也不写文件。起点为 0 时从首个同步字节开始，终点不大于 0 时读到最后一个完整包。</summary>
    public async Task<TsPreparedJoin> PrepareAsync(IReadOnlyList<TsJoinSpan> spans, CancellationToken token,
        bool alignAudio = false, TsJoinVideoPacketObserver? observeVideo = null, bool allowReinterleave = false)
    {
        if (spans.Count == 0)
            throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);

        List<PreparedSpan> prepared = new(spans.Count);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        using var headerReader = new TsSplitPesHeaderReader();
        try
        {
            foreach (var span in spans)
            {
                token.ThrowIfCancellationRequested();
                prepared.Add(await PrepareSpanAsync(span, prepared.Count == 0 ? null : prepared[0], buffer,
                    headerReader, alignAudio, token).ConfigureAwait(false));
            }
        }
        catch (EndOfStreamException)
        {
            throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (alignAudio)
            CheckDvbAc3Slots(prepared);
        var first = prepared[0];
        var program = first.Program;
        if (TsProgramTableTracker.HasPcr(program.PcrPid) && !prepared.Any(span => span.HasVerifiedPcr))
            throw ProgramError(TsJoinError.NoPcr, first.Range.SourcePath,
                "The selected spans contain no usable PCR for the output program.");
        var tables = BuildTables(first);
        var join = new TsPreparedJoin(mediaFileAccess, prepared, tables);
        if (alignAudio)
        {
            try
            {
                var audioPlan = await TsJoinAudioPlan.CreateAsync(mediaFileAccess, prepared, token).ConfigureAwait(false);
                while (true)
                {
                    join = new TsPreparedJoin(mediaFileAccess, prepared, tables, audioPlan);
                    try
                    {
                        await join.WriteAsync(Stream.Null, null, token).ConfigureAwait(false);
                        break;
                    }
                    catch (InvalidDataException error) when (TsPreparedJoin.TailPlacementConflict(error) is { } incoming &&
                        audioPlan.HandoffTo(incoming) is null)
                    {
                        audioPlan = await audioPlan.PlaceTailAsync(mediaFileAccess, incoming, token).ConfigureAwait(false);
                    }
                }
            }
            catch (InvalidDataException error) when (allowReinterleave && TsJoinFailure.From(error)?.Code == TsJoinError.AudioInterleave &&
                first.SelectedPids.All(pid => pid == first.Range.VideoPid || first.Tracks[pid].AudioFormat is not null))
            {
                // 重新计算完整的音频窗口，不复用试排时移动过的包。仍需检查窗口、节目和轨道。
                var audioPlan = await TsJoinAudioPlan.CreateAsync(mediaFileAccess, prepared, token, reinterleave: true).ConfigureAwait(false);
                join = new TsPreparedJoin(mediaFileAccess, prepared, tables, audioPlan, reinterleave: true);
                await join.WriteAsync(Stream.Null, null, token).ConfigureAwait(false);
            }
        }
        // 视频验证会累积状态，因此只向验证器传入最终布局，不传入试排失败的包序列。
        if (observeVideo is not null)
            await join.WriteAsync(Stream.Null, null, token, observeVideo).ConfigureAwait(false);
        return join;
    }

    internal static (int Pid, byte[] Data)[] BuildTables(PreparedSpan first)
    {
        var program = first.Program;
        var streams = first.SelectedPids.Select(pid => new TsPsiSectionBuilder.PmtStream(pid, first.OutputDefinition(pid)))
            .ToArray();
        return
        [
            (0, TsPsiSectionBuilder.BuildPat(first.TransportStreamId, 0, [new(program.ProgramNumber, program.PmtPid)])),
            (program.PmtPid, TsPsiSectionBuilder.BuildPmt(program.ProgramNumber, 0, program.PcrPid,
                program.ProgramDescriptors, streams))
        ];
    }

    private async Task<PreparedSpan> PrepareSpanAsync(TsJoinSpan span, PreparedSpan? first, byte[] buffer,
        TsSplitPesHeaderReader headerReader, bool alignAudio, CancellationToken token)
    {
        var path = Path.GetFullPath(span.SourcePath);
        if (span.ProgramId is <= 0 or > ushort.MaxValue || !IsProgramPid(span.VideoPid) ||
            span.TrackPids.Any(pid => !IsProgramPid(pid)) || span.TrackPids.Distinct().Count() != span.TrackPids.Count)
            throw ProgramError(TsJoinError.InvalidSelection, path, "Invalid program or track selection.");
        if (span.VideoLastFrameDuration90k is <= 0 or >= (1L << 32))
            throw ProgramError(TsJoinError.InvalidFrameDuration, path, "Invalid final video frame duration.");
        int[] orderedPids = [span.VideoPid, .. span.TrackPids.Where(pid => pid != span.VideoPid)];
        var selected = orderedPids.ToHashSet();

        await using var source = OpenSource(mediaFileAccess, path);
        var length = source.Length;
        var lastWriteTime = File.GetLastWriteTimeUtc(source.SafeFileHandle);
        var layout = TsPacketLayout.Detect(source, token);
        layout.EnsureSupported(standardOnly: true);
        var start = span.StartPosition == 0 ? layout.PacketOffset : span.StartPosition;
        var end = span.EndPosition <= 0 ? length : Math.Min(span.EndPosition, length);
        if (end == length)
            end = TsPacketRecovery.CompleteEnd(source, layout, length);
        if (start < layout.PacketOffset || start >= end)
            throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);

        var range = span with { SourcePath = path, StartPosition = start, EndPosition = end, TrackPids = orderedPids };
        var ac3Hints = alignAudio ? new Dictionary<int, DvbAc3Hints>() : null;
        var tables = new TsProgramTableTracker(new TsCheckResult { FilePath = path, FileSize = length }, seedStreams: false);
        if (start > layout.PacketOffset)
            await tables.LocateAsync(source, layout, start, span.ProgramId, token).ConfigureAwait(false);
        var prepared = BindCurrentProgram();
        source.Position = start;
        for (var position = start; position < end;)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(BufferSize, end - position);
            count -= count % TsPacket.Size;
            if (count == 0)
                throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
            await source.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            for (var offset = 0; offset < count; offset += TsPacket.Size)
            {
                var packet = buffer.AsSpan(offset, TsPacket.Size);
                if (packet[0] != TsPacket.SyncByte && position + offset != start)
                {
                    await TsPacketRecovery.ResumeAsync(source, position + offset, end, token).ConfigureAwait(false);
                    break;
                }
                var pid = ReadPid(packet, position + offset);
                if (tables.IsTablePid(pid))
                {
                    if ((packet[3] & 0xC0) == 0 && tables.Observe(packet))
                    {
                        if (prepared is null)
                            prepared = BindCurrentProgram();
                        else
                            CheckCurrentProgram(prepared, tables, ac3Hints);
                    }
                    continue;
                }

                if (prepared is null)
                {
                    if (selected.Contains(pid))
                        throw ProgramError(TsJoinError.MissingProgramTables, path,
                            "No current PAT/PMT establishes the selected tracks at the cut.");
                    continue;
                }
                // 按各音轨自己的时间窗口选择音频包并确定时间戳，不沿用视频的字节边界。
                if (!prepared.Tracks.TryGetValue(pid, out var track) || alignAudio && track.AudioFormat is not null)
                    continue;

                var info = TsPacketParser.Parse(packet);
                var trustedPayload = info.IsValid && !info.TransportError && info.HasPayload;
                if (trustedPayload && (info.ScramblingControl != 0 || !selected.Contains(pid)))
                    throw ProgramError(TsJoinError.ScrambledOrUnselectedPcr, path,
                        "The selected program contains scrambled payload or an unselected PCR stream.", pid);
                if (track.PesBoundary is { } boundary)
                {
                    if (!boundary.Observe(packet, info, position + offset, out var startsPes))
                        continue;
                    if (startsPes)
                        track.BeginPes();
                }
                if (pid == prepared.Program.PcrPid)
                    prepared.ObserveClockHead(packet, info, track.OutputPid);
                track.ObserveContinuity(info);
                if (!trustedPayload || !info.PayloadStart)
                    continue;

                if (TsSplitPesHeaderReader.NeedsRead(packet))
                {
                    var header = await ReadSplitHeaderAsync(headerReader, source, buffer, position, count, offset,
                        end, token).ConfigureAwait(false);
                    track.ObserveSplitHeader(header);
                }
                else
                {
                    var pes = packet[info.PayloadOffset..];
                    if (TsTimestampFieldCodec.HasValidPesTimestampHeader(pes, out var hasDts))
                        track.ObserveHeader(pes, hasDts);
                }
            }
            position = source.Position;
        }

        if (prepared is null || !prepared.Tracks[span.VideoPid].Timeline.HasPts)
            throw ProgramError(TsJoinError.VideoTimestamps, path, "The selected span has no verifiable program and video timestamps.");
        foreach (var (pid, track) in prepared.Tracks)
        {
            if (alignAudio && track.AudioFormat is not null)
                continue;
            await track.CompletePesBoundaryAsync(source, end, layout, buffer, token).ConfigureAwait(false);
            if (track.HasClockReset)
                throw ProgramError(TsJoinError.TimestampEpoch, path,
                    $"Cannot verify the timestamp epoch after a clock reset on PID 0x{pid:X4}.", pid);
        }
        prepared.CheckSource(source);
        return prepared;

        PreparedSpan? BindCurrentProgram()
        {
            if (!tables.Programs.TryGetValue(span.ProgramId, out var current) || current.StreamDefinitions.Count == 0)
                return null;
            var model = new PreparedSpan(range, length, lastWriteTime, tables.TransportStreamId, current)
            {
                Layout = layout,
                DvbAc3Hints = ac3Hints
            };
            BindTracks(model, first, tables);
            if (ac3Hints is not null)
            {
                foreach (var (pid, track) in model.Tracks)
                {
                    if (track.AudioFormat != TsJoinAudioFormat.Ac3)
                        continue;
                    var definition = current.StreamDefinitions[pid];
                    if (CompareDvbAc3Descriptors(definition, definition, ignoreStreamIdentifier: false, out var hints, out _))
                        ac3Hints.Add(pid, hints);
                }
            }
            if (alignAudio)
            {
                var supported = model.Tracks.Where(pair => pair.Value.AudioFormat is not null).Select(pair => pair.Key).ToHashSet();
                var requested = span.AudioWindowPids ?? model.Tracks.Where(pair => pair.Value.PesBoundary?.IsAudio == true)
                    .Select(pair => pair.Key).ToArray();
                if (supported.Count == 0 || !supported.SetEquals(requested))
                    throw TsJoinFailure.Create(TsJoinError.AudioWindow, path,
                        "The current PMT does not establish a supported format for each selected audio track.", audio: true);
                if (supported.Contains(current.PcrPid))
                    throw TsJoinFailure.Create(TsJoinError.AudioInterleave, path,
                        "The selected audio track also carries the program clock.", current.PcrPid, audio: true);
            }
            return model;
        }
    }

    internal static void BindTracks(PreparedSpan span, PreparedSpan? first, TsProgramTableTracker tables)
    {
        var path = span.Range.SourcePath;
        var program = span.Program;
        var video = span.Range.VideoPid;
        var pids = span.SelectedPids;
        if (!IsProgramPid(program.PmtPid) || !program.StreamDefinitions.TryGetValue(video, out var videoDefinition) ||
            !videoDefinition.IsVideo || pids.Any(pid => !program.StreamDefinitions.ContainsKey(pid) || tables.IsTablePid(pid)))
            throw ProgramError(TsJoinError.TracksOutsideProgram, path, "The selected tracks do not belong to the selected program.");
        if (first is not null && (pids.Count != first.SelectedPids.Count ||
            !program.ProgramDescriptors.AsSpan().SequenceEqual(first.Program.ProgramDescriptors)))
            throw ProgramError(TsJoinError.ProgramLayout, path, "The selected program or track layout differs from the first span.");

        var usedOutputPids = new HashSet<int>();
        for (var slot = 0; slot < pids.Count; slot++)
        {
            var pid = pids[slot];
            var outputPid = first is null ? pid : span.Range.MatchTracksByOrder
                ? ResolveOrderedOutputPid(span, first, slot) : ResolveOutputPid(span, first, pid);
            if (!usedOutputPids.Add(outputPid))
                throw ProgramError(TsJoinError.TrackMapping, path, "The selected tracks do not map one-to-one to the first span.", pid);
            var boundary = CreatePesBoundary(path, pid, program.StreamDefinitions[pid], out var format);
            span.Tracks.Add(pid, new Track(pid, outputPid, boundary, verifyVideoClock: pid == video) { AudioFormat = format });
        }

        var pcrPid = program.PcrPid;
        var outputPcrPid = first?.Program.PcrPid ?? pcrPid;
        if (pcrPid == 0x1FFF && outputPcrPid == 0x1FFF)
            return;
        if (!IsProgramPid(pcrPid) || !IsProgramPid(outputPcrPid) || tables.IsTablePid(pcrPid))
            throw ProgramError(TsJoinError.PcrPid, path, "The selected program has no compatible PCR PID.", pcrPid);
        if (span.Tracks.TryGetValue(pcrPid, out var pcrTrack))
        {
            if (pcrTrack.OutputPid != outputPcrPid)
                throw ProgramError(TsJoinError.PcrTrack, path, "The PCR belongs to a different track than in the first span.", pcrPid);
        }
        else
        {
            if (program.StreamDefinitions.ContainsKey(pcrPid) || !usedOutputPids.Add(outputPcrPid))
                throw ProgramError(TsJoinError.DedicatedPcr, path, "A dedicated PCR PID is required outside the selected tracks.", pcrPid);
            span.Tracks.Add(pcrPid, new Track(pcrPid, outputPcrPid));
        }
    }

    internal static TsJoinAudioFormat? AudioFormat(TsStreamDefinition definition)
    {
        var resolved = TsStreamAnalyzer.ResolveStreamInfo(definition.StreamType, definition.Descriptors);
        // DVB 的 AAC 描述符也可用于 LATM，不能据此推翻 PMT 中明确指定的封装格式。
        var audioType = definition.StreamType == TsStreamTypes.AacLatm ? TsStreamTypes.AacLatm : resolved.StreamType;
        return audioType switch
        {
            TsStreamTypes.Ac3 => TsJoinAudioFormat.Ac3,
            TsStreamTypes.Eac3 or TsStreamTypes.Eac3Atsc or TsStreamTypes.Eac3Secondary => TsJoinAudioFormat.Eac3,
            TsStreamTypes.Mpeg1Audio or TsStreamTypes.Mpeg2Audio => TsJoinAudioFormat.Mp2,
            TsStreamTypes.Aac => TsJoinAudioFormat.Adts,
            TsStreamTypes.AacLatm => TsJoinAudioFormat.Latm,
            _ => null
        };
    }

    private static TsJoinPesBoundary? CreatePesBoundary(string path, int pid, TsStreamDefinition definition, out TsJoinAudioFormat? format)
    {
        format = AudioFormat(definition);
        var resolved = TsStreamAnalyzer.ResolveStreamInfo(definition.StreamType, definition.Descriptors);
        if (TsStreamTypes.IsVideo(resolved.StreamType))
            return null;
        var isAudio = TsStreamTypes.IsAudio(resolved.StreamType, resolved.SupplementaryStreamType);
        // 流类型 0x06 表示 PES 私有数据（如 DVB 字幕、图文电视和 ARIB 字幕），不同于 0x05 的私有分段。
        if (!isAudio && definition.StreamType is not (TsStreamTypes.PrivateData or TsStreamTypes.Metadata or
            TsStreamTypes.Mpeg4Systems or TsStreamTypes.HdmvPgsSubtitle or TsStreamTypes.HdmvTextSubtitle))
            return null;
        var isEnhancedDolby = resolved.StreamType is TsStreamTypes.Eac3 or TsStreamTypes.Eac3Atsc or TsStreamTypes.Eac3Secondary;
        return new TsJoinPesBoundary(path, pid, isAudio, isEnhancedDolby || resolved.StreamType == TsStreamTypes.Ac3,
            isEnhancedDolby);
    }

    private static int ResolveOrderedOutputPid(PreparedSpan span, PreparedSpan first, int slot)
    {
        var pid = span.SelectedPids[slot];
        var outputPid = first.SelectedPids[slot];
        var source = span.OutputDefinition(pid);
        var target = first.OutputDefinition(outputPid);
        if (span.Range.IgnoreTrackLanguage)
            (source, target) = (WithoutLanguage(source), WithoutLanguage(target));
        if (SameDefinition(source, target) || source.StreamType == target.StreamType &&
            (source.IsVideo || TsStreamAnalyzer.IsAudioStream(source) && TsStreamAnalyzer.IsAudioStream(target)) &&
            SameDescriptorsExceptStreamIdentifier(source.Descriptors, target.Descriptors))
            return outputPid;
        if (span.DvbAc3Hints is not null && first.DvbAc3Hints?.ContainsKey(outputPid) == true &&
            CompareDvbAc3Descriptors(source, target, ignoreStreamIdentifier: true, out var inputHints, out var referenceHints) &&
            !inputHints.ConflictsWith(referenceHints))
            return outputPid;
        throw ProgramError(TsJoinError.TrackSlot, span.Range.SourcePath,
            $"Track slot {slot + 1} (PID 0x{pid:X4}) is not compatible with the first span.", pid, slot + 1);
    }

    // 语言改成相同的值，并去掉可有可无的语言描述符，其余内容仍按原规则比较；描述符长度有误时原样返回。
    private static TsStreamDefinition WithoutLanguage(TsStreamDefinition definition)
    {
        var kept = new List<byte>();
        ReadOnlySpan<byte> descriptors = TsTrackLanguageDescriptor.Set(definition.Descriptors, "und");
        while (!descriptors.IsEmpty)
        {
            if (descriptors.Length < 2 || 2 + descriptors[1] > descriptors.Length)
                return definition;
            var length = 2 + descriptors[1];
            if (descriptors[0] != 0x0A)
                kept.AddRange(descriptors[..length]);
            descriptors = descriptors[length..];
        }
        return new TsStreamDefinition
        {
            StreamType = definition.StreamType, Descriptors = kept.ToArray(),
            ResolvedStreamType = definition.ResolvedStreamType, SupplementaryStreamType = definition.SupplementaryStreamType
        };
    }

    private static bool SameDescriptorsExceptStreamIdentifier(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        while (NextDescriptor(ref left, ignoreStreamIdentifier: true, out var leftLength) &&
            NextDescriptor(ref right, ignoreStreamIdentifier: true, out var rightLength))
        {
            if (leftLength != rightLength || !left[..leftLength].SequenceEqual(right[..rightLength]))
                return false;
            if (leftLength == 0)
                return true;
            left = left[leftLength..];
            right = right[rightLength..];
        }
        return false;
    }

    private static bool NextDescriptor(ref ReadOnlySpan<byte> descriptors, bool ignoreStreamIdentifier, out int length)
    {
        while (!descriptors.IsEmpty)
        {
            length = 0;
            if (descriptors.Length < 2)
                return false;
            length = 2 + descriptors[1];
            if (length > descriptors.Length)
                return false;
            // component_tag 只在所属节目内标识组件。只有调用方已明确指定跨源轨道配对时才忽略该字段。
            if (!ignoreStreamIdentifier || descriptors[0] != 0x52 || length != 3)
                return true;
            descriptors = descriptors[length..];
        }
        length = 0;
        return true;
    }

    private static bool CompareDvbAc3Descriptors(TsStreamDefinition leftTrack, TsStreamDefinition rightTrack,
        bool ignoreStreamIdentifier, out DvbAc3Hints leftHints, out DvbAc3Hints rightHints)
    {
        leftHints = rightHints = default;
        if (leftTrack.StreamType != TsStreamTypes.PrivateData || rightTrack.StreamType != TsStreamTypes.PrivateData)
            return false;

        // 只比较已声明为 AC-3 的 DVB 音轨。语言、注册及其它描述符仍须逐字节相同。
        ReadOnlySpan<byte> left = leftTrack.Descriptors, right = rightTrack.Descriptors;
        var registered = false;
        var seenAc3 = false;
        while (NextDescriptor(ref left, ignoreStreamIdentifier, out var leftLength) &&
            NextDescriptor(ref right, ignoreStreamIdentifier, out var rightLength))
        {
            if (leftLength == 0 || rightLength == 0)
                return leftLength == rightLength && registered && seenAc3;
            if (left[0] == 0x6A && right[0] == 0x6A)
            {
                if (seenAc3 || !DvbAc3Hints.TryRead(left[..leftLength], out leftHints) ||
                    !DvbAc3Hints.TryRead(right[..rightLength], out rightHints))
                    return false;
                seenAc3 = true;
            }
            else
            {
                var descriptor = left[..leftLength];
                if (!descriptor.SequenceEqual(right[..rightLength]))
                    return false;
                registered |= descriptor.Length == 6 && descriptor[0] == 0x05 && descriptor[2..].SequenceEqual("AC-3"u8);
            }
            left = left[leftLength..];
            right = right[rightLength..];
        }
        return false;
    }

    internal readonly record struct DvbAc3Hints(byte? ComponentType, byte? BitstreamId)
    {
        public static bool TryRead(ReadOnlySpan<byte> descriptor, out DvbAc3Hints hints)
        {
            hints = default;
            if (descriptor.Length < 3 || (descriptor[2] & 0x3F) != 0)
                return false;
            var hasComponent = (descriptor[2] & 0x80) != 0;
            var hasBitstreamId = (descriptor[2] & 0x40) != 0;
            if (descriptor.Length != 3 + (hasComponent ? 1 : 0) + (hasBitstreamId ? 1 : 0) ||
                hasBitstreamId && descriptor[^1] > 10)
                return false;
            hints = new(hasComponent ? descriptor[3] : null, hasBitstreamId ? descriptor[^1] : null);
            return true;
        }

        public bool Includes(DvbAc3Hints known) => (known.ComponentType is null || ComponentType == known.ComponentType) &&
            (known.BitstreamId is null || BitstreamId == known.BitstreamId);

        public bool ConflictsWith(DvbAc3Hints known) =>
            (ComponentType is not null && known.ComponentType is not null && ComponentType != known.ComponentType) ||
            (BitstreamId is not null && known.BitstreamId is not null && BitstreamId != known.BitstreamId);
    }

    private static void CheckDvbAc3Slots(IReadOnlyList<PreparedSpan> spans)
    {
        var knownByOutputPid = new Dictionary<int, DvbAc3Hints>();
        foreach (var span in spans)
        {
            if (span.DvbAc3Hints is not { Count: > 0 } hintsByPid)
                continue;
            for (var slot = 0; slot < span.SelectedPids.Count; slot++)
            {
                var pid = span.SelectedPids[slot];
                if (!hintsByPid.TryGetValue(pid, out var hints))
                    continue;
                var outputPid = span.Tracks[pid].OutputPid;
                var known = knownByOutputPid.GetValueOrDefault(outputPid);
                if (hints.ConflictsWith(known))
                    throw ProgramError(TsJoinError.TrackSlot, span.Range.SourcePath,
                        $"The verified DVB AC-3 descriptions differ in track slot {slot + 1}.", pid, slot + 1);
                knownByOutputPid[outputPid] = new(known.ComponentType ?? hints.ComponentType, known.BitstreamId ?? hints.BitstreamId);
            }
        }
    }

    private static int ResolveOutputPid(PreparedSpan span, PreparedSpan first, int pid)
    {
        var definition = span.Program.StreamDefinitions[pid];
        var outputVideo = first.Range.VideoPid;
        var candidates = first.SelectedPids.Where(outputPid => (pid == span.Range.VideoPid) == (outputPid == outputVideo) &&
            SameDefinition(definition, first.Program.StreamDefinitions[outputPid])).ToArray();
        // 同一源中重复选取同一轨道时，PID 本身可作为身份；跨源不能靠相同 PID 或轨道顺序猜测。
        if (candidates.Contains(pid) && span.Range.ProgramId == first.Range.ProgramId &&
            string.Equals(span.Range.SourcePath, first.Range.SourcePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return pid;
        return candidates.Length == 1 ? candidates[0] :
            throw ProgramError(TsJoinError.TrackNotUnique, span.Range.SourcePath,
                $"Track PID 0x{pid:X4} has no unique match in the first span.", pid);
    }

    internal static void CheckCurrentProgram(PreparedSpan span, TsProgramTableTracker tables,
        Dictionary<int, DvbAc3Hints>? observedAc3 = null, bool replay = false)
    {
        var initial = span.Program;
        if (tables.TransportStreamId != span.TransportStreamId ||
            !tables.Programs.TryGetValue(initial.ProgramNumber, out var current) ||
            current.PcrPid != initial.PcrPid ||
            !current.ProgramDescriptors.AsSpan().SequenceEqual(initial.ProgramDescriptors) ||
            span.Tracks.Keys.Any(tables.IsTablePid) ||
            span.SelectedPids.Any(pid => !current.StreamDefinitions.TryGetValue(pid, out var definition) || !CompatibleTrack(pid, definition)) ||
            (!span.SelectedPids.Contains(initial.PcrPid) && current.StreamDefinitions.ContainsKey(initial.PcrPid)))
            throw ProgramError(TsJoinError.ProgramChanged, span.Range.SourcePath, "The selected program changes within the span.");

        bool CompatibleTrack(int pid, TsStreamDefinition definition)
        {
            var original = initial.StreamDefinitions[pid];
            if (observedAc3 is null || span.DvbAc3Hints?.TryGetValue(pid, out var verified) != true ||
                !CompareDvbAc3Descriptors(original, definition, ignoreStreamIdentifier: false, out _, out var hints))
                return SameDefinition(original, definition);
            // 预检记录实际出现过的字段值。写出时从当前生效的节目表重新检查，扩大读取范围后也不能引入未经预检的新值。
            if (!hints.Includes(observedAc3.GetValueOrDefault(pid)) || replay && !verified.Includes(hints))
                return false;
            observedAc3[pid] = hints;
            return true;
        }
    }

    private static bool SameDefinition(TsStreamDefinition left, TsStreamDefinition right) =>
        left.StreamType == right.StreamType && left.Descriptors.AsSpan().SequenceEqual(right.Descriptors);

    private static bool IsProgramPid(int pid) => pid is >= 0x10 and < 0x1FFF;

    private static InvalidDataException ProgramError(TsJoinError code, string path, string message,
        int? pid = null, int? trackNumber = null) =>
        TsJoinFailure.Create(code, path, $"{message} ({path})", pid, trackNumber);

    private static bool IsLargeClockReset(long previousRaw, long currentRaw)
    {
        if (previousRaw == long.MinValue)
            return false;
        var delta = TsTimestampFieldCodec.UnwrapTimestamp(currentRaw, previousRaw, 0) - previousRaw;
        // 允许正常的 33 位回绕和 B 帧重排。若原始时间戳变小，且展开后前进或后退超过 10 秒，则视为时钟重置。
        return delta < -LargeClockReset90k || (currentRaw < previousRaw && delta > LargeClockReset90k);
    }

    internal static FileStream OpenSource(IMediaFileAccess access, string path)
    {
        access.DemandReadable(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    internal static int ReadPid(ReadOnlySpan<byte> packet, long position)
    {
        if (packet[0] != TsPacket.SyncByte)
            throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged, position);
        return ((packet[1] & 0x1F) << 8) | packet[2];
    }

    internal static void SetPid(Span<byte> packet, int pid)
    {
        packet[1] = (byte)((packet[1] & 0xE0) | (pid >> 8));
        packet[2] = (byte)pid;
    }

    internal static async ValueTask<TsSplitPesHeader> ReadSplitHeaderAsync(TsSplitPesHeaderReader reader,
        Stream source, byte[] buffer, long chunkStart, int count, int offset, long end, CancellationToken token)
    {
        try
        {
            return await reader.ReadAsync(source, buffer, chunkStart, count, offset, end, token).ConfigureAwait(false);
        }
        catch (TsClipMergeException error) when (error.Code == TsClipMergeErrorCode.InvalidRange)
        {
            // 被切点、丢包或 TEI 截断的 PES 头不能只改写一部分。原传输包仍保留。
            return default;
        }
    }

    internal sealed class PreparedSpan(TsJoinSpan range, long length, DateTime lastWriteTime, int transportStreamId,
        TsCheckProgramSummary program)
    {
        private long previousPcr = long.MinValue;

        public TsJoinSpan Range { get; } = range;
        public TsStreamDefinition OutputDefinition(int pid) =>
            pid == Range.VideoPid && Range.EncodedVideo is { } encoded ? encoded :
                Range.EncodedAudio?.GetValueOrDefault(pid) ?? Program.StreamDefinitions[pid];
        public TsPacketLayout Layout { get; init; }
        public IReadOnlyList<int> SelectedPids => Range.TrackPids;
        public int TransportStreamId { get; } = transportStreamId;
        public TsCheckProgramSummary Program { get; } = program;
        public IReadOnlyDictionary<int, DvbAc3Hints>? DvbAc3Hints { get; init; }
        public Dictionary<int, Track> Tracks { get; } = [];
        public byte[]? FirstClockPacket { get; private set; }
        public byte[]? FirstClockEvent { get; private set; }
        public bool HasVerifiedPcr { get; private set; }

        public void CheckSource(FileStream source)
        {
            // 正在录制的文件会在末尾继续追加；文件变短，或长度不变却被改写，才说明来源被改动。
            var current = source.Length;
            if (current < length || current == length && File.GetLastWriteTimeUtc(source.SafeFileHandle) != lastWriteTime)
                throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);
        }

        public void ObserveClockHead(ReadOnlySpan<byte> packet, TsPacketInfo info, int outputPid)
        {
            var hasPcr = TsJoinPcrSeam.TryRead(packet, info, out var sample);
            if (hasPcr)
            {
                var pcr = sample / 300;
                if (IsLargeClockReset(previousPcr, pcr))
                    throw ProgramError(TsJoinError.PcrEpoch, Range.SourcePath,
                        $"Cannot verify the PCR epoch after a clock reset on PID 0x{info.Pid:X4}.", info.Pid);
                previousPcr = pcr;
                HasVerifiedPcr = true;
            }
            var clockEvent = hasPcr || info.IsValid && !info.TransportError && info.Discontinuity;
            if (FirstClockPacket is not null && (!clockEvent || FirstClockEvent is not null))
                return;
            var copy = packet.ToArray();
            SetPid(copy, outputPid);
            FirstClockPacket ??= copy;
            if (clockEvent)
                FirstClockEvent = copy;
        }
    }

    internal sealed class Track
    {
        private readonly bool verifyVideoClock;
        private readonly bool verifyClockEpoch;
        private TsClipMergeTimeline timelineBeforePes;
        private int firstPayloadCounterBeforePes;
        private bool clockResetBeforePes;

        public Track(int pid, int outputPid, TsJoinPesBoundary? pesBoundary = null, bool verifyVideoClock = false)
        {
            OutputPid = outputPid;
            PesBoundary = pesBoundary;
            this.verifyVideoClock = verifyVideoClock;
            verifyClockEpoch = verifyVideoClock || pesBoundary?.ChecksDolbyFrames == true;
            Timeline.Reset(pid);
        }

        public int OutputPid { get; }
        public TsJoinAudioFormat? AudioFormat { get; init; }
        public TsJoinPesBoundary? PesBoundary { get; }
        public TsClipMergeTimeline Timeline;
        public bool HasClockReset { get; private set; }
        public int FirstAdaptationCounter { get; private set; } = -1;
        public int FirstPayloadCounter { get; private set; } = -1;

        public void ObserveContinuity(TsPacketInfo info)
        {
            if (!info.IsValid || info.TransportError)
                return;
            if (info.HasPayload)
            {
                if (FirstPayloadCounter < 0)
                    FirstPayloadCounter = info.ContinuityCounter;
            }
            else if (FirstAdaptationCounter < 0)
                FirstAdaptationCounter = info.ContinuityCounter;
        }

        public void BeginPes()
        {
            timelineBeforePes = Timeline;
            firstPayloadCounterBeforePes = FirstPayloadCounter;
            clockResetBeforePes = HasClockReset;
        }

        public async ValueTask CompletePesBoundaryAsync(Stream source, long end, TsPacketLayout layout, byte[] buffer,
            CancellationToken token)
        {
            if (PesBoundary is not { } boundary)
                return;
            if (await boundary.CompleteAsync(source, end, layout, buffer, token).ConfigureAwait(false))
            {
                Timeline = timelineBeforePes;
                FirstPayloadCounter = firstPayloadCounterBeforePes;
                HasClockReset = clockResetBeforePes;
            }
            if (await boundary.VerifyDolbyEdgesAsync(source, end, layout, token).ConfigureAwait(false) is { } audioEnd)
                Timeline.IncludeAudioFrameEnd(audioEnd);
        }

        public void ObserveSplitHeader(TsSplitPesHeader header)
        {
            if (!header.HasValidTimestampFields)
                return;
            Span<byte> data = stackalloc byte[19];
            header.CopyTo(data);
            ObserveHeader(data[..header.Length], hasDts: header.Length == 19);
        }

        public void ObserveHeader(ReadOnlySpan<byte> pes, bool hasDts, bool includeImplicitDts = false)
        {
            includeImplicitDts |= verifyVideoClock;
            if (verifyClockEpoch && !HasClockReset)
            {
                var pts = TsTimestampFieldCodec.ReadPesTimestamp(pes.Slice(9, 5));
                var dts = hasDts ? TsTimestampFieldCodec.ReadPesTimestamp(pes.Slice(14, 5)) : pts;
                HasClockReset = IsLargeClockReset(Timeline.LastRawPts, pts) ||
                    (hasDts || includeImplicitDts) && IsLargeClockReset(Timeline.LastRawDts, dts);
            }
            Timeline.ObserveHeader(Timeline.Pid, pes, includeImplicitDts);
        }
    }
}
