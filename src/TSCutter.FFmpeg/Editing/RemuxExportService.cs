using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Muxing;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing;

// 默认直接复制压缩包并重新封装。Joiner 需要统一编码格式时，仅转码指定轨道。
internal sealed unsafe class RemuxExportService
{
    private static readonly AVRational Microseconds = new() { num = 1, den = FF.AV_TIME_BASE };

    /// <summary>片段开始前读取更早的字幕较慢时的提示，见 <see cref="SubtitleLookbackNotice"/>。</summary>
    public IProgress<bool>? SubtitleLookback { get; init; }

    public Task<ExportModifiers> ExportAsync(RemuxExportRequest request, IProgress<RemuxExportProgress>? progress = null,
        CancellationToken cancellationToken = default, ExportTsCheckSession? checkSession = null) =>
        Task.Run(() => Export(request, progress, cancellationToken, checkSession, lookback: SubtitleLookback), cancellationToken);

    internal Task<ExportModifiers> ExportNormalizedAsync(RemuxExportRequest request, JoinerTranscodeService normalizer,
        IProgress<RemuxExportProgress>? progress, CancellationToken token) =>
        Task.Run(() => Export(request, progress, token, normalizer: normalizer), token);

    internal static Task CheckJoinerBoundariesAsync(IReadOnlyList<RemuxExportSegment> segments, CancellationToken token,
        IReadOnlySet<int>? transcodeSlots = null) => Task.Run(() =>
        {
            foreach (var segment in segments)
            {
                token.ThrowIfCancellationRequested();
                using var input = Prepare(segment, token, transcodeSlots: transcodeSlots).Input;
            }
        }, token);

    internal static bool IsSupportedInput(string? name) => name is not null &&
        name.Split(',').Any(format => format is "mov" or "matroska" or "avi" or "flv" or "live_flv");

    /// <summary>
    /// 能否剪辑并导出。AVI、FLV 中的部分旧编码（如 WMV 8、DV、Sorenson H.263）没有一种输出格式放得下，这类文件只能预览；
    /// 其他格式的轨道在导出时逐条检查。
    /// </summary>
    internal static bool CanExport(FormatContext input) => IsSupportedInput(input.InputFormat?.Name) &&
        (input.InputFormat?.Name != "avi" && !input.IsFlv || input.Streams.Any(stream =>
            stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO &&
            (CanCopyTrack("mkv", stream) || CanCopyTrack("mp4", stream) || CanCopyTrack("ts", stream))));

    /// <summary>时:分:秒.毫秒，与界面显示的时间格式相同。</summary>
    private static string FormatSeconds(double seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        return $"{(int)time.TotalHours:D2}:{time.Minutes:D2}:{time.Seconds:D2}.{time.Milliseconds:D3}";
    }

    internal static IReadOnlyList<RemuxExportTrack> DescribeTracks(FormatContext input) => input.Streams.Select(stream =>
    {
        AVStream* raw = stream;
        stream.Metadata.TryGetValue("language", out var language);
        var title = GetTrackTitle(stream.Metadata);
        return new RemuxExportTrack(stream.Index, stream.Codecpar?.CodecName ?? "", raw->codecpar->codec_type,
            language, title, raw->disposition)
        {
            CopyContainers = ContainerFormats.Where(container => CanCopyTrack(container, raw)).ToArray(),
            IsVideoTimecode = raw->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_DATA &&
                raw->codecpar->codec_tag == TimecodeTag && input.Streams.Any(HasTimecode),
            UsesSubtitleSeek = UsesSubtitleSeek(raw->codecpar)
        };
    }).ToArray();

    /// <summary>文字字幕与 DVD 字幕按显示时长裁剪，需要回看。PGS 与 DVB 字幕单独补齐起点的显示状态，不用这项设置。</summary>
    private static bool UsesSubtitleSeek(AVCodecParameters* parameters) =>
        parameters->codec_type == AVMediaType.AVMEDIA_TYPE_SUBTITLE &&
        parameters->codec_id != AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE && !IsDvbSubtitle(parameters->codec_id);

    internal static string FormatName(string container) => container switch
    {
        "mp4" or "m4v" => "mp4", "mov" => "mov", "mkv" => "matroska", "webm" => "webm", "vob" => "vob",
        "ts" or "m2ts" => "mpegts",
        _ => throw new RemuxExportException(RemuxExportError.UnsupportedContainer)
    };

    // 小端排列的 "tmcd"。
    private const uint TimecodeTag = 't' | 'm' << 8 | 'c' << 16 | 'd' << 24;

    private static bool HasTimecode(MediaStream stream) =>
        stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO && stream.Metadata.TryGetValue("timecode", out _);

    private static readonly string[] ContainerFormats = ["mp4", "mov", "m4v", "mkv", "webm", "ts", "m2ts", "vob"];

    /// <summary>
    /// 普通文件默认输出的容器：MP4、MKV 及同类文件保持扩展名表示的格式。MOV、M4V、WebM 放不下要输出的轨道，
    /// 而同结构的 MP4 或 MKV 可以时，使用后者。
    /// </summary>
    internal static string SourceContainer(FormatContext input, string path)
    {
        var mp4 = input.InputFormat?.Name.Split(',').Contains("mov") == true;
        var common = mp4 ? "mp4" : "mkv";
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if (!RemuxContainers.NeedsMatchingSource(extension) || RemuxContainers.IsMp4Family(extension) != mp4)
            return common;
        bool Holds(string container) => input.Streams.All(stream => stream.Codecpar?.CodecType is not
            (AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO or
             AVMediaType.AVMEDIA_TYPE_SUBTITLE or AVMediaType.AVMEDIA_TYPE_ATTACHMENT) || CanCopyTrack(container, stream));
        return Holds(extension) || !Holds(common) ? extension : common;
    }

