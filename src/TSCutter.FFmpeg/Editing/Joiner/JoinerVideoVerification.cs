using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using static TSCutter.FFmpeg.Editing.Joiner.JoinerExportFailure;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal sealed record JoinerVideoSlice(int SpanIndex, TsJoinSpan Span, long StartPosition, long EndPosition,
    long StartPts90k, long EndPts90k, long ReferenceStartPosition, long ReferenceEndPosition, IReadOnlyList<long> ExpectedPts90k,
    bool VerifyEntry = false);

internal sealed record JoinerVideoGroup(AVCodecID Codec, IReadOnlyList<JoinerVideoSlice> Slices);

/// <summary>对每个接缝窗口，连续解码预检时写出的 TS 视频包，逐帧与单独解码的原片画面比较。</summary>
internal sealed class JoinerVideoVerification
{
    internal const int MaxComparisonBytes = 128 * 1024 * 1024;
    internal const int MaxRetainedFrames = 512;
    private const int MaxReferenceFrames = 1024;
    private const int MaxGroupReferenceFrames = 4096;
    private const int MaxPesPackets = 4096;
    private const int ReadBlockBytes = TsPacket.Size * 348;
    private const long MaxFramePixels = 8192L * 4320;
    private const long TimestampMask = (1L << 33) - 1;

    private readonly int outputProgramId;
    private readonly int outputVideoPid;
    private readonly List<CaptureGroup> captures = [];
    private readonly Dictionary<int, List<CaptureSlice>> bySpan = [];

    public JoinerVideoVerification(IReadOnlyList<JoinerVideoGroup> groups, int outputProgramId, int outputVideoPid)
    {
        this.outputProgramId = outputProgramId;
        this.outputVideoPid = outputVideoPid;
        long totalBytes = 0;
        var totalFrames = 0;
        foreach (var group in groups)
        {
            var capture = new CaptureGroup(group.Codec);
            if (group.Slices.Count == 0 || group.Codec == AVCodecID.AV_CODEC_ID_NONE)
                throw Unavailable(null, "The comparison group has no video slices or identified codec.");
            foreach (var slice in group.Slices)
            {
                ValidateSlice(slice);
                if (capture.Slices.Count > 0)
                {
                    var previous = capture.Slices[^1].Slice;
                    if (slice.SpanIndex != previous.SpanIndex + 1 || slice.StartPosition != slice.Span.StartPosition ||
                        previous.Span.EndPosition > 0 && previous.EndPosition != previous.Span.EndPosition)
                        throw Unavailable(slice.Span.SourcePath, "The video comparison does not cover a continuous output window.");
                }
                var bytes = slice.ReferenceEndPosition - slice.ReferenceStartPosition;
                if (bytes > MaxComparisonBytes - totalBytes || slice.ExpectedPts90k.Count > MaxRetainedFrames - totalFrames)
                    throw Unavailable(slice.Span.SourcePath, "The video comparison exceeds its byte or frame budget.");
                totalBytes += bytes;
                totalFrames += slice.ExpectedPts90k.Count;
                capture.ByteLimit += (int)(slice.EndPosition - slice.StartPosition);
                capture.FrameCount += slice.ExpectedPts90k.Count;
                var captured = new CaptureSlice(slice, capture, capture.Slices.Count);
                capture.Slices.Add(captured);
                if (!bySpan.TryGetValue(slice.SpanIndex, out var slices))
                    bySpan.Add(slice.SpanIndex, slices = []);
                slices.Add(captured);
            }
            captures.Add(capture);
        }
    }

    private static void ValidateSlice(JoinerVideoSlice slice)
    {
        var duration = (Int128)slice.EndPts90k - slice.StartPts90k;
        // 记录的是传输包在源文件中的起始位置；首包之前可能有非 TS 数据。
        var layout = TsPacketLayout.FromPacketOffset(TsPacket.Size, slice.ReferenceStartPosition);
        if (slice.SpanIndex < 0 || slice.Span.ProgramId is < 1 or > 0xffff || slice.Span.VideoPid is < 0x20 or > 0x1ffe ||
            slice.ReferenceStartPosition < 0 || slice.StartPosition < slice.Span.StartPosition ||
            slice.StartPosition >= slice.EndPosition || slice.EndPosition > slice.ReferenceEndPosition ||
            slice.Span.EndPosition > 0 && slice.EndPosition > slice.Span.EndPosition ||
            !layout.IsAligned(slice.StartPosition) || !layout.IsAligned(slice.EndPosition) || !layout.IsAligned(slice.ReferenceEndPosition) ||
            duration <= 0 || duration >= 1L << 32 || slice.StartPts90k == FF.AV_NOPTS_VALUE ||
            slice.ExpectedPts90k.Count is 0 or > MaxRetainedFrames || slice.ExpectedPts90k[0] != slice.StartPts90k)
            throw Unavailable(slice.Span.SourcePath, "The video comparison window has no reliable packet or presentation boundaries.");

        var previous = FF.AV_NOPTS_VALUE;
        foreach (var pts in slice.ExpectedPts90k)
        {
            if (pts <= previous || pts >= slice.EndPts90k)
                throw Unavailable(slice.Span.SourcePath, "The expected video presentation timestamps are not strictly ordered in the slice.");
            previous = pts;
        }
    }

    public PacketReplay RecordPackets() => new(captures.SelectMany(group => group.Slices).Select(capture =>
    {
        var slice = capture.Slice;
        return new PacketWindow(slice.SpanIndex, slice.Span.SourcePath, slice.Span.VideoPid, slice.StartPosition, slice.EndPosition);
    }), outputVideoPid);