    /// <summary>打开文件确定默认输出的容器，见 <see cref="SourceContainer(FormatContext, string)"/>。</summary>
    internal static string SourceContainer(string path, CancellationToken token)
    {
        using var input = MediaInputFile.Open(path, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        return SourceContainer(input, path);
    }

    internal static bool CanCopyTrack(string container, MediaStream stream) => CanCopyTrack(container, (AVStream*)stream);

    /// <summary>该容器能否不转码保留轨道。</summary>
    internal static bool CanCopyTrack(string container, AVStream* stream)
    {
        if (container == "ts")
            return SupportsTsTrack(stream);
        var type = stream->codecpar->codec_type;
        var codec = stream->codecpar->codec_id;
        if (type == AVMediaType.AVMEDIA_TYPE_ATTACHMENT)
            return container == "mkv";
        if (CoverArt.Is(stream))
            return CoverArt.Supports(container, codec);
        if (codec == AVCodecID.AV_CODEC_ID_NONE || type == AVMediaType.AVMEDIA_TYPE_SUBTITLE && !SupportsSubtitle(container, codec))
            return false;
        var format = FF.av_guess_format(FormatName(container), null!, null!);
        return format != null && FF.avformat_query_codec(format, codec, 0) > 0 || SupportsNativeDiscTrack(container, codec);
    }

    /// <summary>
    /// MP4、MKV 等来源的轨道能否写入 TS。文字字幕、封面与附件没有对应的 TS 流类型，PGS 与蓝光 PCM 的流类型只用于 M2TS；
    /// VC-1 在 MKV 中省略帧起始码，也没有显示时间戳；AAC 的 LD、ELD 与 USAC 等档次不能用 ADTS 表示。
    /// </summary>
    private static bool SupportsTsTrack(AVStream* stream)
    {
        return (stream->disposition & 1024) == 0 && stream->codecpar->codec_id != AVCodecID.AV_CODEC_ID_VC1 &&
               TransportStreamMuxer.Supports(stream->codecpar);
    }

    private static bool IsDvbSubtitle(AVCodecID codec) => codec is AVCodecID.AV_CODEC_ID_DVB_SUBTITLE or AVCodecID.AV_CODEC_ID_DVB_TELETEXT;

    // PGS 与 DVB 字幕会补齐起点的显示状态；图文电视按包复制，只写入 TS。
    private static bool SupportsSubtitle(string container, AVCodecID codec) => container == "ts" ? IsDvbSubtitle(codec) :
        (codec is AVCodecID.AV_CODEC_ID_MOV_TEXT or AVCodecID.AV_CODEC_ID_ASS or AVCodecID.AV_CODEC_ID_SSA or
            AVCodecID.AV_CODEC_ID_SUBRIP or AVCodecID.AV_CODEC_ID_TEXT or AVCodecID.AV_CODEC_ID_WEBVTT ||
        container is "mkv" or "vob" or "m2ts" &&
        codec is AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE or AVCodecID.AV_CODEC_ID_DVD_SUBTITLE ||
        container == "mkv" && codec == AVCodecID.AV_CODEC_ID_DVB_SUBTITLE);

    private static ExportModifiers Export(RemuxExportRequest request, IProgress<RemuxExportProgress>? progress,
        CancellationToken token, ExportTsCheckSession? checkSession = null, JoinerTranscodeService? normalizer = null,
        IProgress<bool>? lookback = null)
    {
        Validate(request);
        token.ThrowIfCancellationRequested();
        var prepared = new List<PreparedSegment>();
        AVFormatContext* output = null;
        M2tsAvioWriteContext? avioWriter = null;
        IVideoPacketConverter?[] converters = [];
        H264FieldPairWriter? writer = null;
        TransportStreamMuxer? muxer = null;
        AVIOInterruptCB_callback interrupt = _ => token.IsCancellationRequested ? 1 : 0;
        var access = MediaFileAccessHost.Current;
        access.DemandOutput(request.OutputPath);
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!,
            $".tscutter-{Guid.NewGuid():N}.tmp");
        using var record = TemporaryOutputLog.Record(temporary);
        // TS 与 M2TS 输出按顺序写出，可通过自定义 AVIO 写回调把封装器生成的最终字节交给检测会话；
        // MP4/MKV/VOB 的输出管线需要回写，不接入 TS 检测。
        var temporaryOwned = false;
        var transportStream = RemuxContainers.IsTransportStream(request.Segments[0].Settings.Container);
        var useCustomAvio = checkSession is not null && transportStream;
        try
        {
            foreach (var path in request.Segments.Where(segment => segment.Settings.Disc is null).Select(segment => segment.SourcePath).Distinct())
                SourceTimestampException.ThrowIfRestarted(path, token);
            foreach (var segment in request.Segments)
            {
                token.ThrowIfCancellationRequested();
                if (segment.ExactTranscodedVideo && normalizer?.Transcodes(
                        segment.Settings.StreamIndices.IndexOf(segment.Settings.ReferenceVideoIndex)) != true)
                    throw new RemuxExportException(RemuxExportError.InvalidRequest);
                prepared.Add(Prepare(segment, token, transcodeSlots: normalizer?.TranscodeSlots));
            }
            var first = prepared[0];
            // 独立 VOB 使用 MPEG-2 PS 复用器；不写需要配套 IFO 的 DVD-Video 导航包。
            FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null,
                FormatName(first.Segment.Settings.Container), temporary));
            if (output == null)
                throw new OutOfMemoryException();
            output->interrupt_callback = new AVIOInterruptCB { callback = interrupt };
            // 将显示时间起点设为零并保留 B 帧的解码预滚；MP4 通过编辑列表处理。
            output->avoid_negative_ts = transportStream || first.Segment.Settings.Container == "vob" ? 1 : 0;
            // MOV 仅在 FF_COMPLIANCE_UNOFFICIAL 模式下写入 dvcC/dvvC。
            // 否则虽然会保留 RPU 数据，却会丢失杜比视界配置。
            output->strict_std_compliance = -1;
            CreateStreams(output, first, normalizer);
            foreach (var item in prepared.Skip(1))
                CheckCompatibility(first, item, !request.UseFirstTrackMetadata, normalizer);
            converters = new IVideoPacketConverter?[output->nb_streams];
            if (RemuxContainers.IsMp4Family(first.Segment.Settings.Container))
            {
                for (var index = 0; index < output->nb_streams; index++)
                {
                    var stream = output->streams[index];
                    if (stream->codecpar->codec_id != AVCodecID.AV_CODEC_ID_HEVC || (stream->disposition & 1024) != 0)
                        continue;
                    converters[index] = HevcMp4PacketConverter.Create(stream->codecpar);
                    // 参数集只在码流中：按各片段起点关键帧中的参数集补全配置记录，改标 hvc1／dvh1。
                    var outputIndex = index;
                    if (converters[index] is null && prepared.All(item => item.Segment.Settings.Disc is null) &&
                        HevcInBandConfiguration.TryFill(stream->codecpar,
                            prepared.Select(item => (item.Segment.SourcePath, item.Streams[outputIndex], (double?)item.Start)), token))
                        stream->codecpar->codec_tag = RemuxCodecTag.Select("mp4", stream->codecpar);
                }
            }
            else if (first.Segment.Settings.Container == "ts")
            {
                for (var index = 0; index < output->nb_streams; index++)
                    if (output->streams[index]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                        converters[index] = TsVideoPacketConverter.Create(output->streams[index]->codecpar);
            }
            token.ThrowIfCancellationRequested();
            access.BeginMediaOutput(request.OutputPath, request.Segments.Select(segment => segment.SourcePath));
            if (transportStream && AudioRebuild.TsOutputFile.CreateProcessedOnly(temporary,
                    first.Segment.Settings.Container == "m2ts" ? TsPacketLayout.M2tsPacketSize : TsUtil.TsPacketSize) is { } processed)
            {
                // 输出处理（起始时间归零、去除空包）：封装器的输出经处理后再写入文件，检测由处理后的输出流接收。
                useCustomAvio = true;
                temporaryOwned = true;
                avioWriter = M2tsAvioWriteContext.Open(processed, checkSession);
                output->pb = avioWriter.Io;
                output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            }
            else if (useCustomAvio)
            {
                var stream = access.OpenOutput(temporary, FileMode.CreateNew);
                temporaryOwned = true;
                avioWriter = M2tsAvioWriteContext.Open(stream, checkSession);
                output->pb = avioWriter.Io;
                output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            }
            else
            {
                using (access.OpenOutput(temporary, FileMode.CreateNew))
                    temporaryOwned = true;
                FFmpegException.Check(FF.avio_open2(&output->pb, temporary, 2, &output->interrupt_callback, null));
            }
            AVDictionary* options = null;
            if (first.Segment.Settings.Container == "ts")
                muxer = CreateMuxer(output);
            else try
            {
                if (RemuxContainers.IsMp4Family(first.Segment.Settings.Container))
                {
                    // FFmpeg 的 mdta 模式会省略 iTunes covr 封面节点，
                    // 保留封面时使用标准元数据写入方式。
                    if (!first.Streams.Any(index => first.Input.Streams[index].IsAttachedPicture))
                        FFmpegException.Check(FF.av_dict_set(&options, "movflags", "+use_metadata_tags", 0));
                    FFmpegException.Check(FF.av_dict_set(&options, "use_editlist", "1", 0));
                    KeepMillisecondTimescale(output, &options);
                }
                if (first.Segment.Settings.Container == "m2ts")
                {
                    FFmpegException.Check(FF.av_dict_set(&options, "mpegts_m2ts_mode", "1", 0));
                    // 留出解码缓冲，并限制音频 PES 的聚合，避免推迟音频时间戳的写出。
                    output->max_delay = FrameAccurateExportService.TsMuxerBufferDelay;
                    FFmpegException.Check(FF.av_dict_set(&options, "pes_payload_size", "0", 0));
                }
                FFmpegException.Check(FF.avformat_write_header(output, &options));
                DropWrittenCreationTime(output, first.Segment.Settings.Container);
            }
            finally { FF.av_dict_free(&options); }

            progress?.Report(new RemuxExportProgress(0, 0, 0));
            token.ThrowIfCancellationRequested();
            WriteAttachedPictures(output, first);
            var duration = prepared.Sum(item => item.End - item.Start);
            var timer = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            var lastDts = Enumerable.Repeat(FF.AV_NOPTS_VALUE, first.Streams.Length).ToArray();
            var timestampWarningReported = new bool[first.Streams.Length];
            var initialCompositionOffsets = Enumerable.Repeat(FF.AV_NOPTS_VALUE, first.Streams.Length).ToArray();
            double offset = 0;
            long bytes = 0;
            var subtitleOrder = new long[first.Streams.Length];
            writer = new H264FieldPairWriter(output, first.Segment.Settings.Container);
            // 只有一段时没有接缝，视频包不需要解析。
            var seams = first.Streams.Select(index => prepared.Count > 1 && first.Input.Streams[index] is { IsAttachedPicture: false, Codecpar: { } codec }
                ? VideoSeamRewriter.Create(codec.CodecId) : null).ToArray();
            var dvbStates = new DvbSubtitleState?[first.Streams.Length];
            for (var segmentIndex = 0; segmentIndex < prepared.Count; segmentIndex++)
            {
                var item = prepared[segmentIndex];
                token.ThrowIfCancellationRequested();
                EnsureUnchanged(item);
                normalizer?.BeginSegment(item.Segment, item.Input, item.Start, item.End, offset);
                // 写出起点之后的数据包时读取已经结束；跨越起点的字幕可能很早就写出，时间为 0，不算。
                using var notice = SubtitleLookbackNotice.Begin(item.Streams.Any(index =>
                    item.Input.Streams[index].Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE) ? lookback : null);
                // 相邻两段的起点都改写时编号不同；避开编码器常用的 0 和 1。
                var actualEnd = CopyPackets(output, item, offset, lastDts, timestampWarningReported, initialCompositionOffsets, subtitleOrder, dvbStates, converters, seams, muxer, writer, 2 + segmentIndex % 2, token, (time, size) =>
                {
                    if (time > 0)
                        notice?.Dispose();
                    bytes += size;
                    if (timer.Elapsed - lastReport < TimeSpan.FromMilliseconds(100))
                        return;
                    lastReport = timer.Elapsed;
                    var elapsed = Math.Max(timer.Elapsed.TotalSeconds, 0.001);
                    var done = Math.Clamp(offset + time, 0, duration);
                    progress?.Report(new RemuxExportProgress(Math.Min(99.9, done / duration * 100),
                        bytes / elapsed, done > 0 ? elapsed * (duration - done) / done : 0));
                }, normalizer);
                if (normalizer is not null)
                    actualEnd = normalizer.EndSegment(output, actualEnd);
                EnsureUnchanged(item);
                duration += actualEnd - item.End;
                prepared[segmentIndex] = item with { End = actualEnd };
                offset += actualEnd - item.Start;
            }
            token.ThrowIfCancellationRequested();
            // MOV 和 Matroska 支持在写入文件尾时写入章节。
            // 截取到文件末尾时，以保留轨道的实际数据包终点计算偏移，
            // 包括音频和字幕尾部，使章节位置与片段拼接位置一致。
            if (RemuxContainers.IsValid(first.Segment.Settings.Container))
                CopyChapters(output, prepared);
            normalizer?.Finish(output);
            if (muxer is not null)
                muxer.Complete();
            else
                FFmpegException.Check(FF.av_write_trailer(output));
            var movLanguages = MovTrackLanguages.Collect(output, first.Segment.Settings.Container);
            if (useCustomAvio)
            {
                // 自定义 AVIO 不能走 avio_closep 的 URL 关闭逻辑：先冲出封装器缓冲
                // （其中包含 trailer 之后最后 flush 的字节）并检测，再释放原生上下文。
                avioWriter!.Complete();
                output->pb = null;
            }
            else
            {
                FFmpegException.Check(FF.avio_closep(&output->pb));
                if (movLanguages.Count > 0)
                    using (var written = access.OpenOutput(temporary, FileMode.Open, FileAccess.ReadWrite))
                        MovTrackLanguages.Write(written, movLanguages);
            }
            token.ThrowIfCancellationRequested();
            access.PublishOutput(temporary, request.OutputPath, overwrite: false);
            temporaryOwned = false;
            progress?.Report(new RemuxExportProgress(100, bytes / Math.Max(timer.Elapsed.TotalSeconds, 0.001), 0));
            return (prepared.Any(item => item.ConfigurationRecovered) ? ExportModifiers.Av3aConfigurationRecovered : ExportModifiers.None) |
                   (seams.Any(seam => seam is { Rewrote: true }) ? ExportModifiers.VideoOrderContinued : ExportModifiers.None) |
                   (prepared.Any(item => item.RewriteStart.Contains(true)) ? ExportModifiers.StartKeyframeRewritten : ExportModifiers.None) |
                   (timestampWarningReported.Any(corrected => corrected) ? ExportModifiers.TimestampsCorrected : ExportModifiers.None);
        }
        catch (FFmpegException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            if (output != null)
            {
                if (output->pb != null)
                {
                    if (avioWriter != null)
                    {
                        // 释放自定义 AVIO 前先把指针置空，避免悬空指针被再次释放。
                        output->pb = null;
                        avioWriter.Dispose();
                    }
                    else
                    {
                        FF.avio_closep(&output->pb);
                    }
                }
                FF.avformat_free_context(output);
            }
            foreach (var converter in converters)
                converter?.Dispose();
            writer?.Dispose();
            foreach (var item in prepared) item.Input.Dispose();
            if (temporaryOwned)
                access.DiscardOutput(temporary);
            GC.KeepAlive(interrupt);
        }
    }

    internal static void Validate(RemuxExportRequest request)
    {
        if (request.Segments is not { Count: > 0 and <= 256 } || string.IsNullOrWhiteSpace(request.OutputPath))
            throw new RemuxExportException(RemuxExportError.InvalidRequest);
        var container = request.Segments[0].Settings.Container;
        var extension = Path.GetExtension(request.OutputPath);
        if (RemuxContainers.OfFile(request.OutputPath) != container)
            throw new RemuxExportException(RemuxExportError.UnsupportedContainer, extension);
        foreach (var item in request.Segments)
        {
            if (!item.Settings.IsValid || item.Settings.Container != container ||
                !double.IsFinite(item.StartSeconds) || item.StartSeconds < 0 ||
                item.EndSeconds is { } end && (!double.IsFinite(end) || end <= item.StartSeconds) ||
                item.EndAtVideoEof && item.EndSeconds is null)
                throw new RemuxExportException(RemuxExportError.InvalidRequest);
            if (item.Settings.Disc is { } disc && !MediaFileUtil.PathsEqual(item.SourcePath, disc.SourcePath))
                throw new RemuxExportException(RemuxExportError.InvalidRequest);
            if (MediaFileUtil.ConflictsWithSource(request.OutputPath, item.SourcePath))
                throw new RemuxExportException(RemuxExportError.SameFile);
        }
    }

    private sealed record PreparedSegment(RemuxExportSegment Segment, FormatContext Input, int[] Streams,
        double Start, double End, long[] StartDts, long[] EndPts, long[] EndFieldPts, long[] EndDurations, SourceStamp[] Source, bool[] EndHasLeading,
        bool ConfigurationRecovered, long? DecodeSeekTimestamp, bool[] RewriteStart);

    internal sealed record SourceStamp(string Path, long Length, DateTime Modified);

    private static PreparedSegment Prepare(RemuxExportSegment segment, CancellationToken token, double? dvdAnchor = null,
        IReadOnlySet<int>? transcodeSlots = null)
    {
        var source = CaptureSource(segment.SourcePath, segment.Settings.Disc);
        dvdAnchor ??= DvdExportAnchor.For(segment.StartSeconds);
        var input = OpenInput(segment, token, dvdAnchor);
        try
        {
            input.LoadStreamInfo();
            if (segment.Settings.Disc?.Kind == DiscKind.Dvd)
                ResolveDvdMpegAudioLayers(input, token);
            if (segment.Settings.Disc is null && !IsSupportedInput(input.InputFormat?.Name))
                throw new RemuxExportException(RemuxExportError.UnsupportedContainer, input.InputFormat?.Name ?? "");
            AVFormatContext* raw = input;
            var indices = segment.Settings.StreamIndices.ToArray();
            if (indices.Any(index => index >= raw->nb_streams) || segment.Settings.ReferenceVideoIndex >= raw->nb_streams)
                throw new RemuxExportException(RemuxExportError.InvalidRequest);
            var reference = raw->streams[segment.Settings.ReferenceVideoIndex];
            if (reference->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_VIDEO || (reference->disposition & 1024) != 0)
                throw new RemuxExportException(RemuxExportError.InvalidRequest);
            void ReopenAfterDvdEof()
            {
                if (input is not InterruptibleInputFormatContext { DvdTimeline.ReachedEof: true })
                    return;
                // 固定锚点保证重新打开后的时间戳与准备阶段相同。
                input.Dispose();
                input = OpenInput(segment, token, dvdAnchor);
                input.LoadStreamInfo();
                ResolveDvdMpegAudioLayers(input, token);
                raw = input;
                reference = raw->streams[segment.Settings.ReferenceVideoIndex];
            }
            // FLV 没有记录时长时，解复用器用末尾标签的时间戳代替，它已经包含起点。
            var flvEnd = input.IsFlv && FlvTimestampUtil.TryReadFinalTimestamp(segment.SourcePath, token.ThrowIfCancellationRequested) is { } last &&
                (raw->duration <= 0 || raw->duration == last * 1000) ? last / 1000.0 : (double?)null;
            var sourceEnd = segment.Settings.Disc is { } disc
                ? disc.Duration.TotalSeconds + segment.Settings.TimelineOriginSeconds
                : flvEnd ?? StreamEnd(raw, reference, segment.Settings.TimelineOriginSeconds);
            var requestedStart = segment.StartSeconds + segment.Settings.TimelineOriginSeconds;
            var requestedEnd = segment.EndSeconds is { } end ? end + segment.Settings.TimelineOriginSeconds : sourceEnd;
            if (segment.ExactTranscodedVideo)
            {
                // 将所选视频帧的显示时间对齐到源视频的 PTS 刻度，确保复制音频和字幕时使用相同的切点。
                requestedStart = Seconds(Ticks(requestedStart, reference->time_base), reference->time_base);
                if (segment.EndSeconds is not null)
                    requestedEnd = Seconds(Ticks(requestedEnd, reference->time_base), reference->time_base);
            }
            if (segment.EndSeconds is null && segment.Settings.Disc is null)
            {
                foreach (var index in indices)
                {
                    var selected = raw->streams[index];
                    if ((selected->disposition & 1024) == 0 && selected->codecpar->codec_type is
                        AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO or AVMediaType.AVMEDIA_TYPE_SUBTITLE)
                        requestedEnd = Math.Max(requestedEnd, flvEnd ?? StreamEnd(raw, selected, segment.Settings.TimelineOriginSeconds));
                }
            }
            // Matroska 不一定提供视频流时长。明确选中末帧时，使用 Joiner 探测到的显示终点，不用容器估算值校验。
            if (!segment.EndAtVideoEof && (requestedStart >= sourceEnd || segment.EndSeconds is not null && requestedEnd > sourceEnd + 0.1))
                throw new RemuxExportException(RemuxExportError.InvalidBoundary);
            // 从时间轴原点开始的片段（如只标记终点、或删除模式中开头的保留段）：光盘标题的首帧可能略晚于原点，
            // 原点之前没有关键帧时从第一个关键帧开始。
            // DVD 跳转后以目标时间重建时间戳，有的光盘定位偏差可达数十秒，预览标记的时间与导出读取时的时间可能相差很多；
            // 片段带有关键帧压缩包签名时按签名找到标记时看到的那一帧。锚点之后读不到签名时从标题开头重读一次，
            // 仍找不到（或没有签名）再按时间定位。
            var dvd = segment.Settings.Disc?.Kind == DiscKind.Dvd;
            var toEnd = segment.EndSeconds is null || requestedEnd >= sourceEnd - 0.002;
            var signatures = dvd ? FindDvdBoundaries(input, reference->index, requestedStart, requestedEnd,
                segment.StartSignature, toEnd ? null : segment.EndSignature, token) : default;
            var (startBySignature, endBySignature) = (signatures.Start, signatures.End);
            ReopenAfterDvdEof();
            if (dvd && dvdAnchor > 0 && (startBySignature is null && PacketEndSignature.TryParse(segment.StartSignature, out _) ||
                    !toEnd && endBySignature is null && PacketEndSignature.TryParse(segment.EndSignature, out _)))
            {
                input.Dispose();
                input = null!;
                return Prepare(segment, token, 0, transcodeSlots);
            }
            var configurationRecovered = RemuxContainers.IsMp4Family(segment.Settings.Container) &&
                Av3aConfiguration.Recover(input, indices, token,
                    static index => new RemuxExportException(RemuxExportError.UnsupportedTrack, $"#{index}: AV3A"));
            long? decodeSeekTimestamp = null;
            (double Time, long Dts) startBoundary;
            if (segment.ExactTranscodedVideo)
            {
                var anchor = FindDecodeAnchor(input, reference->index, requestedStart, token);
                startBoundary = anchor.Boundary;
                decodeSeekTimestamp = anchor.SeekTimestamp;
            }
            else
            {
                startBoundary = startBySignature
                    ?? FindBoundary(input, reference->index, requestedStart, false, token, firstIfNone: segment.StartSeconds <= 0);
            }
            var endBoundary = toEnd || segment.ExactTranscodedVideo || segment.EndAtVideoEof
                ? (Time: requestedEnd, Dts: long.MaxValue)
                : endBySignature ?? FindBoundary(input, reference->index, requestedEnd, true, token);
            var startTime = segment.ExactTranscodedVideo ? requestedStart : startBoundary.Time;
            if (endBoundary.Time <= startTime)
                throw new RemuxExportException(RemuxExportError.InvalidBoundary);
            var endTime = endBoundary.Time;
            var starts = new long[indices.Length];
            var ends = Enumerable.Repeat(long.MaxValue, indices.Length).ToArray();
            // 终点关键帧的第二场自成一个包时，该包的显示时间戳；没有时与 EndPts 相同。
            var endFields = ends.ToArray();
            var endDurations = new long[indices.Length];
            var endHasLeading = new bool[indices.Length];
            // 起点改写为 IDR 后写出的 H.264 轨道。
            var rewriteStart = new bool[indices.Length];
            for (var i = 0; i < indices.Length; i++)
            {
                var stream = raw->streams[indices[i]];
                if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && (stream->disposition & 1024) == 0)
                {
                    var start = stream->index == reference->index ? startBoundary :
                        FindBoundary(input, stream->index, startBoundary.Time, false, token);
                    var finish = endBoundary.Dts == long.MaxValue ? endBoundary :
                        stream->index == reference->index ? endBoundary :
                            FindBoundary(input, stream->index, endBoundary.Time, true, token);
                    if (Math.Abs(start.Time - startBoundary.Time) > 0.002 || Math.Abs(finish.Time - endBoundary.Time) > 0.002)
                        throw new RemuxExportException(RemuxExportError.InvalidBoundary, $"#{stream->index}");
                    try
                    {
                        InspectGopBoundary(input, stream->index, start.Time, token, out _, out _, segment.Settings.Disc is not null,
                            seekTimestamp: stream->index == reference->index ? decodeSeekTimestamp : null);
                    }
                    catch (RemuxExportException exception) when (exception.Code == RemuxExportError.UnsafeGop)
                    {
                        // H.264 前导画面中有参考画面时，与智能剪辑相同：解码比较起点所在的 GOP，画面一致才能改写起点后复制。
                        if (stream->codecpar->codec_id != AVCodecID.AV_CODEC_ID_H264 ||
                            !FrameAccurateExportService.VerifyIntraStart(input, stream->index, Ticks(start.Time, stream->time_base), token))
                            // 建议的起点换回片段使用的时间轴（相对预览视频的首个显示时间戳）。
                            throw new RemuxExportException(exception.Code, exception.Message)
                            {
                                UsableStarts = FindUsableStarts(input, stream->index, start.Time, token)
                                    .Select(time => time - segment.Settings.TimelineOriginSeconds).ToArray()
                            };
                        rewriteStart[i] = transcodeSlots?.Contains(i) != true;
                    }
                    starts[i] = start.Dts;
                    ends[i] = endFields[i] = finish.Dts == long.MaxValue ? long.MaxValue : Ticks(finish.Time, stream->time_base);
                    if (finish.Dts != long.MaxValue)
                    {
                        if (!segment.EndExclusive)
                        {
                            // 标记终点的关键帧也要写入；音频、字幕和章节延伸到该帧显示结束。
                            var frameEnd = InspectGopBoundary(input, stream->index, finish.Time, token, out var leading,
                                out var secondField, segment.Settings.Disc is not null, end: true);
                            endHasLeading[i] = leading is not null;
                            if (!double.IsFinite(frameEnd) || frameEnd <= finish.Time)
                                throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{stream->index}");
                            endTime = Math.Max(endTime, frameEnd);
                            endDurations[i] = Ticks(frameEnd - finish.Time, stream->time_base);
                            endFields[i] = secondField ?? ends[i];
                        }
                        else if (segment.VerifyJoinerBoundary && transcodeSlots?.Contains(i) != true)
                        {
                            // 不输出终点关键帧时也会跳过排在其后的前导画面。若这些画面本应在出点前显示，则不能直接复制。
                            InspectGopBoundary(input, stream->index, finish.Time, token, out _, out _, end: true,
                                rejectEndLeading: true, displayEndPts: segment.HevcDisplayEndPts);
                            if (segment.HevcDisplayEndPts is { } displayEnd)
                                endTime = Seconds(displayEnd, stream->time_base);
                        }
                        else if (!segment.VerifyJoinerBoundary && stream->index == reference->index)
                        {
                            // 开放 GOP 的前导画面随终点关键帧一起舍去：片段止于其中最早显示的一帧，声音、字幕和下一段都以此为界，不留空档。
                            InspectGopBoundary(input, stream->index, finish.Time, token, out var leading, out _, segment.Settings.Disc is not null, end: true);
                            if (leading > startTime)
                                endTime = leading.Value;
                        }
                    }
                }
                if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_SUBTITLE &&
                    !SupportsSubtitle(segment.Settings.Container, stream->codecpar->codec_id))
                    throw new RemuxExportException(RemuxExportError.UnsupportedTrack, $"#{stream->index}: {stream->codecpar->codec_id}");
            }
            ReopenAfterDvdEof();
            var result = new PreparedSegment(segment, input, indices, startTime, endTime,
                starts, ends, endFields, endDurations, source, endHasLeading, configurationRecovered, decodeSeekTimestamp, rewriteStart);
            input = null!;
            return result;
        }
        finally { input?.Dispose(); }
    }

    private static double StreamEnd(AVFormatContext* input, AVStream* stream, double origin) => stream->duration > 0
        ? Seconds(stream->duration, stream->time_base) +
          (stream->start_time == FF.AV_NOPTS_VALUE ? origin : Seconds(stream->start_time, stream->time_base))
        : input->duration / (double)FF.AV_TIME_BASE +
          (input->start_time == FF.AV_NOPTS_VALUE ? 0 : input->start_time / (double)FF.AV_TIME_BASE);

    /// <summary>
    /// DVD 起止画面一起按签名查找，避免两次完整遍历。重复内容取离标记时间最近的一次；
    /// 读过两个候选的等距范围后即可停止，后续相同内容只会更远。
    /// </summary>
    private static ((double Time, long Dts)? Start, (double Time, long Dts)? End) FindDvdBoundaries(
        FormatContext input, int index, double start, double end, string? startText, string? endText, CancellationToken token)
    {
        var hasStart = PacketEndSignature.TryParse(startText, out var startKey);
        var hasEnd = PacketEndSignature.TryParse(endText, out var endKey);
        if (!hasStart && !hasEnd)
            return default;
        AVStream* stream = input.Streams[index];
        input.SeekFrame(0, index);
        (double Time, long Dts)? first = null, last = null;
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            if (packet.StreamIndex != index || (packet.Flags & 1) == 0)
                continue;
            AVPacket* raw = packet;
            if (raw->pts == FF.AV_NOPTS_VALUE)
                continue;
            var time = Seconds(raw->pts, stream->time_base);
            if (time > Math.Max(start, end) + DvdExportAnchor.LookbackSeconds)
                return (first, last);
            if (raw->dts != FF.AV_NOPTS_VALUE)
            {
                var key = packet.EndSignature;
                if (hasStart && key == startKey && (first is null || Math.Abs(time - start) < Math.Abs(first.Value.Time - start)))
                    first = (time, raw->dts);
                if (hasEnd && key == endKey && (last is null || Math.Abs(time - end) < Math.Abs(last.Value.Time - end)))
                    last = (time, raw->dts);
            }
            if ((!hasStart || first is { } a && time >= start + Math.Abs(a.Time - start)) &&
                (!hasEnd || last is { } b && time >= end + Math.Abs(b.Time - end)))
                return (first, last);
        }
        return (first, last);
    }

    private static ((double Time, long Dts) Boundary, long SeekTimestamp) FindDecodeAnchor(FormatContext input, int index,
        double time, CancellationToken token)
    {
        var timeBase = input.Streams[index].TimeBase;
        var target = Ticks(time, timeBase);
        var seek = target;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var anchor = FindBoundary(input, index, time, false, token, firstIfNone: true, seekTimestamp: seek);
            if (Ticks(anchor.Time, timeBase) <= target)
                return (anchor, seek);
            // MOV 的索引有时按 DTS 定位：请求的 PTS 在下个 GOP 的 DTS 之后时，会错过需要解码的上一 GOP。
            // 先从误定位到的关键帧的 DTS 之前重试；若容器还有时间偏移，再逐步扩大回看范围。
            seek = anchor.Dts <= seek ? anchor.Dts - 1 : seek - Math.Max(1, Ticks(0.25 * (1 << attempt), timeBase));
        }
        throw new RemuxExportException(RemuxExportError.InvalidBoundary, $"#{index}");
    }

    /// <summary>
    /// 定位 time 处或其前（next 为 true 时其后）的关键帧。firstIfNone：向前查找但 time 之前没有关键帧时，
    /// 返回之后的第一个关键帧，用于从时间轴原点开始的片段。
    /// </summary>
    private static (double Time, long Dts) FindBoundary(FormatContext input, int index, double time, bool next,
        CancellationToken token, bool firstIfNone = false, long? seekTimestamp = null)
    {
        var timeBase = input.Streams[index].TimeBase;
        var target = Ticks(time, timeBase);
        input.SeekFrame(seekTimestamp ?? target, index);
        bool AtTarget(double pts) => seekTimestamp is null ? Math.Abs(pts - time) <= 0.002 : Ticks(pts, timeBase) == target;
        (double Time, long Dts)? previous = null;
        double? pendingTime = null;
        long pendingDts = 0, pendingDuration = 0;
        // 依次检查关键帧，确定结果后返回；还要继续读时返回 null。
        (double Time, long Dts)? Check((double Time, long Dts) key)
        {
            if (AtTarget(key.Time)) return key;
            if (key.Time > time) return next ? key : previous ?? (firstIfNone ? key :
                throw new RemuxExportException(RemuxExportError.InvalidBoundary));
            previous = key;
            return null;
        }
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            if (packet.StreamIndex != index) continue;
            AVPacket* raw = packet;
            if (pendingTime is { } pending && raw->dts != FF.AV_NOPTS_VALUE)
            {
                if (Check((pending, raw->dts - pendingDuration)) is { } recovered) return recovered;
                pendingTime = null;
            }
            if (pendingTime is not null)
            {
                if (raw->duration <= 0) throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{index}");
                if (raw->pts != FF.AV_NOPTS_VALUE)
                    pendingDts = Math.Min(pendingDts, raw->pts - pendingDuration);
                pendingDuration += raw->duration;
                continue;
            }
            if ((packet.Flags & 1) == 0) continue;
            if (raw->pts == FF.AV_NOPTS_VALUE)
                throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{index}");
            if (raw->dts == FF.AV_NOPTS_VALUE)
            {
                if (raw->duration <= 0) throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{index}");
                pendingTime = Seconds(raw->pts, timeBase);
                pendingDts = raw->pts;
                pendingDuration = raw->duration;
                continue;
            }
            if (Check((Seconds(raw->pts, timeBase), raw->dts)) is { } value) return value;
        }
        // 关键帧之后直到文件末尾都没有解码时间：取各包都不晚于自身显示时间的最晚值。
        if (pendingTime is { } final && Check((final, pendingDts)) is { } ending) return ending;
        return !next && previous is { } last ? last : throw new RemuxExportException(RemuxExportError.InvalidBoundary);
    }

    /// <summary>
    /// 起点不能使用时，在前后各 20 秒内找最近的可用关键帧：没有前导画面，或前导画面都能丢弃。
    /// 前导画面排在所属关键帧之后、下一关键帧之前。
    /// </summary>
    private static double[] FindUsableStarts(FormatContext input, int index, double boundary, CancellationToken token)
    {
        const double window = 20;
        var earliest = boundary - window;
        var latest = boundary + window;
        AVStream* stream = input.Streams[index];
        var extradata = new ReadOnlySpan<byte>(stream->codecpar->extradata, stream->codecpar->extradata_size);
        input.SeekFrame(Ticks(Math.Max(0, earliest), stream->time_base), index);
        double? before = null, after = null;
        var current = double.NaN;
        var usable = false;
        void Settle()
        {
            // 向后定位可能落到搜索范围前的关键帧。
            if (!double.IsFinite(current) || !usable || current < earliest)
                return;
            if (current < boundary - 0.002)
                before = current;
            else if (current > boundary + 0.002)
                after ??= current;
        }
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            if (packet.StreamIndex != index)
                continue;
            AVPacket* raw = packet;
            if (raw->pts == FF.AV_NOPTS_VALUE)
                continue;
            var pts = Seconds(raw->pts, stream->time_base);
            if ((raw->flags & 1) != 0)
            {
                Settle();
                if (after is not null || pts > latest)
                    break;
                current = pts;
                usable = true;
            }
            else if (double.IsFinite(current) && pts < current - 0.002 &&
                     !LeadingPicture.CanDrop(stream->codecpar->codec_id, new ReadOnlySpan<byte>(raw->data, raw->size), extradata))
                usable = false;
        }
        if (after is null)
            Settle();
        return new[] { before, after }.OfType<double>().ToArray();
    }

    /// <param name="end">终点关键帧：其前导画面显示在截止帧之前，随截止帧一并写入，不需要能丢弃。</param>
    /// <param name="leading">关键帧之后有显示时间更早的前导画面时，其中最早的显示时间。</param>
    /// <param name="secondField">终点关键帧是 H.264 场编码画面、第二场自成一个包时，该包的显示时间戳。</param>
    private static double InspectGopBoundary(FormatContext input, int index, double boundary, CancellationToken token,
        out double? leading, out long? secondField, bool disc = false, bool end = false, bool rejectEndLeading = false, long? seekTimestamp = null,
        long? displayEndPts = null)
    {
        leading = null;
        secondField = null;
        AVStream* stream = input.Streams[index];
        var extradata = new ReadOnlySpan<byte>(stream->codecpar->extradata, stream->codecpar->extradata_size);
        var boundaryPts = Ticks(boundary, stream->time_base);
        var firstDisplay = boundaryPts;
        var exactAnchor = seekTimestamp is not null || rejectEndLeading;
        input.SeekFrame(seekTimestamp ?? boundaryPts, index);
        var found = false;
        var nextTime = double.PositiveInfinity;
        var packetEnd = double.NaN;
        var fields = end && !rejectEndLeading && stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_H264
            ? new H264Splice.FieldPairDetector(extradata) : null;
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            if (packet.StreamIndex != index)
                continue;
            AVPacket* raw = packet;
            if (raw->pts == FF.AV_NOPTS_VALUE)
                throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{index}");
            var pts = Seconds(raw->pts, stream->time_base);
            if (!found)
            {
                if ((raw->flags & 1) == 0 || (exactAnchor ? raw->pts != boundaryPts : Math.Abs(pts - boundary) > 0.002))
                    continue;
                found = true;
                if (raw->duration > 0)
                    packetEnd = pts + Seconds(raw->duration, stream->time_base);
                fields?.Read(new ReadOnlySpan<byte>(raw->data, raw->size));
                continue;
            }
            if (fields is not null)
            {
                // 第二场紧跟在第一场之后，属于终点帧，不是下一帧。
                var paired = fields.Read(new ReadOnlySpan<byte>(raw->data, raw->size)) && raw->pts > boundaryPts;
                fields = null;
                if (paired)
                {
                    secondField = raw->pts;
                    if (raw->duration > 0)
                        packetEnd = pts + Seconds(raw->duration, stream->time_base);
                    continue;
                }
            }
            if (pts > boundary)
                nextTime = Math.Min(nextTime, pts);
            if ((raw->flags & 1) != 0 && (rejectEndLeading ? raw->pts > boundaryPts : pts > boundary + 0.002))
                break;
            if (rejectEndLeading && raw->pts < boundaryPts)
            {
                if (displayEndPts is null || stream->codecpar->codec_id != AVCodecID.AV_CODEC_ID_HEVC ||
                    !LeadingPicture.CanDrop(stream->codecpar->codec_id, new ReadOnlySpan<byte>(raw->data, raw->size), extradata))
                    throw new RemuxExportException(RemuxExportError.UnsafeGop,
                        $"#{index}: the exclusive end at {FormatSeconds(boundary)} has leading pictures that cannot be copied without it.");
                firstDisplay = Math.Min(firstDisplay, raw->pts);
            }
            // 开放 GOP 的前导画面排在访问点之后、显示时间却更早。终点的前导画面所需的参考帧都已写入，随截止帧一并输出；
            // 起点的前导画面缺少上一个 GOP 的参考帧，只能丢弃，而且只有不被其后的画面参考时才能丢弃，否则其后的画面也会解码出错。
            if (pts < boundary - 0.002)
            {
                leading = Math.Min(leading ?? pts, pts);
                if (!end && !LeadingPicture.CanDrop(stream->codecpar->codec_id, new ReadOnlySpan<byte>(raw->data, raw->size), extradata))
                    throw new RemuxExportException(RemuxExportError.UnsafeGop, $"#{index}");
            }
        }
        if (!found || displayEndPts is { } expected && firstDisplay != expected)
            throw new RemuxExportException(RemuxExportError.InvalidBoundary, $"#{index}");
        // DVD 的短 GOP 可能在下一关键包之后才输出夹在两个 I 帧之间的 B 帧。
        // 这些画面不属于要保留的截止帧，不能把下一 I 帧的 PTS 当作它的显示终点，
        // 否则会多算两帧，并把后续合并片段的音视频和字幕整体推迟。
        if (disc && stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_MPEG2VIDEO && double.IsFinite(packetEnd))
            return packetEnd;
        // 先按播放顺序找下一帧，兼容 B 帧重排序和可变帧率，不能按平均帧率补一帧。
        // 文件末帧没有后继画面时，使用压缩包记录的时长。
        return double.IsFinite(nextTime) ? nextTime : packetEnd;
    }

    /// <summary>VOB/M2TS 复用器不提供编码查询，按光盘规范列出可写入的编码。</summary>
    internal static bool SupportsNativeDiscTrack(string container, AVCodecID codec) => container switch
    {
        "vob" => codec is AVCodecID.AV_CODEC_ID_MPEG1VIDEO or AVCodecID.AV_CODEC_ID_MPEG2VIDEO or
            AVCodecID.AV_CODEC_ID_MP1 or AVCodecID.AV_CODEC_ID_MP2 or AVCodecID.AV_CODEC_ID_AC3 or
            AVCodecID.AV_CODEC_ID_DTS or AVCodecID.AV_CODEC_ID_PCM_DVD or AVCodecID.AV_CODEC_ID_PCM_S16BE or
            AVCodecID.AV_CODEC_ID_DVD_SUBTITLE,
        "m2ts" => codec is AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC or
            AVCodecID.AV_CODEC_ID_MPEG2VIDEO or AVCodecID.AV_CODEC_ID_VC1 or AVCodecID.AV_CODEC_ID_AC3 or
            AVCodecID.AV_CODEC_ID_EAC3 or AVCodecID.AV_CODEC_ID_DTS or AVCodecID.AV_CODEC_ID_TRUEHD or
            AVCodecID.AV_CODEC_ID_PCM_BLURAY or AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE,
        _ => false
    };

    private static void ResolveDvdMpegAudioLayers(FormatContext input, CancellationToken token)
    {
        var remaining = input.Streams.Where(stream => stream.Codecpar?.CodecId is
            AVCodecID.AV_CODEC_ID_MP1 or AVCodecID.AV_CODEC_ID_MP2).Select(stream => stream.Index).ToHashSet();
        if (remaining.Count == 0)
            return;
        var count = 0;
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            if (++count > 256)
                break;
            AVPacket* raw = packet;
            if (!remaining.Contains(raw->stream_index) || raw->size < 4 ||
                raw->data[0] != 0xFF || (raw->data[1] & 0xE0) != 0xE0)
                continue;
            // IFO 的 MPEG-1/2 音频标记是版本号，不能直接当作 Layer I/II。
            // 以实际帧头补齐编码类型，只修正封装参数，不改变压缩音频内容。
            var codec = ((raw->data[1] >> 1) & 3) switch
            {
                3 => AVCodecID.AV_CODEC_ID_MP1, 2 => AVCodecID.AV_CODEC_ID_MP2,
                1 => AVCodecID.AV_CODEC_ID_MP3, _ => AVCodecID.AV_CODEC_ID_NONE
            };
            if (codec == AVCodecID.AV_CODEC_ID_NONE)
                continue;
            AVStream* stream = input.Streams[raw->stream_index];
            stream->codecpar->codec_id = codec;
            remaining.Remove(raw->stream_index);
            if (remaining.Count == 0)
                break;
        }
    }

    private static void CreateStreams(AVFormatContext* output, PreparedSegment first, JoinerTranscodeService? normalizer)
    {
        AVFormatContext* input = first.Input;
        FFmpegException.Check(FF.av_dict_copy(&output->metadata, input->metadata, 0));
        for (var slot = 0; slot < first.Streams.Length; slot++)
        {
            var index = first.Streams[slot];
            var source = input->streams[index];
            var attachment = source->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_ATTACHMENT;
            var transcode = normalizer?.Transcodes(slot) == true;
            var cover = CoverArt.Is(source);
            if (!transcode && (first.Segment.Settings.Container == "ts" ? !SupportsTsTrack(source) : attachment ? first.Segment.Settings.Container != "mkv" :
                cover ? !CoverArt.Supports(first.Segment.Settings.Container, source->codecpar->codec_id) :
                FF.avformat_query_codec(output->oformat, source->codecpar->codec_id, 0) <= 0 &&
                !SupportsNativeDiscTrack(first.Segment.Settings.Container, source->codecpar->codec_id)))
                throw new RemuxExportException(RemuxExportError.UnsupportedTrack,
                    $"#{index}: {first.Input.Streams[index].Codecpar?.CodecName}");
            var stream = FF.avformat_new_stream(output, null);
            if (stream == null) throw new OutOfMemoryException();
            stream->time_base = source->time_base;
            stream->avg_frame_rate = source->avg_frame_rate;
            stream->sample_aspect_ratio = source->sample_aspect_ratio;
            stream->disposition = source->disposition;
            if (transcode)
                normalizer!.ConfigureStream(slot, source, stream);
            else
            {
                // 同时复制编解码配置、HDR 静态附加数据、杜比视界配置和显示矩阵。
                FFmpegException.Check(FF.avcodec_parameters_copy(stream->codecpar, source->codecpar));
                stream->codecpar->codec_tag = RemuxCodecTag.Select(first.Segment.Settings.Container, source->codecpar, output->oformat);
                RemuxCodecTag.FillChannelLayout(stream->codecpar);
                if (first.Segment.VerifyJoinerBoundary && first.Segment.Settings.Container == "mkv" &&
                    source->start_time != FF.AV_NOPTS_VALUE && Ticks(first.Start, source->time_base) >= source->start_time)
                    RemoveCopiedMatroskaAudioPriming(stream->codecpar);
            }
            CopyTrackMetadata(stream, source);
            SetTrackLanguage(stream, first.Segment.Settings.AudioLanguages, index, first.Segment.Settings.Container);
            if (source->start_time != FF.AV_NOPTS_VALUE)
                ShiftTimecode(stream, first.Start - Seconds(source->start_time, source->time_base));
            if (cover)
                CoverArt.Configure(first.Segment.Settings.Container, stream, source);
        }
        RemoveDurationTags(&output->metadata);
        if (RemuxContainers.IsTransportStream(first.Segment.Settings.Container))
            LimitServiceName(&output->metadata);
        // 源 MP4/MOV 的文件类型由复用器按输出格式重新写入，不作为元数据保留。
        foreach (var key in new[] { "major_brand", "minor_version", "compatible_brands" })
            FFmpegException.Check(FF.av_dict_set(&output->metadata, key, null!, 0));
    }

    /// <summary>复制轨道元数据：轨道名统一写为 title，并去掉剪辑后不再准确的时长与统计标签。</summary>
    internal static void CopyTrackMetadata(AVStream* target, AVStream* source)
    {
        FFmpegException.Check(FF.av_dict_copy(&target->metadata, source->metadata, 0));
        // MOV 将 trak/udta/name 读取为 name，写入同一节点时却使用 title。
        // 统一两种封装在读取和写入时使用的轨道名称。
        var title = GetTrackTitle(new NativeMetadata(source->metadata));
        if (!string.IsNullOrEmpty(title))
            FFmpegException.Check(FF.av_dict_set(&target->metadata, "title", title, 0));
        RemoveDurationTags(&target->metadata);
    }

    /// <summary><paramref name="languages"/> 中指定了 <paramref name="key"/> 的音轨或字幕轨改用该语言，否则保持来源的语言。</summary>
    internal static void SetTrackLanguage(AVStream* target, IReadOnlyDictionary<int, string>? languages, int key, string container)
    {
        if (languages is null || target->codecpar->codec_type is not
                (AVMediaType.AVMEDIA_TYPE_AUDIO or AVMediaType.AVMEDIA_TYPE_SUBTITLE) ||
            !languages.TryGetValue(key, out var language))
            return;
        // TS 的 DVB 字幕与图文电视每页各写一个语言，附加数据中 DVB 字幕每页 5 字节，图文电视每页 2 字节。
        var pageSize = target->codecpar->codec_id switch
        {
            AVCodecID.AV_CODEC_ID_DVB_SUBTITLE => 5, AVCodecID.AV_CODEC_ID_DVB_TELETEXT => 2, _ => 0
        };
        if (pageSize > 0 && RemuxContainers.IsTransportStream(container))
            language = string.Join(',', Enumerable.Repeat(language, Math.Max(1, target->codecpar->extradata_size / pageSize)));
        FFmpegException.Check(FF.av_dict_set(&target->metadata, "language", language, 0));
        // 来源另外记录的 BCP 47 语言不再相符。
        foreach (var name in new[] { "language_ietf", "language-ietf" })
            FFmpegException.Check(FF.av_dict_set(&target->metadata, name, null!, 0));
    }

    /// <summary>
    /// MP4 类的创建时间在写文件头时已由复用器取用，结束时记入影片信息；留在元数据中会再写成一个自定义标签，读出两份。
    /// </summary>
    internal static void DropWrittenCreationTime(AVFormatContext* output, string container)
    {
        if (RemuxContainers.IsMp4Family(container))
            FFmpegException.Check(FF.av_dict_set(&output->metadata, "creation_time", null!, 0));
    }

    /// <summary>源视频记有起始时间码时，按切掉的开头时长推进，使输出首帧的时间码与源中的同一帧相同。</summary>
    internal static void ShiftTimecode(AVStream* target, double seconds)
    {
        const string key = "timecode";
        if (target->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_VIDEO ||
            !new NativeMetadata(target->metadata).TryGetValue(key, out var timecode))
            return;
        var rate = target->avg_frame_rate;
        if (rate.num > 0 && rate.den > 0 && StartTimecode.Shift(timecode, seconds, rate.num / (double)rate.den) is { } shifted)
            FFmpegException.Check(FF.av_dict_set(&target->metadata, key, shifted, 0));
    }

    /// <summary>
    /// 视频来自毫秒时间基的文件（MKV、WebM 等）时，MP4 的时间刻度也用毫秒。恒定帧率的画面在这类文件中按毫秒取整，
    /// 相邻两帧的间隔会差一格；复用器默认把小于 10000 的刻度成倍放大，一格变成十几格，文件就被识别为可变帧率。
    /// 这个选项对全部视频轨生效，所以各视频轨都适合时才设置。时间码轨的刻度与视频轨相同，毫秒不能准确表示
    /// 它的帧时长，带时间码时不设置。
    /// </summary>
    internal static void KeepMillisecondTimescale(AVFormatContext* output, AVDictionary** options)
    {
        if (HasTimecode(output->metadata))
            return;
        var found = false;
        for (var i = 0; i < output->nb_streams; i++)
        {
            var stream = output->streams[i];
            if (stream->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_VIDEO || (stream->disposition & 1024) != 0)
                continue;
            if (!SuitsMilliseconds(stream) || HasTimecode(stream->metadata))
                return;
            found = true;
        }
        if (found)
            FFmpegException.Check(FF.av_dict_set(options, "video_track_timescale", "1000", 0));

        static bool HasTimecode(AVDictionary* metadata) => FF.av_dict_get(metadata, "timecode", null, 0) != null;
    }

    /// <summary>
    /// 毫秒时间基且每秒不超过 100 帧。帧率更高时，1 毫秒的误差超过帧间隔的一成，仍会被识别为可变帧率；
    /// 拼接时上一段最后一帧的时长内要放下后一段预滚的 DTS，毫秒刻度也可能不够。
    /// </summary>
    internal static bool SuitsMilliseconds(AVStream* stream) => stream->time_base.num == 1 && stream->time_base.den == 1000 &&
        stream->avg_frame_rate.num > 0 && stream->avg_frame_rate.num <= 100L * stream->avg_frame_rate.den;

    // Matroska 会把 AAC 的 initial_padding 写成全轨 CodecDelay。若原始预滚已丢弃，不能再跳过第一包真实音频。
    internal static void RemoveCopiedMatroskaAudioPriming(AVCodecParameters* codecParameters)
    {
        if (codecParameters->codec_id == AVCodecID.AV_CODEC_ID_AAC && codecParameters->initial_padding > 0)
            codecParameters->initial_padding = 0;
    }

    private static void WriteAttachedPictures(AVFormatContext* output, PreparedSegment first)
    {
        for (var i = 0; i < first.Streams.Length; i++)
        {
            AVStream* stream = first.Input.Streams[first.Streams[i]];
            if (CoverArt.Is(stream))
                CoverArt.Write(first.Segment.Settings.Container, output, i, stream);
        }
    }

    /// <summary>去掉来源容器记录的时长、码率等统计；它们会覆盖输出的实际值。</summary>
    internal static void RemoveDurationTags(AVDictionary** metadata)
    {
        foreach (var key in new[] { "DURATION", "NUMBER_OF_FRAMES", "NUMBER_OF_BYTES", "BPS", "_STATISTICS_WRITING_APP",
                     "_STATISTICS_WRITING_DATE_UTC", "_STATISTICS_TAGS" })
        {
            FFmpegException.Check(FF.av_dict_set(metadata, key, null!, 0));
            FFmpegException.Check(FF.av_dict_set(metadata, key + "-eng", null!, 0));
        }
    }

    private static void CheckCompatibility(PreparedSegment first, PreparedSegment other, bool compareMetadata,
        JoinerTranscodeService? normalizer)
    {
        if (first.Streams.Length != other.Streams.Length)
            throw new RemuxExportException(RemuxExportError.IncompatibleStreams);
        for (var i = 0; i < first.Streams.Length; i++)
        {
            if (normalizer?.Transcodes(i) == true)
                continue;
            AVStream* a = first.Input.Streams[first.Streams[i]], b = other.Input.Streams[other.Streams[i]];
            var sameTrack = first.Streams[i] == other.Streams[i] && first.Segment.SourcePath == other.Segment.SourcePath;
            if (StreamMismatch(a, b, compareMetadata, sameTrack) is { } mismatch)
                throw new RemuxExportException(RemuxExportError.IncompatibleStreams,
                    $"#{first.Streams[i]} / #{other.Streams[i]}: {mismatch}");
        }
    }

    internal static string? StreamMismatch(AVStream* first, AVStream* other, bool compareMetadata = true, bool sameTrack = false) =>
        GetStreamMismatch(first, other, compareMetadata, sameTrack) is { } mismatch ? DescribeMismatch(mismatch) : null;

    internal static string DescribeMismatch(RemuxStreamMismatch mismatch) => mismatch switch
    {
        RemuxStreamMismatch.Codec codec => $"{CodecNames.Get(codec.First)} / {CodecNames.Get(codec.Other)}",
        RemuxStreamMismatch.Dimensions size => $"{size.FirstWidth}×{size.FirstHeight} / {size.OtherWidth}×{size.OtherHeight}",
        RemuxStreamMismatch.SampleAspect aspect =>
            $"sample aspect ratio {aspect.FirstNumerator}:{aspect.FirstDenominator} / {aspect.OtherNumerator}:{aspect.OtherDenominator}",
        RemuxStreamMismatch.AudioFormat format =>
            $"{format.FirstRate} Hz, {format.FirstChannels} ch / {format.OtherRate} Hz, {format.OtherChannels} ch",
        RemuxStreamMismatch.CodecParameters => "codec parameters",
        RemuxStreamMismatch.Cover => "cover",
        RemuxStreamMismatch.Metadata => "track metadata",
        RemuxStreamMismatch.CodecSideData sideData => sideData.Type?.ToString() ?? "codec side data",
        RemuxStreamMismatch.ContainerCodec target => $"{target.CodecName} → {target.Container}",
        _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
    };

    /// <param name="sameTrack">两者是否为同一文件中的同一条轨道。</param>
    internal static RemuxStreamMismatch? GetStreamMismatch(AVStream* first, AVStream* other, bool compareMetadata = true,
        bool sameTrack = false)
    {
        var x = first->codecpar;
        var y = other->codecpar;
        if (x->codec_id != y->codec_id || x->codec_type != y->codec_type)
            return new RemuxStreamMismatch.Codec(x->codec_id, y->codec_id);
        if (x->width != y->width || x->height != y->height)
            return new RemuxStreamMismatch.Dimensions(x->width, x->height, y->width, y->height);
        if (x->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
        {
            var a = EffectiveSampleAspect(first);
            var b = EffectiveSampleAspect(other);
            if ((long)a.num * b.den != (long)b.num * a.den)
                return new RemuxStreamMismatch.SampleAspect(a.num, a.den, b.num, b.den);
        }
        if (x->sample_rate != y->sample_rate || !SameChannels(x, y, sameTrack))
            return new RemuxStreamMismatch.AudioFormat(x->sample_rate, x->ch_layout.nb_channels, y->sample_rate, y->ch_layout.nb_channels);
        if (x->format != y->format || x->profile != y->profile || x->level != y->level ||
            x->block_align != y->block_align || x->frame_size != y->frame_size ||
            x->sample_aspect_ratio.num * (long)y->sample_aspect_ratio.den != y->sample_aspect_ratio.num * (long)x->sample_aspect_ratio.den ||
            x->color_range != y->color_range || x->color_primaries != y->color_primaries || x->color_trc != y->color_trc ||
            x->color_space != y->color_space || x->chroma_location != y->chroma_location || x->field_order != y->field_order ||
            !DataEqual(x->extradata, x->extradata_size, y->extradata, y->extradata_size))
            return new RemuxStreamMismatch.CodecParameters();
        if ((first->disposition & 1024) != (other->disposition & 1024) ||
            (first->disposition & 1024) != 0 &&
            !DataEqual(first->attached_pic.data, first->attached_pic.size, other->attached_pic.data, other->attached_pic.size))
            return new RemuxStreamMismatch.Cover();
        if (compareMetadata && (first->disposition != other->disposition || !MetadataEqual(first->metadata, other->metadata)))
            return new RemuxStreamMismatch.Metadata();
        if (x->nb_coded_side_data != y->nb_coded_side_data)
            return new RemuxStreamMismatch.CodecSideData(null);
        for (var side = 0; side < x->nb_coded_side_data; side++)
        {
            var left = x->coded_side_data[side];
            var right = y->coded_side_data[side];
            if (left.type != right.type || !DataEqual(left.data, checked((int)left.size), right.data, checked((int)right.size)))
                return new RemuxStreamMismatch.CodecSideData(left.type);
        }
        return null;
    }

    /// <summary>
    /// 容器只记声道数时，声道布局要读到音频包才能得知。音轨较晚才开始时，位置靠前的片段读不到音频，布局仍为未知；
    /// 同一条轨道的未知布局不视为不同，声道数仍须一致。不同文件的布局可能确实不同，未知时不能当作相同。
    /// </summary>
    private static bool SameChannels(AVCodecParameters* first, AVCodecParameters* other, bool sameTrack) =>
        FF.av_channel_layout_compare(&first->ch_layout, &other->ch_layout) == 0 ||
        sameTrack && first->ch_layout.nb_channels == other->ch_layout.nb_channels &&
        (first->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC ||
         other->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC);

    private static AVRational EffectiveSampleAspect(AVStream* stream)
    {
        // Matroska DisplayWidth / DisplayHeight 可能覆盖码流本身的 SAR；封装输出优先沿用流上的值。
        var aspect = stream->sample_aspect_ratio;
        return aspect.num > 0 && aspect.den > 0 ? aspect : stream->codecpar->sample_aspect_ratio;
    }

    private static string GetTrackTitle(NativeMetadata metadata)
    {
        if (metadata.TryGetValue("title", out var title) && !string.IsNullOrEmpty(title)) return title;
        return metadata.TryGetValue("name", out var name) ? name : "";
    }

    private static bool MetadataEqual(AVDictionary* first, AVDictionary* second)
    {
        if (GetTrackTitle(new NativeMetadata(first)) != GetTrackTitle(new NativeMetadata(second))) return false;
        foreach (var key in new[] { "language", "filename", "mimetype" })
        {
            var a = FF.av_dict_get(first, key, null, 0);
            var b = FF.av_dict_get(second, key, null, 0);
            if ((a == null ? "" : Marshal.PtrToStringUTF8((IntPtr)a->value)) !=
                (b == null ? "" : Marshal.PtrToStringUTF8((IntPtr)b->value))) return false;
        }
        return true;
    }

    private static bool DataEqual(byte* a, int aLength, byte* b, int bLength) => aLength == bLength &&
        new ReadOnlySpan<byte>(a, aLength).SequenceEqual(new ReadOnlySpan<byte>(b, bLength));

    private static void CopyChapters(AVFormatContext* output, IReadOnlyList<PreparedSegment> segments)
    {
        var chapters = new List<(double Start, double End, IntPtr Metadata)>();
        double offset = 0;
        foreach (var item in segments)
        {
            AVFormatContext* input = item.Input;
            for (var i = 0; i < input->nb_chapters; i++)
            {
                var source = input->chapters[i];
                var start = Math.Max(item.Start, Seconds(source->start, source->time_base));
                var end = Math.Min(item.End, Seconds(source->end, source->time_base));
                if (end > start) chapters.Add((offset + start - item.Start, offset + end - item.Start, (IntPtr)source->metadata));
            }
            offset += item.End - item.Start;
        }
        if (chapters.Count == 0) return;
        output->chapters = (AVChapter**)FF.av_mallocz(checked((ulong)chapters.Count * (ulong)sizeof(AVChapter*)));
        if (output->chapters == null) throw new OutOfMemoryException();
        foreach (var value in chapters)
        {
            var chapter = (AVChapter*)FF.av_mallocz((ulong)sizeof(AVChapter));
            if (chapter == null) throw new OutOfMemoryException();
            output->chapters[output->nb_chapters++] = chapter;
            chapter->id = output->nb_chapters - 1;
            chapter->time_base = Microseconds;
            chapter->start = Ticks(value.Start, Microseconds);
            chapter->end = Ticks(value.End, Microseconds);
            FFmpegException.Check(FF.av_dict_copy(&chapter->metadata, (AVDictionary*)value.Metadata, 0));
        }
    }

    private static double CopyPackets(AVFormatContext* output, PreparedSegment item, double offset, long[] lastDts,
        bool[] timestampWarningReported, long[] initialCompositionOffsets, long[] subtitleOrder, DvbSubtitleState?[] dvbStates,
        IVideoPacketConverter?[] converters, VideoSeamRewriter?[] seams, TransportStreamMuxer? muxer,
        H264FieldPairWriter writer, int idrPicId,
        CancellationToken token, Action<double, int> report, JoinerTranscodeService? normalizer)
    {
        var pgs = ReadPgsPreroll(item, token);
        var dvb = ReadDvbPreroll(item, token);
        var timeline = item.Segment.Settings.Disc is { Kind: DiscKind.BluRay } disc ? disc.CreateTimeline() : null;
        var activeSegment = timeline?.FindByRelativeTime((long)Math.Round(item.Start * 90_000));
        AVFormatContext* source = item.Input;
        var clipsSubtitles = item.Streams.Any(index => UsesSubtitleSeek(source->streams[index]->codecpar));
        // MOV 默认按各轨道索引分别向前定位，能保留跨起点的 mov_text 字幕。
        // Matroska 字幕快速模式按公共回看范围读取；关闭后从头读取以保留长字幕。
        // 起点仍在回看范围内时从头读取，避免定位到首个视频关键帧后漏掉开头字幕。
        var formats = item.Input.InputFormat!.Name.Split(',');
        var isMatroska = formats.Contains("matroska");
        var fastSubtitleSeek = clipsSubtitles && isMatroska && item.Segment.Settings.FastSubtitleSeek &&
            item.Start - item.Segment.Settings.TimelineOriginSeconds > SubtitleReadDefaults.LookbackSeconds;
        var scanSubtitles = clipsSubtitles && isMatroska && !fastSubtitleSeek;
        // MOV 解复用器只通知一次样本描述的切换，准备阶段的读包或定位可能已消耗这次通知。
        // 因此 Joiner 复制时重新打开文件，直接按 MP4 轨道索引读包，不再预读。
        var freshMov = item.Segment.VerifyJoinerBoundary && formats.Contains("mov");
        using var scanInput = scanSubtitles || freshMov ? OpenInput(item.Segment, token) : null;
        var input = scanInput ?? item.Input;
        AVFormatContext* rawInput = input;
        if (scanSubtitles)
        {
            // Matroska 新上下文还需要初始化 FFmpeg 内部的 B 帧时间戳状态。
            input.LoadStreamInfo();
        }
        var map = Enumerable.Repeat(-1, checked((int)rawInput->nb_streams)).ToArray();
        for (var i = 0; i < item.Streams.Length; i++) map[item.Streams[i]] = i;
        // MOV 可直接按索引跳过不再需要的轨道数据，避免为字幕读取整段音视频尾部。
        for (var i = 0; i < map.Length; i++)
            if (map[i] < 0) rawInput->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        if (!scanSubtitles)
        {
            var reference = rawInput->streams[item.Segment.Settings.ReferenceVideoIndex];
            var seekStart = fastSubtitleSeek ? item.Start - SubtitleReadDefaults.LookbackSeconds : item.Start;
            var seek = Ticks(seekStart, reference->time_base);
            if (item.DecodeSeekTimestamp is { } verifiedSeek)
                seek = fastSubtitleSeek ? Math.Min(seek, verifiedSeek) : verifiedSeek;
            input.SeekFrame(seek, reference->index);
        }
        var toEof = item.Segment.EndSeconds is null;
        var actualEnd = item.Start;
        var previousDts = lastDts.ToArray();
        var videoStarted = new bool[item.Streams.Length];
        var videoSegments = new DiscSegment?[item.Streams.Length];
        var endFrameWritten = new bool[item.Streams.Length];
        var packetsWritten = new int[item.Streams.Length];
        var needsTimestampBoundaryCheck = Enumerable.Repeat(true, item.Streams.Length).ToArray();
        var splicePrerollFinished = new bool[item.Streams.Length];
        var nextSourceDts = item.StartDts.ToArray();
        var sourceStartDts = item.StartDts.ToArray();
        var finished = new bool[item.Streams.Length];
        // 各 PGS 轨道当前显示集合是否输出；起点之前的集合已由补齐的状态代替。
        var pgsSetKept = new bool[item.Streams.Length];
        var remainingStreams = item.Streams.Length;
        for (var i = 0; i < item.Streams.Length; i++)
        {
            var stream = rawInput->streams[item.Streams[i]];
            if ((stream->disposition & 1024) == 0 && stream->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_ATTACHMENT) continue;
            finished[i] = true;
            remainingStreams--;
            stream->discard = AVDiscard.AVDISCARD_ALL;
        }
        for (var i = 0; i < seams.Length; i++)
            seams[i]?.BeginSegment(rawInput->streams[item.Streams[i]]->codecpar);
        var startRewriters = new H264StartRewriter?[item.Streams.Length];
        for (var i = 0; i < startRewriters.Length; i++)
            if (item.RewriteStart[i])
                startRewriters[i] = new H264StartRewriter(rawInput->streams[item.Streams[i]]->codecpar, idrPicId);
        foreach (var (streamIndex, preroll) in pgs)
            WriteSubtitlePacket(output, muxer, map[streamIndex], preroll.Epoch, offset, lastDts);
        foreach (var (streamIndex, start) in dvb)
        {
            var slot = map[streamIndex];
            if (!start.Covered)
                WriteSubtitlePacket(output, muxer, slot, start.State.CreateStart(item.Start, dvbStates[slot]), offset, lastDts);
            dvbStates[slot] = start.State;
        }
        // 各轨道独立确认终点；在读取下一包之前判断是否结束，避免 continue 绕过退出判断。
        using var packets = input.ReadPackets().GetEnumerator();
        while (remainingStreams > 0 && packets.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            var packet = packets.Current;
            AVPacket* raw = packet;
            if (timeline?.FindByByte(raw->pos) is { } segment)
            {
                if (!ReferenceEquals(activeSegment, segment) && segment.RelativeStart90k / 90_000.0 >= item.Start - 0.002)
                {
                    if (!timeline.Continues(activeSegment, segment))
                    {
                        Array.Fill(needsTimestampBoundaryCheck, true);
                        var transition = segment.RelativeStart90k / 90_000.0;
                        if (transition < item.End)
                            foreach (var subtitleIndex in pgs.Keys.ToArray())
                            {
                                WriteSubtitlePacket(output, muxer, map[subtitleIndex], pgs[subtitleIndex].State.CreateClear(),
                                    offset + Math.Max(0, transition - item.Start), lastDts);
                                pgs[subtitleIndex] = pgs[subtitleIndex] with { State = new PgsSubtitleState() };
                            }
                    }
                    activeSegment = segment;
                }
                var ticks = raw->pts == FF.AV_NOPTS_VALUE ? double.NaN :
                    Seconds(raw->pts, rawInput->streams[raw->stream_index]->time_base) * 90_000;
                if (ticks < segment.RelativeStart90k || ticks >= segment.RelativeStart90k + segment.OutPts90k - segment.InPts90k)
                    continue;
            }
            if (raw->stream_index >= map.Length || map[raw->stream_index] < 0) continue;
            var index = map[raw->stream_index];
            var stream = rawInput->streams[raw->stream_index];
            // 光盘按播放顺序交织包。视频/音频已结束后，给稀疏字幕保留有界前读，
            // 不为等待下一条字幕而继续扫描到整张光盘末尾。
            if (item.Segment.Settings.Disc is not null && !toEof &&
                stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO &&
                raw->pts != FF.AV_NOPTS_VALUE && Seconds(raw->pts, stream->time_base) > item.End + SubtitleReadDefaults.LookbackSeconds &&
                item.Streams.Select((source, slot) => (source, slot)).All(entry => finished[entry.slot] ||
                    input.Streams[entry.source].Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE))
                break;
            if (finished[index])
                continue;
            if (normalizer?.ConsumePacket(index, raw, stream, output) == true)
            {
                if (raw->pts != FF.AV_NOPTS_VALUE)
                    report(Math.Clamp(Seconds(raw->pts, stream->time_base) - item.Start, 0, item.End - item.Start), raw->size);
                if (normalizer.IsSegmentSlotFinished(index))
                {
                    finished[index] = true;
                    remainingStreams--;
                    stream->discard = AVDiscard.AVDISCARD_ALL;
                }
                continue;
            }
            if (item.Segment.VerifyJoinerBoundary)
                ValidateJoinerCopyPacket(raw);
            var type = stream->codecpar->codec_type;
            var isPgs = false;
            var isEndFirstField = false;
            if (type == AVMediaType.AVMEDIA_TYPE_VIDEO && timeline?.FindByByte(raw->pos) is { } videoSegment &&
                !ReferenceEquals(videoSegments[index], videoSegment))
            {
                // 非连续播放项必须从独立访问点接入。入点落在 GOP 内时，过滤掉的
                // 预滚参考帧无法直接拼入输出；强行复制会花屏或导致 DTS 回退。
                if (videoStarted[index] && !timeline.Continues(videoSegments[index], videoSegment) && (raw->flags & 1) == 0)
                    throw new RemuxExportException(RemuxExportError.UnsafeDiscBoundary,
                        FormatSeconds(videoSegment.RelativeStart90k / 90_000.0));
                videoSegments[index] = videoSegment;
            }
            if (type == AVMediaType.AVMEDIA_TYPE_ATTACHMENT || (stream->disposition & 1024) != 0) continue;
            if (item.Segment.Settings.Disc is not null && type == AVMediaType.AVMEDIA_TYPE_AUDIO && raw->pts == FF.AV_NOPTS_VALUE)
            {
                // MPEG-PS/PES 可能只为同组的首个音频帧记录时间戳。
                if (raw->dts != FF.AV_NOPTS_VALUE)
                    raw->pts = raw->dts;
                else if (packetsWritten[index] > 0 && raw->duration > 0)
                    raw->pts = nextSourceDts[index];
                else
                    continue;
            }
            if (raw->pts == FF.AV_NOPTS_VALUE)
                throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{stream->index}");
            if (raw->dts == FF.AV_NOPTS_VALUE)
            {
                if (type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    // Matroska 可能省略 DTS，仅根据后续时间戳和数据包时长，
                    // 补齐片段开头可确定的解码时间戳。
                    if (!videoStarted[index] && Math.Abs(Seconds(raw->pts, stream->time_base) - item.Start) > 0.002) continue;
                    raw->dts = nextSourceDts[index];
                    if (raw->duration <= 0) throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{stream->index}");
                }
                else raw->dts = raw->pts;
            }
            nextSourceDts[index] = raw->dts + raw->duration;
            var pts = Seconds(raw->pts, stream->time_base);
            var packetDuration = Math.Max(0, Seconds(raw->duration, stream->time_base));
            var end = pts + packetDuration;
            var isEndFrame = type == AVMediaType.AVMEDIA_TYPE_VIDEO && (raw->pts == item.EndPts[index] || raw->pts == item.EndFieldPts[index]);
            // 起点关键帧之后、显示时间更早的前导画面缺少参考帧：边界检查已确认其后的画面不依赖它们，直接丢弃。
            if (type == AVMediaType.AVMEDIA_TYPE_VIDEO && videoStarted[index] && pts < item.Start - 0.002)
            {
                if (startRewriters[index] is { } skipping)
                    RewriteStart(skipping, raw, leading: true);
                continue;
            }
            // 截止关键帧之后、显示时间更早的前导画面属于片段，随截止帧写入；读到显示时间更晚的画面时结束。
            if (endFrameWritten[index] && raw->pts > item.EndFieldPts[index])
            {
                finished[index] = true;
                remainingStreams--;
                if (item.Segment.Settings.Disc is null)
                    stream->discard = AVDiscard.AVDISCARD_ALL;
                continue;
            }
            if (type == AVMediaType.AVMEDIA_TYPE_VIDEO)
            {
                if (!videoStarted[index])
                {
                    if ((raw->flags & 1) == 0 || Math.Abs(pts - item.Start) > 0.002)
                    {
                        if ((raw->flags & 1) != 0 && pts > item.Start + 0.002)
                            throw new RemuxExportException(RemuxExportError.InvalidBoundary, $"#{stream->index}");
                        continue;
                    }
                    // MKV 定位后可能缺少开头几个 DTS；字幕回看则能恢复它们。
                    // 两次读取的 DTS 可相差若干毫秒，起止帧必须按实际 PTS 识别。
                    sourceStartDts[index] = raw->dts;
                    videoStarted[index] = true;
                }
                // 终点不含该帧：读到终点关键帧即结束该视频轨道，此前解码的画面都已写入。
                if (isEndFrame && item.Segment.EndExclusive)
                {
                    finished[index] = true;
                    remainingStreams--;
                    if (item.Segment.Settings.Disc is null)
                        stream->discard = AVDiscard.AVDISCARD_ALL;
                    continue;
                }
                if (raw->pts > item.EndFieldPts[index] || item.Segment.HevcDisplayEndPts is { } displayEnd && raw->pts >= displayEnd)
                    throw new RemuxExportException(RemuxExportError.InvalidBoundary, $"#{stream->index}");
                // VFR 压缩包的解码时长可能不同于显示时长；终点帧须完整显示后再结束。两场各占一个包时，第一场到第二场为止。
                if (isEndFrame)
                {
                    isEndFirstField = raw->pts < item.EndFieldPts[index];
                    raw->duration = isEndFirstField ? item.EndFieldPts[index] - raw->pts
                        : item.EndPts[index] + item.EndDurations[index] - raw->pts;
                }
            }
            else if (type == AVMediaType.AVMEDIA_TYPE_SUBTITLE)
            {
                // 按轨道内的时间顺序读取；跨越终点的事件裁剪后仍继续接收重叠字幕，
                // 直到读到起始时间已到终点的下一条事件。
                if (!toEof && pts >= item.End)
                {
                    finished[index] = true;
                    remainingStreams--;
                    if (item.Segment.Settings.Disc is null)
                        stream->discard = AVDiscard.AVDISCARD_ALL;
                    continue;
                }
                if (stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_DVD_SUBTITLE)
                {
                    var clipped = VobSubtitlePacket.Clip(new ReadOnlySpan<byte>(raw->data, raw->size),
                        pts, item.Start, item.End);
                    if (clipped is null)
                        continue;
                    ReplaceData(raw, clipped.Bytes);
                    raw->pts = Ticks(clipped.Start, stream->time_base);
                    raw->dts = raw->pts;
                    raw->duration = Ticks(clipped.Duration, stream->time_base);
                }
                else if (IsDvbSubtitle(stream->codecpar->codec_id))
                {
                    // 起点之前开始显示的 DVB 字幕已在起点补写，选择范围内的显示集合原样复制。
                    if (pts < item.Start)
                        continue;
                    if (dvb.TryGetValue(raw->stream_index, out var dvbState))
                        dvbState.State.Read(new ReadOnlySpan<byte>(raw->data, raw->size), pts);
                    raw->dts = raw->pts;
                }
                else if (pgs.TryGetValue(raw->stream_index, out var state))
                {
                    // PGS 通常没有包时长，显示与清屏由显示集合决定。
                    // 起点状态已补齐，此处原样复制后续集合，不能当作零时长文字字幕丢弃。
                    // 光盘的显示集合按段分包：PCS 在前且显示时间最晚，其后的 WDS、PDS、ODS 与 END 更早。
                    // 整个集合按 PCS 的显示时间取舍，起点落在集合内部时不能只留下其中几段。
                    if (StartsPgsDisplaySet(new ReadOnlySpan<byte>(raw->data, raw->size)))
                        pgsSetKept[index] = pts >= item.Start;
                    if (!pgsSetKept[index])
                        continue;
                    if (PgsSubtitlePacket.Decompress(new ReadOnlySpan<byte>(raw->data, raw->size)) is { } decoded)
                        ReplaceData(raw, decoded);
                    state.State.Read(new ReadOnlySpan<byte>(raw->data, raw->size));
                    // 同一集合内各段的 PTS 不单调，沿用源 DTS 作为解码顺序（不晚于 PTS）。
                    raw->dts = Math.Min(raw->dts, raw->pts);
                    isPgs = true;
                    if (!toEof && end > item.End)
                        raw->duration = Ticks(item.End - pts, stream->time_base);
                }
                else
                {
                    if (end <= item.Start)
                        continue;
                    var clippedStart = Math.Max(pts, item.Start);
                    var clippedEnd = toEof ? end : Math.Min(end, item.End);
                    if (stream->codecpar->codec_id is AVCodecID.AV_CODEC_ID_ASS or AVCodecID.AV_CODEC_ID_SSA &&
                        (clippedStart > pts || clippedEnd < end))
                        ClipAssEffects(raw, clippedStart - pts, end - pts);
                    raw->pts = Ticks(clippedStart, stream->time_base);
                    raw->dts = raw->pts;
                    raw->duration = Ticks(clippedEnd - clippedStart, stream->time_base);
                    if (stream->codecpar->codec_id is AVCodecID.AV_CODEC_ID_ASS or AVCodecID.AV_CODEC_ID_SSA)
                        RewriteAssReadOrder(raw, subtitleOrder[index]++);
                }
            }
            else
            {
                if (pts < item.Start) continue;
                if (!toEof && pts >= item.End)
                {
                    finished[index] = true;
                    remainingStreams--;
                    if (item.Segment.Settings.Disc is null)
                        stream->discard = AVDiscard.AVDISCARD_ALL;
                    continue;
                }
                if (type == AVMediaType.AVMEDIA_TYPE_AUDIO && item.Segment.EndAtVideoEof && end > item.End)
                    raw->duration = Ticks(item.End - pts, stream->time_base);
            }
            var presentationDuration = Math.Max(0, Seconds(raw->duration, stream->time_base));
            if (toEof && presentationDuration == 0 && type == AVMediaType.AVMEDIA_TYPE_VIDEO)
            {
                if (stream->avg_frame_rate.num <= 0 || stream->avg_frame_rate.den <= 0)
                    throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{stream->index}");
                presentationDuration = stream->avg_frame_rate.den / (double)stream->avg_frame_rate.num;
            }
            actualEnd = Math.Max(actualEnd, Seconds(raw->pts, stream->time_base) + presentationDuration);
            var timeBase = output->streams[index]->time_base;
            // 音频延迟：各片段的音轨统一平移，接缝前后的相对关系不变；提前到输出开头之前的声音不输出。
            var delay = type == AVMediaType.AVMEDIA_TYPE_AUDIO ? item.Segment.Settings.AudioDelayMs / 1000.0 : 0;
            if (delay < 0 && Seconds(raw->dts, stream->time_base) - item.Start + offset + delay < 0)
                continue;
            raw->pts = Ticks(Seconds(raw->pts, stream->time_base) - item.Start + offset + delay, timeBase);
            raw->dts = Ticks(Seconds(raw->dts, stream->time_base) - item.Start + offset + delay, timeBase);
            raw->duration = Ticks(Seconds(raw->duration, stream->time_base), timeBase);
            if (type == AVMediaType.AVMEDIA_TYPE_VIDEO && previousDts[index] != FF.AV_NOPTS_VALUE)
            {
                var firstDts = Ticks(Seconds(sourceStartDts[index], stream->time_base) - item.Start + offset, timeBase);
                var splice = Ticks(offset, timeBase);
                if (raw->dts >= splice)
                    splicePrerollFinished[index] = true;
                if (!splicePrerollFinished[index] && firstDts <= previousDts[index] && raw->dts < splice)
                {
                    // 不同帧率或重排序延迟会让下一段预滚与上一段 DTS 重叠。
                    // 将这段预滚压入拼接前的可用间隔，保留 PTS 和压缩包内容。
                    var firstAvailable = previousDts[index] + 1;
                    if (firstAvailable >= splice)
                        throw new RemuxExportException(RemuxExportError.NonMonotonicTimestamp, $"#{stream->index}");
                    raw->dts = Math.Max(lastDts[index] + 1, firstAvailable + (long)Math.Floor(
                        (raw->dts - firstDts) / (double)(splice - firstDts) * (splice - firstAvailable)));
                    if (raw->dts >= splice || raw->dts > raw->pts)
                        throw new RemuxExportException(RemuxExportError.NonMonotonicTimestamp, $"#{stream->index}");
                }
            }
            if (type == AVMediaType.AVMEDIA_TYPE_VIDEO)
            {
                if (initialCompositionOffsets[index] == FF.AV_NOPTS_VALUE)
                    initialCompositionOffsets[index] = raw->pts - raw->dts;
                // MP4 的媒体时长按 DTS 计算。末端重排序延迟增大时，需同步推进终点 DTS，
                // 否则文件报告的时长可能短于截止帧的播放时间；PTS 和帧显示时长保持不变。
                // 截止帧之后还有前导画面时，它们写入后 DTS 自然延续到截止帧显示结束，不需要推进。
                if (isEndFrame && RemuxContainers.IsMp4Family(item.Segment.Settings.Container) && !item.EndHasLeading[index])
                    raw->dts = Math.Max(raw->dts, raw->pts - initialCompositionOffsets[index]);
            }
            if (isPgs)
                (raw->pts, raw->dts) = PgsTimestamps(raw->pts, raw->dts, lastDts[index]);
            var strict = type is AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO;
            if (!needsTimestampBoundaryCheck[index])
            {
                strict &= (output->oformat->flags & ffmpeg.AVFMT_TS_NONSTRICT) == 0;
                MuxTimestampCorrection.CorrectAndWarn(raw, lastDts[index], strict, index, ref timestampWarningReported[index]);
            }
            if (lastDts[index] != FF.AV_NOPTS_VALUE && (raw->dts < lastDts[index] || strict && raw->dts == lastDts[index]))
                throw new RemuxExportException(RemuxExportError.NonMonotonicTimestamp, $"#{stream->index}");
            lastDts[index] = raw->dts;
            raw->stream_index = index;
            raw->pos = -1;
            var size = raw->size;
            if (startRewriters[index] is { } rewriter)
                RewriteStart(rewriter, raw, leading: false);
            seams[index]?.Process(raw);
            var converted = converters[index] is { } converter ? Convert(converter, raw) : raw;
            if (muxer is not null)
                Mux(muxer, converted);
            else
                writer.Write(converted);
            packetsWritten[index]++;
            needsTimestampBoundaryCheck[index] = false;
            // DVD 的短 GOP 可能在下一关键包之后才输出前导画面，始终读到显示时间更晚的画面为止。
            var discMpeg2 = item.Segment.Settings.Disc is not null && stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_MPEG2VIDEO;
            if (isEndFrame && (discMpeg2 || item.EndHasLeading[index] || isEndFirstField))
                endFrameWritten[index] = true;
            else if (isEndFrame)
            {
                finished[index] = true;
                remainingStreams--;
                if (item.Segment.Settings.Disc is null)
                    stream->discard = AVDiscard.AVDISCARD_ALL;
            }
            report(Math.Clamp(pts - item.Start, 0, item.End - item.Start), size);
        }
        writer.Flush();
        for (var i = 0; i < item.Streams.Length; i++)
        {
            var stream = rawInput->streams[item.Streams[i]];
            if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO &&
                (stream->disposition & 1024) == 0 && packetsWritten[i] == 0 && normalizer?.Transcodes(i) != true)
                throw new RemuxExportException(RemuxExportError.NoPackets, $"#{stream->index}");
        }
        if (!toEof)
        {
            foreach (var (streamIndex, state) in pgs)
                // 与下一段的起点用同一算式，避免小数误差使两者在毫秒时间基中取整到不同刻度。
                WriteSubtitlePacket(output, muxer, map[streamIndex], state.State.CreateClear(),
                    offset + (item.End - item.Start), lastDts);
            foreach (var state in dvb.Values)
                state.State.Finish(item.End);
        }
        return toEof ? actualEnd : item.End;
    }

    /// <summary>改写起点之后的一个 H.264 包，或记录一个丢弃的前导画面；码流结构不支持时按起点不能使用处理。</summary>
    private static void RewriteStart(H264StartRewriter rewriter, AVPacket* packet, bool leading)
    {
        try
        {
            if (leading)
                rewriter.SkipLeading(packet);
            else
                rewriter.Process(packet);
        }
        catch (InvalidDataException exception)
        {
            throw new RemuxExportException(RemuxExportError.UnsafeGop, $"#{packet->stream_index}: {exception.Message}");
        }
    }

    private static void ValidateJoinerCopyPacket(AVPacket* packet)
    {
        for (var i = 0; i < packet->side_data_elems; i++)
            if (packet->side_data[i].type is AVPacketSideDataType.AV_PKT_DATA_NEW_EXTRADATA or AVPacketSideDataType.AV_PKT_DATA_PARAM_CHANGE)
                throw new RemuxExportException(RemuxExportError.IncompatibleStreams,
                    $"#{packet->stream_index}: codec configuration changed at {packet->pts}.");
    }

    private static Dictionary<int, (DvbSubtitleState State, bool Covered)> ReadDvbPreroll(PreparedSegment item, CancellationToken token)
    {
        if (!item.Streams.Any(index => item.Input.Streams[index].Codecpar?.CodecId == AVCodecID.AV_CODEC_ID_DVB_SUBTITLE))
            return [];
        // 另开一个上下文，不影响复制时的定位与时间戳状态。
        using var input = OpenInput(item.Segment, token);
        return DvbSubtitleState.ReadStarts(input, item.Segment.Settings.ReferenceVideoIndex, item.Streams, item.Start, token);
    }

    private sealed record PgsPreroll(PgsSubtitleState State, byte[] Epoch);

    private static Dictionary<int, PgsPreroll> ReadPgsPreroll(PreparedSegment item, CancellationToken token)
    {
        var indices = item.Streams.Where(index =>
            item.Input.Streams[index].Codecpar?.CodecId == AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE).ToArray();
        if (indices.Length == 0)
            return [];
        // 优先回看附近的显示集合；缺少对象或长时间没有字幕时扩大范围，
        // 直到取得完整状态，不能把“附近没有字幕包”误判为已清屏。
        var lookback = SubtitleReadDefaults.LookbackSeconds;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var start = Math.Max(item.Segment.Settings.TimelineOriginSeconds, item.Start - lookback);
            var fromBeginning = start <= item.Segment.Settings.TimelineOriginSeconds;
            using var input = OpenInput(item.Segment, token);
            if (item.Segment.Settings.Disc is not null)
                input.LoadStreamInfo();
            AVFormatContext* raw = input;
            if (raw->nb_streams != item.Input.Streams.Count)
                throw new RemuxExportException(RemuxExportError.SourceChanged);
            var states = indices.ToDictionary(index => index, _ => new PgsSubtitleState());
            var timeline = item.Segment.Settings.Disc is { Kind: DiscKind.BluRay } disc ? disc.CreateTimeline() : null;
            var activeSegment = timeline?.FindByRelativeTime((long)Math.Round(start * 90_000));
            var knownBeginning = fromBeginning;
            for (var i = 0; i < raw->nb_streams; i++)
                if (!states.ContainsKey(i) && (timeline is null || i != item.Segment.Settings.ReferenceVideoIndex))
                    raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
            if (!fromBeginning)
            {
                var video = raw->streams[item.Segment.Settings.ReferenceVideoIndex];
                input.SeekFrame(Ticks(start, video->time_base), video->index);
            }
            var remaining = indices.ToHashSet();
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                AVPacket* data = packet;
                if (timeline?.FindByByte(data->pos) is { } segment && !ReferenceEquals(activeSegment, segment) &&
                    segment.RelativeStart90k / 90_000.0 < item.Start)
                {
                    if (!timeline.Continues(activeSegment, segment))
                    {
                        foreach (var index in indices)
                            states[index] = new PgsSubtitleState();
                        knownBeginning = true;
                    }
                    activeSegment = segment;
                }
                if (timeline is not null && data->stream_index == item.Segment.Settings.ReferenceVideoIndex &&
                    data->pts != FF.AV_NOPTS_VALUE && Seconds(data->pts, raw->streams[data->stream_index]->time_base) > item.Start + 2)
                    break;
                if (!remaining.Contains(data->stream_index))
                    continue;
                if (data->pts == FF.AV_NOPTS_VALUE)
                    throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{data->stream_index}");
                // 与复制时一致：显示集合按 PCS 的显示时间取舍，起点之后开始的集合不计入起点状态。
                if (Seconds(data->pts, raw->streams[data->stream_index]->time_base) >= item.Start &&
                    StartsPgsDisplaySet(new ReadOnlySpan<byte>(data->data, data->size)))
                {
                    remaining.Remove(data->stream_index);
                    if (remaining.Count == 0)
                        break;
                    continue;
                }
                if (timeline?.FindByByte(data->pos) is { } packetSegment)
                {
                    var ticks = Seconds(data->pts, raw->streams[data->stream_index]->time_base) * 90_000;
                    if (ticks < packetSegment.RelativeStart90k || ticks >= packetSegment.RelativeStart90k + packetSegment.OutPts90k - packetSegment.InPts90k)
                        continue;
                }
                states[data->stream_index].Read(new ReadOnlySpan<byte>(data->data, data->size));
            }
            var result = new Dictionary<int, PgsPreroll>();
            foreach (var (index, state) in states)
                if (state.CreateEpoch(knownBeginning) is { } epoch)
                    result[index] = new PgsPreroll(state, epoch);
            if (result.Count == indices.Length)
                return result;
            if (fromBeginning)
                throw new RemuxExportException(RemuxExportError.UnsupportedTrack, "PGS preroll");
            lookback *= 4;
        }
    }

    /// <summary>换掉包的数据，时间戳等属性不变。</summary>
    internal static void ReplaceData(AVPacket* packet, byte[] data)
    {
        using var replacement = new Packet();
        AVPacket* target = replacement;
        FFmpegException.Check(FF.av_new_packet(target, data.Length));
        FFmpegException.Check(FF.av_packet_copy_props(target, packet));
        data.CopyTo(new Span<byte>(target->data, target->size));
        FF.av_packet_unref(packet);
        FF.av_packet_move_ref(packet, target);
    }

    /// <summary>包以 PCS 开头（先解开 Matroska 的 zlib 封装）；损坏的压缩数据与读取显示状态时一样按不支持的字幕处理。</summary>
    internal static bool StartsPgsDisplaySet(ReadOnlySpan<byte> data)
    {
        try
        {
            return PgsSubtitlePacket.StartsDisplaySet(PgsSubtitlePacket.Decompress(data) ?? data);
        }
        catch (System.IO.InvalidDataException)
        {
            throw new RemuxExportException(RemuxExportError.UnsupportedTrack, "PGS display set");
        }
    }

    /// <summary>
    /// PGS 段的输出时间戳：沿用源 DTS。起点补齐的状态与片段切换处的清屏写在拼接时刻，其后首个集合的 DTS 可能更早，
    /// 此时抬到上一包的 DTS。集合在拼接时刻之后不久开始时，PCS 之后的 WDS、PDS、ODS 与 END 的 PTS 可能早于拼接时刻，
    /// 一并抬到该 DTS（DTS 不能晚于 PTS）；显示时间由 PCS 决定，PCS 本身不早于拼接时刻，不受影响。
    /// </summary>
    internal static (long Pts, long Dts) PgsTimestamps(long pts, long dts, long lastDts)
    {
        if (lastDts != FF.AV_NOPTS_VALUE && dts < lastDts)
            dts = lastDts;
        return (Math.Max(pts, dts), dts);
    }

    /// <summary>
    /// 智能剪辑补写的 PGS 集合（片段起点的状态与结尾的清屏）的输出时间戳。前一段的清屏与后一段的起点状态是同一拼接时刻，
    /// 但按各自片段换算，在 MKV 的毫秒时间基中取整后可能相差一个刻度，此时沿用上一包的 DTS；相差更多仍按时间戳错误处理。
    /// </summary>
    internal static long PgsSpliceTime(long time, long lastDts) =>
        lastDts != FF.AV_NOPTS_VALUE && lastDts - time == 1 ? lastDts : time;

    private static void WriteSubtitlePacket(AVFormatContext* output, TransportStreamMuxer? muxer, int index, byte[] bytes, double time,
        long[] lastDts)
    {
        if (bytes.Length == 0)
            return;
        using var packet = new Packet();
        AVPacket* raw = packet;
        FFmpegException.Check(FF.av_new_packet(raw, bytes.Length));
        bytes.CopyTo(new Span<byte>(raw->data, raw->size));
        raw->stream_index = index;
        raw->pts = raw->dts = Ticks(time, output->streams[index]->time_base);
        raw->pos = -1;
        raw->flags = 1;
        if (lastDts[index] != FF.AV_NOPTS_VALUE && raw->dts < lastDts[index])
            throw new RemuxExportException(RemuxExportError.NonMonotonicTimestamp, $"#{index}");
        lastDts[index] = raw->dts;
        if (muxer is not null)
            Mux(muxer, raw);
        else
            FFmpegException.Check(FF.av_interleaved_write_frame(output, raw));
    }

    /// <summary>
    /// TS 中标题写为节目名称，长度用一个字节表示。超过时截短，不切开字符。
    /// </summary>
    internal static void LimitServiceName(AVDictionary** metadata)
    {
        foreach (var key in new[] { "title", "service_name" })
        {
            if (!new NativeMetadata(*metadata).TryGetValue(key, out var name) || Encoding.UTF8.GetByteCount(name) <= MaxServiceNameBytes)
                continue;
            var length = 0;
            var bytes = 0;
            foreach (var rune in name.EnumerateRunes())
            {
                if (bytes + rune.Utf8SequenceLength > MaxServiceNameBytes)
                    break;
                bytes += rune.Utf8SequenceLength;
                length += rune.Utf16SequenceLength;
            }
            FFmpegException.Check(FF.av_dict_set(metadata, key, name[..length], 0));
        }
    }

    private const int MaxServiceNameBytes = 250;

    private static TransportStreamMuxer CreateMuxer(AVFormatContext* output)
    {
        try
        {
            return new TransportStreamMuxer(output);
        }
        catch (InvalidDataException exception)
        {
            throw new RemuxExportException(RemuxExportError.UnsupportedTrack, exception.Message);
        }
    }

    private static void Mux(TransportStreamMuxer muxer, AVPacket* packet)
    {
        try
        {
            muxer.Write(packet);
        }
        catch (InvalidDataException exception)
        {
            throw new RemuxExportException(RemuxExportError.UnsupportedTrack, exception.Message);
        }
    }

    private static AVPacket* Convert(IVideoPacketConverter converter, AVPacket* packet)
    {
        try
        {
            return converter.Convert(packet);
        }
        catch (InvalidDataException exception)
        {
            throw new RemuxExportException(RemuxExportError.UnsupportedTrack, $"#{packet->stream_index}: {exception.Message}");
        }
    }

    /// <summary>裁剪 ASS 字幕前改写其中的动画时间；<paramref name="cut"/> 与 <paramref name="duration"/> 是起点去掉的秒数和裁剪前的时长。</summary>
    internal static void ClipAssEffects(AVPacket* packet, double cut, double duration)
    {
        if (AssEventTiming.Clip(new ReadOnlySpan<byte>(packet->data, packet->size),
                (long)Math.Round(cut * 1000), (long)Math.Round(duration * 1000)) is { } data)
            ReplaceData(packet, data);
    }

    internal static void RewriteAssReadOrder(AVPacket* packet, long order)
    {
        var data = new ReadOnlySpan<byte>(packet->data, packet->size);
        var comma = data.IndexOf((byte)',');
        if (comma <= 0) throw new RemuxExportException(RemuxExportError.UnsupportedTrack, "ASS ReadOrder");
        var prefix = Encoding.ASCII.GetBytes(order.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var replacement = new Packet();
        AVPacket* raw = replacement;
        FFmpegException.Check(FF.av_new_packet(raw, prefix.Length + data.Length - comma));
        FFmpegException.Check(FF.av_packet_copy_props(raw, packet));
        prefix.CopyTo(new Span<byte>(raw->data, prefix.Length));
        data[comma..].CopyTo(new Span<byte>(raw->data + prefix.Length, data.Length - comma));
        FF.av_packet_unref(packet);
        FF.av_packet_move_ref(packet, raw);
    }

    // DVD 的所有定位都回到锚点（见 DvdExportAnchor），锚点同时覆盖字幕的回看范围。
    private static FormatContext OpenInput(RemuxExportSegment segment, CancellationToken token, double? dvdAnchor = null)
    {
        if (segment.Settings.Disc is { } disc)
            return InterruptibleInputFormatContext.Open(disc, () => token.IsCancellationRequested,
                disc.Kind == DiscKind.Dvd ? dvdAnchor ?? DvdExportAnchor.For(segment.StartSeconds) : null);
        var input = InterruptibleInputFormatContext.Open(segment.SourcePath, () => token.IsCancellationRequested);
        input.RequireContinuousTimestamps();
        return input;
    }

    /// <summary>来源文件的大小与修改时间；光盘目录记录其中的光盘文件，镜像与普通文件记录文件本身。</summary>
    internal static SourceStamp[] CaptureSource(string path, DiscInput? disc)
    {
        var files = disc is not null && Directory.Exists(path)
            ? Directory.EnumerateFiles(Path.Combine(path, disc.Kind == DiscKind.Dvd ? "VIDEO_TS" : "BDMV"), "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
            }).Where(file => Path.GetExtension(file).ToLowerInvariant() is
                ".ifo" or ".bup" or ".vob" or ".bdmv" or ".mpls" or ".clpi" or ".m2ts" or ".ssif")
            : [path];
        return files.OrderBy(file => file, StringComparer.Ordinal).Select(CaptureSourceFile).ToArray();
    }

    internal static SourceStamp CaptureSourceFile(string path)
    {
        path = Path.GetFullPath(path);
        MediaFileAccessHost.Current.DemandReadable(path);
        // 从句柄获取实际读取文件的属性，不使用符号链接本身的大小和修改时间。
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new SourceStamp(path, RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle));
    }

    private static void EnsureUnchanged(PreparedSegment item)
    {
        if (!item.Source.SequenceEqual(CaptureSource(item.Segment.SourcePath, item.Segment.Settings.Disc)))
            throw new RemuxExportException(RemuxExportError.SourceChanged, item.Segment.SourcePath);
    }

    private static double Seconds(long value, AVRational timeBase) => MediaTime.Seconds(value, timeBase);
    private static long Ticks(double seconds, AVRational timeBase) => checked((long)Math.Round(seconds * timeBase.den / timeBase.num));
}