    // 预检写包时同步调用此回调，所有包写完后才能开始验证。
    public void ObserveVideoPacket(int spanIndex, long sourcePosition, long correction90k, ReadOnlySpan<byte> packet)
    {
        if (!bySpan.TryGetValue(spanIndex, out var slices))
            return;
        foreach (var capture in slices)
        {
            var slice = capture.Slice;
            if (sourcePosition < slice.StartPosition || sourcePosition >= slice.EndPosition)
                continue;

            var path = slice.Span.SourcePath;
            var group = capture.Group;
            var info = TsPacketParser.Parse(packet);
            if (!capture.Layout.IsAligned(sourcePosition) || sourcePosition <= capture.LastPosition)
                throw Mismatch(path, "The rewritten video packets do not follow their planned physical order.");
            if (info.Pid != outputVideoPid)
                throw Mismatch(path, "The rewritten video packet does not use the selected output PID.");
            if (capture.LastPosition < 0)
            {
                if (sourcePosition != slice.StartPosition || !IsPesStart(info, outputVideoPid) ||
                    capture.Index != group.ActiveSlice + 1)
                    throw Mismatch(path, "The first rewritten video packet is not the planned PES start.");
                group.ActiveSlice = capture.Index;
                capture.Correction90k = correction90k;
                capture.PacketOffset = (int)group.Packets.Length;
            }
            if (capture.Index != group.ActiveSlice || capture.Correction90k != correction90k)
                throw Mismatch(path, "The output slice is out of order or its clock correction changes within the slice.");

            if (group.Continuity.Observe(packet, info, path, sourcePosition))
                capture.Evidence.Observe(packet[info.PayloadOffset..], info.PayloadStart, sourcePosition);
            capture.LastPosition = sourcePosition;
            AppendPacket(group.Packets, packet, group.ByteLimit, path);
        }
    }

    public Task<IReadOnlyList<string>> VerifyAsync(TsPreparedJoin prepared, CancellationToken token,
        IProgress<JoinerInspectionProgress>? progress = null) => Task.Run<IReadOnlyList<string>>(() =>
    {
        // 进度按原片和拼接结果的画面数分别累计；需要独立起播验证的后续片段再计一次，不计解码器预热帧。
        var total = captures.Sum(group => 2 * group.FrameCount + group.Slices
            .Where(slice => slice.Index > 0 && slice.Slice.VerifyEntry).Sum(slice => slice.Slice.ExpectedPts90k.Count));
        var completed = 0;
        var lastReport = Environment.TickCount64;
        progress?.Report(new(JoinerInspectionStage.VerifyingVideo, 0));
        void PictureChecked()
        {
            completed++;
            var now = Environment.TickCount64;
            if (completed < total && now - lastReport >= 80)
            {
                progress?.Report(new(JoinerInspectionStage.VerifyingVideo, 100.0 * completed / total));
                lastReport = now;
            }
        }

        var identities = new string[captures.Count];
        var outputTables = prepared.CreateProbeTables(0);
        for (var i = 0; i < captures.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var group = captures[i];
            var path = group.Slices[0].Slice.Span.SourcePath;
            try
            {
                identities[i] = VerifyGroup(group, prepared, outputTables, Codec.FindDecoderById(group.Codec), token, PictureChecked);
            }
            catch (Exception error) when (error is DecoderUnavailableException or DllNotFoundException or
                EntryPointNotFoundException or BadImageFormatException)
            {
                token.ThrowIfCancellationRequested();
                throw Unavailable(path, $"No usable {CodecNames.Get(group.Codec)} decoder is available.", error);
            }
        }
        return identities;
    }, token);

    private string VerifyGroup(CaptureGroup group, TsPreparedJoin prepared, byte[] outputTables, Codec codec,
        CancellationToken token, Action pictureChecked)
    {
        var path = group.Slices[0].Slice.Span.SourcePath;
        var candidate = group.Packets;
        if (group.ActiveSlice != group.Slices.Count - 1)
            throw Mismatch(path, "The rewritten output did not contain every planned video slice.");
        // 预检写包结束后才能确定输出节目表。将节目表补到回调收集的视频包之前，供连续解码。
        PrependTables(candidate, outputTables);

        using var identity = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var pixels = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        identity.AppendData("TSCutter video comparison 1"u8);
        AppendNumber(identity, (int)group.Codec);
        AppendNumber(identity, group.Slices.Count);
        var expected = new List<(long Pts, byte[] Signature)>(group.FrameCount);
        var referenceFrames = 0;
        foreach (var capture in group.Slices)
        {
            token.ThrowIfCancellationRequested();
            var slice = capture.Slice;
            var sourcePath = slice.Span.SourcePath;
            var sourceTables = prepared.CreateProbeTables(slice.SpanIndex + 1);
            using var reference = ReadReference(capture, sourceTables, token);
            AppendReferenceIdentity(identity, capture, reference, token);
            var referenceIndex = 0;
            var duration = slice.EndPts90k - slice.StartPts90k;
            Decode(reference, slice.Span.ProgramId, slice.Span.VideoPid, sourcePath, group.Codec, codec, MaxReferenceFrames, token, frame =>
            {
                if (++referenceFrames > MaxGroupReferenceFrames)
                    throw Unavailable(sourcePath, "The reference pictures exceed the group decode budget.");
                // 从窗口起点读取时，解复用器对 PTS 回绕次数的判断可能不同。按 33 位时间戳求差，再还原到源时间轴。
                var relative = (ReadFramePts(frame, sourcePath) - (slice.StartPts90k & TimestampMask)) & TimestampMask;
                if (relative >= duration)
                    return;
                if (referenceIndex >= slice.ExpectedPts90k.Count ||
                    slice.StartPts90k + relative != slice.ExpectedPts90k[referenceIndex])
                    throw Mismatch(sourcePath, $"Original reference picture {referenceIndex + 1} has an unexpected presentation timestamp.");
                var corrected = CorrectTimestamp(slice.ExpectedPts90k[referenceIndex++], capture.Correction90k);
                var signature = SignFrame(frame, pixels, sourcePath, group.Codec, token);
                expected.Add((corrected, signature));
                AppendNumber(identity, corrected);
                identity.AppendData(signature);
                pictureChecked();
            });
            if (referenceIndex != slice.ExpectedPts90k.Count)
                throw Mismatch(sourcePath, $"The original reference returned {referenceIndex} of {slice.ExpectedPts90k.Count} expected pictures.");

            // 连续解码只在窗口起点重置解码器。后续需独立起播的片段还要单独解码，确认不依赖上一段的参考帧。
            if (capture.Index > 0 && slice.VerifyEntry)
            {
                var start = outputTables.Length + capture.PacketOffset;
                var end = capture.Index + 1 < group.Slices.Count ? outputTables.Length + group.Slices[capture.Index + 1].PacketOffset
                    : (int)candidate.Length;
                using var isolated = new MemoryStream(outputTables.Length + end - start);
                isolated.Write(outputTables);
                isolated.Write(candidate.GetBuffer(), start, end - start);
                var index = expected.Count - referenceIndex;
                Decode(isolated, outputProgramId, outputVideoPid, sourcePath, group.Codec, codec, referenceIndex, token, frame =>
                {
                    var original = expected[index++];
                    if (ReadFramePts(frame, sourcePath) != original.Pts ||
                        !SignFrame(frame, pixels, sourcePath, group.Codec, token).AsSpan().SequenceEqual(original.Signature))
                        throw Mismatch(sourcePath, "An independently decoded picture differs from the original picture or timestamp.");
                    pictureChecked();
                });
                if (index != expected.Count)
                    throw Mismatch(sourcePath, "Independent decoding did not return all retained pictures.");
            }
        }

        var candidateIndex = 0;
        long lastRawPts = long.MinValue, wrapOffset = 0, previousPts = long.MinValue;
        Decode(candidate, outputProgramId, outputVideoPid, path, group.Codec, codec, MaxRetainedFrames + 1, token, frame =>
        {
            if (candidateIndex >= expected.Count)
                throw Mismatch(path, "The rewritten video returned an extra picture.");
            var frameExpected = expected[candidateIndex++];
            var pts = ReadFramePts(frame, path);
            if (pts != frameExpected.Pts)
                throw Mismatch(path, $"Rewritten picture {candidateIndex} has a different presentation timestamp.");
            var presentation = TsTimestampFieldCodec.UnwrapTimestamp(pts, ref lastRawPts, ref wrapOffset);
            if (presentation <= previousPts)
                throw Mismatch(path, $"Rewritten picture {candidateIndex} does not advance the presentation clock.");
            previousPts = presentation;
            if (!SignFrame(frame, pixels, path, group.Codec, token).AsSpan().SequenceEqual(frameExpected.Signature))
                throw Mismatch(path, $"Rewritten picture {candidateIndex} differs from the original decoded picture.");
            pictureChecked();
        });
        if (candidateIndex != expected.Count)
            throw Mismatch(path, $"The rewritten video returned {candidateIndex} of {expected.Count} expected pictures.");
        AppendTransportIdentity(identity, candidate, token);
        return Convert.ToHexString(identity.GetHashAndReset());
    }

    private static MemoryStream ReadReference(CaptureSlice capture, byte[] programTables, CancellationToken token)
    {
        var slice = capture.Slice;
        var span = slice.Span;
        var path = span.SourcePath;
        var byteLimit = (int)(slice.ReferenceEndPosition - slice.ReferenceStartPosition) + programTables.Length;
        var transport = new MemoryStream();
        var block = ArrayPool<byte>.Shared.Rent(ReadBlockBytes);
        try
        {
            // 自行分块读取，避免 FileStream 的内部缓冲区预读参考窗口之外的数据。
            using var source = MediaFileUtil.OpenRead(path, bufferSize: 1, options: FileOptions.SequentialScan);
            if (source.Length < slice.ReferenceEndPosition)
                throw new EndOfStreamException();
            var layout = TsPacketLayout.Detect(source, token);
            layout.EnsureSupported(standardOnly: true);
            var sourceEnd = layout.AlignPosition(source.Length);
            if (!layout.IsAligned(slice.ReferenceStartPosition) || !layout.IsAligned(slice.ReferenceEndPosition))
                throw Mismatch(path, "The reference window does not match the source packet layout.");
            if (capture.Index < capture.Group.Slices.Count - 1 && span.EndPosition <= 0 && slice.EndPosition != sourceEnd)
                throw Mismatch(path, "A comparison slice does not reach its open-ended span's last packet.");

            TsProgramTableTracker? expectedTables = null;
            TsProgramTableTracker? referenceTables = null;
            if (slice.ReferenceStartPosition < span.StartPosition || span.EndPosition > 0 && slice.ReferenceEndPosition > span.EndPosition)
            {
                // 预检只确认了保留区间内的节目归属。参考窗口超出该区间时，须另行核对原片中生效的节目表。
                expectedTables = new(new TsCheckResult { FilePath = path, FileSize = programTables.Length }, seedStreams: false);
                for (var offset = 0; offset < programTables.Length; offset += TsPacket.Size)
                    expectedTables.Observe(programTables.AsSpan(offset, TsPacket.Size));
                referenceTables = new(new TsCheckResult { FilePath = path, FileSize = source.Length }, seedStreams: false);
                if (!referenceTables.LocateAsync(source, layout, slice.ReferenceStartPosition, span.ProgramId, token).AsTask().GetAwaiter().GetResult())
                    throw Unavailable(path, "No active program tables can be established before the reference video anchor.");
                CheckReferenceProgram(referenceTables, expectedTables, span);
            }

            transport.Write(programTables);
            source.Position = slice.ReferenceStartPosition;
            var evidence = new PesEvidence(path);
            var continuity = new PacketContinuity();
            for (var position = slice.ReferenceStartPosition; position < slice.ReferenceEndPosition;)
            {
                token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(ReadBlockBytes, slice.ReferenceEndPosition - position);
                source.ReadExactly(block.AsSpan(0, count));
                for (var offset = 0; offset < count; offset += layout.PacketSize)
                {
                    var packet = layout.GetPacketBody(block.AsSpan(0, count), offset);
                    var packetPosition = position + offset;
                    if (packet[0] != TsPacket.SyncByte)
                        throw Mismatch(path, $"Missing original TS synchronization at byte {packetPosition}.");
                    var info = TsPacketParser.Parse(packet);
                    if ((packetPosition == slice.ReferenceStartPosition || packetPosition == slice.StartPosition ||
                        packetPosition == slice.EndPosition) && !IsPesStart(info, span.VideoPid))
                        throw Mismatch(path, $"The reference video boundary at byte {packetPosition} is not a PES start.");
                    if (referenceTables?.IsTablePid(info.Pid) == true && info.IsValid && info.ScramblingControl == 0 &&
                        referenceTables.Observe(packet))
                        CheckReferenceProgram(referenceTables, expectedTables!, span);
                    if (info.Pid != span.VideoPid)
                        continue;
                    if (continuity.Observe(packet, info, path, packetPosition))
                        evidence.Observe(packet[info.PayloadOffset..], info.PayloadStart, packetPosition);
                    AppendPacket(transport, packet, byteLimit, path);
                }
                position += count;
            }
            token.ThrowIfCancellationRequested();
            if (slice.ReferenceEndPosition < sourceEnd)
            {
                var packet = block.AsSpan(0, layout.PacketSize);
                source.ReadExactly(packet);
                if (!IsPesStart(TsPacketParser.Parse(layout.GetPacketBody(packet)), span.VideoPid))
                    throw Mismatch(path, $"The reference video end at byte {slice.ReferenceEndPosition} cuts through a PES.");
            }
            ComparePes(capture, evidence.Finish());
            return transport;
        }
        catch (EndOfStreamException error)
        {
            transport.Dispose();
            token.ThrowIfCancellationRequested();
            throw Mismatch(path, "The original video reference is truncated.", error);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            transport.Dispose();
            token.ThrowIfCancellationRequested();
            throw Unavailable(path, "The original video reference could not be read.", error);
        }
        catch
        {
            transport.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(block);
        }
    }

    private static void CheckReferenceProgram(TsProgramTableTracker reference, TsProgramTableTracker expected, TsJoinSpan span)
    {
        if (reference.TransportStreamId != expected.TransportStreamId ||
            !expected.Programs.TryGetValue(span.ProgramId, out var selected) ||
            !reference.Programs.TryGetValue(span.ProgramId, out var active) || active.PmtPid != selected.PmtPid ||
            active.PcrPid != selected.PcrPid || !active.ProgramDescriptors.AsSpan().SequenceEqual(selected.ProgramDescriptors) ||
            !selected.StreamDefinitions.TryGetValue(span.VideoPid, out var selectedVideo) ||
            !active.StreamDefinitions.TryGetValue(span.VideoPid, out var activeVideo) ||
            activeVideo.StreamType != selectedVideo.StreamType || !activeVideo.Descriptors.AsSpan().SequenceEqual(selectedVideo.Descriptors))
            throw Unavailable(span.SourcePath, "The reference video window is not in the same active program as the retained video.");
    }

    private static bool IsPesStart(TsPacketInfo info, int pid) => info.IsValid && info.Pid == pid &&
        !info.TransportError && info.ScramblingControl == 0 && info.HasPayload && info.PayloadStart;

    private static void ComparePes(CaptureSlice capture, IReadOnlyList<Pes> original)
    {
        var slice = capture.Slice;
        var rewritten = capture.Evidence.Finish();
        var index = 0;
        foreach (var pes in original)
        {
            if (pes.Position < slice.StartPosition || pes.Position >= slice.EndPosition)
                continue;
            if (index >= rewritten.Count || rewritten[index++] != (pes with
                {
                    Pts = CorrectTimestamp(pes.Pts, capture.Correction90k),
                    Dts = CorrectTimestamp(pes.Dts, capture.Correction90k)
                }))
                throw Mismatch(slice.Span.SourcePath, $"The rewritten PES at byte {pes.Position} has different timing or is incomplete.");
        }
        if (index == 0 || index != rewritten.Count)
            throw Mismatch(slice.Span.SourcePath, "The rewritten video slice does not contain the planned original PES packets.");
    }

    private static unsafe void Decode(MemoryStream transport, int programId, int pid, string path, AVCodecID codecId, Codec codec,
        int limit, CancellationToken token, Action<Frame> takeFrame)
    {
        token.ThrowIfCancellationRequested();
        transport.Position = 0;
        try
        {
            using var input = TransportStreamInput.Open(transport, token);
            AVFormatContext* format = input;
            format->flags &= ~ffmpeg.AVFMT_FLAG_DISCARD_CORRUPT;
            using var packet = new Packet();
            var result = input.ReadPacket(packet);
            if (result == FF.AVERROR_EOF)
                throw Mismatch(path, "The bounded transport cannot be demuxed into video packets.");
            FFmpegException.Check(result);

            // PAT/PMT 足以声明流；不借助 find_stream_info 打开另一个临时解码器。
            var index = packet.StreamIndex;
            if (index < 0 || index >= format->nb_streams)
                throw Mismatch(path, "The video stream was not found in the comparison transport.");
            var stream = new MediaStream(format->streams[index]);
            if (stream.Id != pid || !ProgramContainsStream(format, programId, index) ||
                stream.Codecpar is not { CodecType: AVMediaType.AVMEDIA_TYPE_VIDEO } parameters || parameters.CodecId != codecId ||
                stream.TimeBase.num != 1 || stream.TimeBase.den != 90000)
                throw Unavailable(path, "The program tables do not identify the selected video stream, codec and 90 kHz clock.");

            using var decoder = new CodecContext(codec);
            decoder.FillParameters(parameters);
            decoder.PacketTimeBase = stream.TimeBase;
            // 原片与拼接结果都用单线程解码，避免并行解码的时序差异干扰逐帧比较。
            decoder.ThreadCount = 1;
            AVCodecContext* context = decoder;
            context->max_pixels = MaxFramePixels;
            context->apply_cropping = 0; // 对比时按实际可见范围裁剪，不让自动对齐改变该范围。
            try { decoder.Open(); }
            catch (FFmpegException error)
            {
                token.ThrowIfCancellationRequested();
                throw Unavailable(path, "The video decoder could not be opened.", error);
            }

            using var frame = new Frame();
            var frames = 0;
            var packets = 0;
            var cavs = codecId == AVCodecID.AV_CODEC_ID_CAVS ? new CavsTiming(path) : null;
            do
            {
                token.ThrowIfCancellationRequested();
                if (++packets > MaxPesPackets)
                    throw Unavailable(path, "The demuxed video packet count exceeds the comparison budget.");
                if (packet.StreamIndex != index || (packet.Flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0)
                    throw Mismatch(path, "The comparison transport contains a corrupt or unexpected video packet.");
                cavs?.Observe(transport, packet);
                Receive(decoder.DecodePacket(packet, frame, preserveRemainingOutput: true));
                packet.Unref();
                result = input.ReadPacket(packet);
            } while (result >= 0);
            token.ThrowIfCancellationRequested();
            if (result != FF.AVERROR_EOF)
                FFmpegException.Check(result);
            Receive(decoder.DecodePacket(null, frame, preserveRemainingOutput: true), draining: true);
            if (cavs is not null && packets != frames)
                throw Mismatch(path, "The CAVS decoder did not return one picture per access unit.");
            return;

            void Receive(CodecContext.DecodedFrames output, bool draining = false)
            {
                foreach (var decoded in output)
                {
                    token.ThrowIfCancellationRequested();
                    if (++frames > limit)
                        throw Unavailable(path, "The decoded picture count exceeds the comparison budget.");
                    cavs?.CheckPicture(decoded, draining);
                    takeFrame(decoded);
                }
            }
        }
        catch (FFmpegException error)
        {
            token.ThrowIfCancellationRequested();
            throw Mismatch(path, "FFmpeg could not demux or decode the bounded video transport.", error);
        }
    }

    // 在文件末尾排空 FFmpeg 内置的 CAVS 解码器时，最后一两帧可能沿用旧包的位置，PTS 也只比前一帧大 1。
    // 只有确认存在画面重排、每个 PES 恰含一帧且包位置重复时，才改用尚未输出的画面对应的 PES 时间戳。
    private sealed class CavsTiming(string path)
    {
        private readonly AvsGopJoinProbe probe = new(AVCodecID.AV_CODEC_ID_CAVS);
        private readonly SortedDictionary<long, long> pending = [];
        private readonly HashSet<long> emitted = [];
        private long lastDecoderPts = FF.AV_NOPTS_VALUE;

        public unsafe void Observe(MemoryStream transport, Packet packet)
        {
            if (packet.Position < 0 || packet.Position > transport.Length - TsPacket.Size || packet.Pts == FF.AV_NOPTS_VALUE)
                throw Unavailable(path, "A CAVS picture has no source packet or timestamp.");
            var ts = transport.GetBuffer().AsSpan((int)packet.Position, TsPacket.Size);
            var info = TsPacketParser.Parse(ts);
            var pes = ts[info.PayloadOffset..];
            if (!info.PayloadStart || !TsTimestampFieldCodec.HasValidPesTimestampHeader(pes, out _) ||
                TsTimestampFieldCodec.ReadPesTimestamp(pes[9..]) != (packet.Pts & TimestampMask) ||
                !pending.TryAdd(packet.Pts, packet.Position))
                throw Mismatch(path, "A CAVS picture does not have a unique original PES timestamp.");
            AVPacket* raw = packet;
            probe.Observe(new ReadOnlySpan<byte>(raw->data, raw->size), packet.Pts, packet.Position, corrupt: false);
            if (!probe.HasValidEntry)
                throw Mismatch(path, "The CAVS comparison transport does not contain independent complete GOPs.");
        }

        public unsafe void CheckPicture(Frame frame, bool draining)
        {
            var pts = frame.Pts;
            if (draining && pending.Count is 1 or 2 && probe.HasCompleteDisplay &&
                pts == lastDecoderPts + 1 && emitted.Contains(frame.PacketPosition))
            {
                var next = pending.First();
                ((AVFrame*)frame)->pts = next.Key;
                emitted.Add(next.Value);
                pending.Remove(next.Key);
            }
            else if (!pending.Remove(pts, out var position) || position != frame.PacketPosition || !emitted.Add(position))
                throw Mismatch(path, "A decoded CAVS picture cannot be matched to its original PES.");
            lastDecoderPts = pts;
        }
    }

    private static unsafe bool ProgramContainsStream(AVFormatContext* format, int programId, int streamIndex)
    {
        // FormatContext.Programs 只在 LoadStreamInfo 后建立；这里直接使用解复用器从 PAT/PMT 得出的节目。
        for (var i = 0; i < format->nb_programs; i++)
        {
            var program = new MediaProgram(format->programs[i]);
            if (program.Id == programId && program.ContainsStream(streamIndex))
                return true;
        }
        return false;
    }

    private static long ReadFramePts(Frame frame, string path)
    {
        // PES 与显示画面并非一一对应，只需核对解码后各帧的显示时间是否与计划一致。
        var pts = frame.Pts != FF.AV_NOPTS_VALUE ? frame.Pts : frame.BestEffortTimestamp;
        if (pts == FF.AV_NOPTS_VALUE)
            throw Unavailable(path, "The video decoder returned a picture without a usable presentation timestamp.");
        return pts & TimestampMask;
    }

    private static unsafe byte[] SignFrame(Frame frame, IncrementalHash hash, string path, AVCodecID codec, CancellationToken token)
    {
        AVFrame* raw = frame;
        if ((frame.Flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0 || raw->decode_error_flags != 0)
            throw Mismatch(path, "The video decoder marked a retained picture as corrupt.");

        var descriptor = FF.av_pix_fmt_desc_get((AVPixelFormat)frame.Format);
        if (descriptor == null || descriptor->nb_components != 3 || frame.HasHardwareFramesContext ||
            (descriptor->flags & ffmpeg.AV_PIX_FMT_FLAG_PLANAR) == 0 ||
            (descriptor->flags & (ffmpeg.AV_PIX_FMT_FLAG_BITSTREAM | ffmpeg.AV_PIX_FMT_FLAG_HWACCEL | ffmpeg.AV_PIX_FMT_FLAG_RGB)) != 0 ||
            frame.Width <= 0 || frame.Height <= 0 || (long)frame.Width * frame.Height > MaxFramePixels ||
            codec != AVCodecID.AV_CODEC_ID_CAVS && (frame.Flags & ffmpeg.AV_FRAME_FLAG_INTERLACED) != 0 || raw->repeat_pict != 0)
            throw Unavailable(path, "The decoder returned an unverifiable pixel format or picture layout.");
        // CAVS 可在一个访问单元内编码两场。对比所有行和场序，不去隔行或丢弃第二场。
        if (codec == AVCodecID.AV_CODEC_ID_CAVS)
            AppendNumber(hash, frame.Flags & (ffmpeg.AV_FRAME_FLAG_INTERLACED | FF.AV_FRAME_FLAG_TOP_FIELD_FIRST));

        if (raw->crop_left >= (nuint)frame.Width || raw->crop_right >= (nuint)frame.Width - raw->crop_left ||
            raw->crop_top >= (nuint)frame.Height || raw->crop_bottom >= (nuint)frame.Height - raw->crop_top)
            throw Unavailable(path, "The decoder returned invalid visible picture bounds.");
        if ((raw->crop_top != 0 || raw->crop_bottom != 0 || raw->crop_left != 0 || raw->crop_right != 0) &&
            FF.av_frame_apply_cropping(raw, 1 /* AV_FRAME_CROP_UNALIGNED：允许裁剪后的数据地址不对齐 */) < 0)
            throw Unavailable(path, "The decoder's visible picture could not be cropped.");

        AppendNumber(hash, frame.Width);
        AppendNumber(hash, frame.Height);
        AppendNumber(hash, frame.Format);
        AppendNumber(hash, raw->sample_aspect_ratio.num);
        AppendNumber(hash, raw->sample_aspect_ratio.den);
        AppendNumber(hash, (int)raw->color_range);
        AppendNumber(hash, (int)raw->color_primaries);
        AppendNumber(hash, (int)raw->color_trc);
        AppendNumber(hash, (int)raw->colorspace);
        AppendNumber(hash, (int)raw->chroma_location);
        for (uint plane = 0; plane < 3; plane++)
        {
            token.ThrowIfCancellationRequested();
            var component = descriptor->comp[plane];
            if (component.plane != plane || component.offset != 0 || component.step is not (1 or 2))
                throw Unavailable(path, "The decoder did not return separate packed-sample YUV planes.");
            var width = plane == 0 ? frame.Width : RoundUpShift(frame.Width, descriptor->log2_chroma_w);
            var height = plane == 0 ? frame.Height : RoundUpShift(frame.Height, descriptor->log2_chroma_h);
            var rowBytes = width * component.step;
            var data = raw->data[plane];
            var stride = raw->linesize[plane];
            if (data == null || Math.Abs((long)stride) < rowBytes || !ContainsPlane(raw, data, stride, height, rowBytes))
                throw Unavailable(path, "The decoder returned an invalid video plane or row stride.");
            for (var row = 0; row < height; row++)
                hash.AppendData(new ReadOnlySpan<byte>(data + (long)row * stride, rowBytes));
        }
        return hash.GetHashAndReset();

        static int RoundUpShift(int size, int shift) => (size + (1 << shift) - 1) >> shift;
    }

    private static unsafe bool ContainsPlane(AVFrame* frame, byte* data, int stride, int rows, int rowBytes)
    {
        var last = data + (long)(rows - 1) * stride;
        var firstAddress = (nuint)(stride >= 0 ? data : last);
        var lastAddress = (nuint)(stride >= 0 ? last : data);
        for (var i = 0; i < 8; i++)
        {
            var buffer = frame->buf[(uint)i];
            if (buffer == null || firstAddress < (nuint)buffer->data || lastAddress < firstAddress)
                continue;
            var lastOffset = lastAddress - (nuint)buffer->data;
            var bufferSize = (nuint)buffer->size;
            if (lastOffset <= bufferSize && (nuint)rowBytes <= bufferSize - lastOffset)
                return true;
        }
        return false;
    }

    private static void PrependTables(MemoryStream transport, byte[] tables)
    {
        var payloadLength = (int)transport.Length;
        var totalLength = payloadLength + tables.Length;
        if (transport.Capacity < totalLength)
            transport.Capacity = totalLength;
        transport.SetLength(totalLength);
        var buffer = transport.GetBuffer().AsSpan(0, totalLength);
        buffer[..payloadLength].CopyTo(buffer[tables.Length..]);
        tables.AsSpan().CopyTo(buffer);
    }

    private static void AppendPacket(MemoryStream transport, ReadOnlySpan<byte> packet, int byteLimit, string path)
    {
        var required = (int)transport.Length + packet.Length;
        if (required > byteLimit)
            throw Unavailable(path, "The in-memory transport exceeds the comparison byte budget.");
        if (required > transport.Capacity)
            transport.Capacity = Math.Min(byteLimit, Math.Max(required, transport.Capacity * 2));
        transport.Write(packet);
    }

    private static void AppendReferenceIdentity(IncrementalHash identity, CaptureSlice capture, MemoryStream reference,
        CancellationToken token)
    {
        var slice = capture.Slice;
        var path = Encoding.UTF8.GetBytes(slice.Span.SourcePath);
        AppendNumber(identity, path.Length);
        identity.AppendData(path);
        AppendNumber(identity, slice.SpanIndex);
        AppendNumber(identity, slice.StartPosition);
        AppendNumber(identity, slice.EndPosition);
        AppendNumber(identity, slice.StartPts90k);
        AppendNumber(identity, slice.EndPts90k);
        AppendNumber(identity, slice.ReferenceStartPosition);
        AppendNumber(identity, slice.ReferenceEndPosition);
        AppendNumber(identity, capture.Correction90k);
        AppendNumber(identity, slice.ExpectedPts90k.Count);
        AppendTransportIdentity(identity, reference, token);
    }

    private static void AppendTransportIdentity(IncrementalHash identity, MemoryStream transport, CancellationToken token)
    {
        AppendNumber(identity, transport.Length);
        var bytes = transport.GetBuffer().AsSpan(0, (int)transport.Length);
        for (var offset = 0; offset < bytes.Length; offset += ReadBlockBytes)
        {
            token.ThrowIfCancellationRequested();
            identity.AppendData(bytes.Slice(offset, Math.Min(ReadBlockBytes, bytes.Length - offset)));
        }
    }

    private static void AppendNumber(IncrementalHash hash, long value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static long CorrectTimestamp(long pts, long correction) => ((pts & TimestampMask) + (correction & TimestampMask)) & TimestampMask;

    private static long? CorrectTimestamp(long? pts, long correction) =>
        pts is { } value ? CorrectTimestamp(value, correction) : null;

    private static NotSupportedException Unavailable(string? path, string reason, Exception? inner = null) =>
        WithJoinerError(new NotSupportedException(path is null ? reason : $"{path}: {reason}", inner),
            JoinerExportError.VideoVerificationUnavailable, path);

    private static InvalidDataException Mismatch(string path, string reason, Exception? inner = null) =>
        WithJoinerError(new InvalidDataException($"{path}: {reason}", inner), JoinerExportError.VideoVerificationMismatch, path);

    internal readonly record struct PacketWindow(int SpanIndex, string SourcePath, int SourcePid, long StartPosition,
        long EndPosition, int PacketCount = 0, byte[]? Digest = null);

    // 正式导出时，按片段顺序和源包位置逐窗核对包数与摘要，不再缓存或解码视频。
    internal sealed class PacketReplay(IEnumerable<PacketWindow> plan, int outputPid, bool requireMatch = false) : IDisposable
    {
        private readonly PacketWindow[] windows = [.. plan];
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private int windowIndex;
        private int packetCount;
        private int lastSpan = -1;
        private long lastPosition = -1;

        public void ObserveVideoPacket(int spanIndex, long sourcePosition, long correction90k, ReadOnlySpan<byte> packet)
        {
            if (windows.Length == 0)
                return;
            if (spanIndex < lastSpan || spanIndex == lastSpan && sourcePosition <= lastPosition)
                throw Mismatch(windows[Math.Min(windowIndex, windows.Length - 1)].SourcePath,
                    "The rewritten video packets do not follow their planned physical order.");
            lastSpan = spanIndex;
            lastPosition = sourcePosition;

            while (windowIndex < windows.Length)
            {
                var next = windows[windowIndex];
                if (spanIndex < next.SpanIndex || spanIndex == next.SpanIndex && sourcePosition < next.EndPosition)
                    break;
                FinishWindow(next);
            }
            if (windowIndex == windows.Length)
                return;
            var window = windows[windowIndex];
            if (spanIndex != window.SpanIndex || sourcePosition < window.StartPosition)
                return;

            if (packet.Length != TsPacket.Size || packet[0] != TsPacket.SyncByte ||
                ((packet[1] & 0x1F) << 8 | packet[2]) != outputPid ||
                (sourcePosition - window.StartPosition) % TsPacket.Size != 0)
                throw Mismatch(window.SourcePath, "The rewritten video packet does not match its planned layout or PID.");
            if (requireMatch && packetCount >= window.PacketCount)
                throw Mismatch(window.SourcePath, "The rewritten video window contains more packets than the verified output.");
            if (packetCount == 0)
            {
                if (sourcePosition != window.StartPosition)
                    throw Mismatch(window.SourcePath, "The first rewritten video packet is missing from its planned window.");
                hash.AppendData("TSCutter rewritten video window 1"u8);
                AppendNumber(hash, window.SpanIndex);
                AppendNumber(hash, window.SourcePid);
                AppendNumber(hash, outputPid);
                AppendNumber(hash, window.StartPosition);
                AppendNumber(hash, window.EndPosition);
            }

            Span<byte> entry = stackalloc byte[2 * sizeof(long) + TsPacket.Size];
            BinaryPrimitives.WriteInt64LittleEndian(entry, sourcePosition);
            BinaryPrimitives.WriteInt64LittleEndian(entry[sizeof(long)..], correction90k);
            packet.CopyTo(entry[(2 * sizeof(long))..]);
            hash.AppendData(entry);
            packetCount++;
        }

        public IReadOnlyList<PacketWindow> Complete()
        {
            while (windowIndex < windows.Length)
                FinishWindow(windows[windowIndex]);
            return windows;
        }

        private void FinishWindow(PacketWindow window)
        {
            if (packetCount == 0)
                throw Mismatch(window.SourcePath, "The rewritten output did not contain a planned video window.");
            var digest = hash.GetHashAndReset();
            if (requireMatch)
            {
                if (window.Digest is null || packetCount != window.PacketCount || !digest.AsSpan().SequenceEqual(window.Digest))
                    throw Mismatch(window.SourcePath, "The rewritten video packets differ from the verified output.");
            }
            else
                windows[windowIndex] = window with { PacketCount = packetCount, Digest = digest };
            windowIndex++;
            packetCount = 0;
        }

        public void Dispose() => hash.Dispose();
    }

    private sealed class CaptureGroup(AVCodecID codec)
    {
        public AVCodecID Codec { get; } = codec;
        public List<CaptureSlice> Slices { get; } = [];
        public int ActiveSlice { get; set; } = -1;
        public int FrameCount { get; set; }
        public int ByteLimit { get; set; }
        public MemoryStream Packets { get; } = new();
        public PacketContinuity Continuity { get; } = new();
    }

    private sealed class CaptureSlice(JoinerVideoSlice slice, CaptureGroup group, int index)
    {
        public JoinerVideoSlice Slice { get; } = slice;
        public CaptureGroup Group { get; } = group;
        public int Index { get; } = index;
        public PesEvidence Evidence { get; } = new(slice.Span.SourcePath);
        public TsPacketLayout Layout { get; } = TsPacketLayout.FromPacketOffset(TsPacket.Size, slice.StartPosition);
        public long LastPosition { get; set; } = -1;
        public long Correction90k { get; set; }
        public int PacketOffset { get; set; }
    }

    // 在整个验证窗口内连续检查 TS 包的连续计数器，不在接缝处重置。Observe 返回 false 表示没有新的 PES 负载。
    private sealed class PacketContinuity
    {
        private readonly byte[] previous = new byte[TsPacket.Size];
        private int lastCounter = -1;

        public bool Observe(ReadOnlySpan<byte> packet, TsPacketInfo info, string path, long position)
        {
            if (!info.IsValid || info.TransportError || info.ScramblingControl != 0 ||
                info.AdaptationControl == 2 && info.AdaptationLength != 183 || info.AdaptationControl == 3 && !info.HasPayload ||
                info.PcrFlag && !info.HasPcr || info.OpcrFlag && !info.HasOpcr || info.PayloadStart && !info.HasPayload)
                throw Mismatch(path, $"Invalid or scrambled video TS packet at byte {position}.");
            if (!info.HasPayload)
            {
                if (info.Discontinuity)
                    lastCounter = -1;
                return false;
            }
            if (info.ContinuityCounter == lastCounter && packet.SequenceEqual(previous))
                return false;
            if (lastCounter >= 0 && !info.Discontinuity && info.ContinuityCounter != ((lastCounter + 1) & 15))
                throw Mismatch(path, $"The video TS continuity counter has a gap at byte {position}.");
            lastCounter = info.ContinuityCounter;
            packet.CopyTo(previous);
            return true;
        }
    }

    private readonly record struct Pes(long Position, int PayloadBytes, int DeclaredLength, byte StreamId, long? Pts, long? Dts);

    // 根据实际的 PES 头和负载长度核对改写后的时间戳并检查包是否被截断；画面顺序以连续解码结果为准。
    // AVFrame.pkt_dts 与异步解码器收到的输入有关，不能当作重排后画面所属 PES 的 DTS。
    private sealed class PesEvidence(string path)
    {
        private readonly List<Pes> items = [];
        private readonly byte[] header = new byte[19];
        private long start = -1;
        private int payloadBytes;

        public void Observe(ReadOnlySpan<byte> payload, bool payloadStart, long position)
        {
            if (payloadStart)
            {
                CompletePes();
                start = position;
                payloadBytes = 0;
            }
            if (start < 0)
                throw Mismatch(path, "The comparison transport has video before the first PES start.");
            if (payloadBytes < header.Length)
                payload[..Math.Min(payload.Length, header.Length - payloadBytes)].CopyTo(header.AsSpan(payloadBytes));
            payloadBytes += payload.Length;
        }

        public IReadOnlyList<Pes> Finish()
        {
            CompletePes();
            return items;
        }

        private void CompletePes()
        {
            if (start < 0)
                return;
            var prefix = header.AsSpan(0, Math.Min(payloadBytes, header.Length));
            if (prefix.Length < 9 || prefix[0] != 0 || prefix[1] != 0 || prefix[2] != 1 ||
                prefix[3] is < 0xe0 or > 0xef || (prefix[6] & 0xc0) != 0x80)
                throw Mismatch(path, $"Invalid or truncated video PES header at byte {start}.");
            var length = BinaryPrimitives.ReadUInt16BigEndian(prefix[4..]);
            if (payloadBytes <= 9 + prefix[8] || length != 0 && (payloadBytes < 6 + length || length <= 3 + prefix[8]))
                throw Mismatch(path, $"Truncated video PES at byte {start}.");

            long? pts = null, dts = null;
            if ((prefix[7] >> 6) != 0)
            {
                if (!TsTimestampFieldCodec.HasValidPesTimestampHeader(prefix, out var hasDts))
                    throw Mismatch(path, $"Invalid video PES timestamps at byte {start}.");
                pts = TsTimestampFieldCodec.ReadPesTimestamp(prefix[9..]);
                if (hasDts)
                    dts = TsTimestampFieldCodec.ReadPesTimestamp(prefix[14..]);
            }
            if (items.Count == MaxPesPackets)
                throw Unavailable(path, "The video PES count exceeds the comparison budget.");
            items.Add(new(start, payloadBytes, length, prefix[3], pts, dts));
            start = -1;
        }
    }
}
