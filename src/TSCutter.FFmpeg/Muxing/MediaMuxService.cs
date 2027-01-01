using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Transcoding;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Muxing;

/// <summary>多输入混流；音视频复制或按轨道设置重新编码，必要时转换文字字幕，以有界的待写包按解码时间交错输出。</summary>
public sealed unsafe partial class MediaMuxService(IMediaFileAccess? fileAccess = null)
{
    public static IReadOnlyList<string> Containers { get; } = ["mkv", "mp4", "ts", "m2ts"];
    private static readonly AVRational Microseconds = new() { num = 1, den = FF.AV_TIME_BASE };
    // 视频编码器预读几十到上百个画面才给出第一个包，其他轨道的包须等待这么久才能按时间交错。
    private const int EncoderDelaySeconds = 20;

    public Task<MediaMuxSource> ProbeAsync(string path, CancellationToken token = default) =>
        Task.Run(() => Probe(path, token), token);

    /// <summary>已确认 TS 的摘要探测：沿用原流索引，跳过已知加扰 PID 的参数分析。</summary>
    internal Task<MediaMuxSource> ProbeAsync(string path, TsProbeEvidence evidence, CancellationToken token) =>
        Task.Run(() => Probe(path, token, evidence), token);

    public Task<MediaMuxResult> ExportAsync(MediaMuxRequest request, IProgress<MediaMuxProgress>? progress = null,
        CancellationToken token = default) =>
        Task.Run(() => ExportWithSoftwareFallback(request,
            attempt => Export(attempt, progress, fileAccess ?? MediaFileAccessHost.Current, token)), token);

    /// <summary>自动选择的显卡编码中途失败时，改用软件编码从头再来；明确指定了显卡时不替换。</summary>
    internal static MediaMuxResult ExportWithSoftwareFallback(MediaMuxRequest request, Func<MediaMuxRequest, MediaMuxResult> export)
    {
        try
        {
            return export(request);
        }
        catch (TranscodeException exception) when (exception.Code == TranscodeError.HardwareEncoderFailed &&
            request.Tracks.Any(track => track.Transcode is VideoTranscodeSettings { Encoder: TranscodeVideoEncoder.Automatic }))
        {
            var tracks = request.Tracks.Select(track => track.Transcode is VideoTranscodeSettings { Encoder: TranscodeVideoEncoder.Automatic } video
                ? track with { Transcode = video with { Encoder = TranscodeVideoEncoder.Software } } : track).ToArray();
            return export(request with { Tracks = tracks }) with { HardwareEncoderFailure = exception.Message };
        }
    }

    /// <summary>
    /// 把顺序写出的剪辑 TS 封装为 <paramref name="container"/>。<paramref name="excludedPids"/> 是不输出的源 TS PID：
    /// 剪辑写出器保留源 PID，这些轨道不参与参数探测、配置恢复与容器检查，输出与先删去它们再封装相同。
    /// <paramref name="replacedPids"/> 是被重建的音轨取代的源 PID，内容与源文件不同，不从源文件补全参数。
    /// <paramref name="subtitles"/> 补写各片段起点正在显示的 PGS 字幕，不需要时为 null。
    /// </summary>
    internal Task<MediaMuxResult> ExportTransportAsync(string sourcePath, string outputPath, string container, Stream transport,
        IProgress<MediaMuxProgress>? progress, CancellationToken token, IReadOnlyCollection<int>? excludedPids = null,
        Func<Stream>? reopenClip = null, IReadOnlyList<int>? replacedPids = null,
        IReadOnlyDictionary<int, string>? audioLanguages = null, ClipRemuxLinks? links = null) =>
        Task.Run(() => ExportTransport(sourcePath, outputPath, container, transport, progress, token, excludedPids, reopenClip,
                replacedPids, audioLanguages, links),
            token);

    private MediaMuxResult ExportTransport(string sourcePath, string outputPath, string container, Stream transport,
        IProgress<MediaMuxProgress>? progress, CancellationToken token, IReadOnlyCollection<int>? excludedPids,
        Func<Stream>? reopenClip, IReadOnlyList<int>? replacedPids,
        IReadOnlyDictionary<int, string>? audioLanguages, ClipRemuxLinks? links)
    {
        excludedPids ??= [];
        var stamp = new FileInfo(sourcePath);
        var size = stamp.Length;
        var modified = stamp.LastWriteTimeUtc;
        using var input = TransportStreamInput.Open(transport, token);
        // 剪辑流只能顺序读取，是否需要补标关键帧由来源决定。
        input.UseUnmarkedKeyFrames(H264UnmarkedKeyFrames.Find(sourcePath, token));
        if (excludedPids.Count > 0)
        {
            // 排除的轨道不探测参数，与删去它们的剪辑 TS 一样只分析保留的轨道。
            AVFormatContext* context = input;
            for (var index = 0; index < context->nb_streams; index++)
                if (excludedPids.Contains(context->streams[index]->id))
                    context->streams[index]->discard = AVDiscard.AVDISCARD_ALL;
        }
        links?.FlacTracks.Declare(input);
        try
        {
            input.LoadStreamInfo();
        }
        finally
        {
            input.CheckReadFailure();
        }
        links?.FlacTracks.Identify(input, complete: false);
        // 剪辑流不能定位，探测范围之后才有数据的私有数据流到源文件中识别是不是音频。
        var kept = input.Streams.Where(stream => !excludedPids.Contains(stream.Id)).ToArray();
        var identified = LateAudioParameters.IdentifyFromSamples(input, kept.Select(stream => stream.Index), sourcePath, token);
        // 探测范围之后才有数据的音轨从另一份剪辑流取得参数；整个剪辑中都没有数据的音轨不输出。
        var emptyPids = new HashSet<int>();
        if (reopenClip is null)
            LateAudioParameters.CompleteFromSamples(input, identified, sourcePath, token);
        else
        {
            var empty = LateAudioParameters.Complete(input, kept.Select(stream => stream.Index), reopenClip, token);
            emptyPids.UnionWith(kept.Where(stream => empty.Contains(stream.Index)).Select(stream => stream.Id));
            links?.FlacTracks.Identify(input, complete: true);
            // 音轨在剪辑边界处可能只有不完整的一帧，参数从来源的其他位置取得。
            LateAudioParameters.CompleteFromSamples(input, kept.Where(stream => !empty.Contains(stream.Index) &&
                    replacedPids?.Contains(stream.Id) != true).Select(stream => stream.Index), sourcePath, token);
        }
        var source = DescribeSource(sourcePath, size, modified, input);
        var tracks = MediaMuxDefaults.WholeFile(source, emptyPids.Count == 0 ? excludedPids : [.. excludedPids, .. emptyPids]);
        if (audioLanguages is { Count: > 0 })
            tracks = tracks.Select(track => track.Stream.Pid is { } pid && audioLanguages.TryGetValue(pid, out var language)
                ? track with { Language = language } : track).ToArray();
        var request = new MediaMuxRequest(outputPath, container, tracks, CopyOnly: true);
        var result = Export(request, progress, fileAccess ?? MediaFileAccessHost.Current, token, input, reopenClip, excludedPids,
            links);
        return result with
        {
            TracksExcluded = result.TracksExcluded ||
                             source.AllStreams.Any(stream => MediaMuxDefaults.IsExcluded(stream, excludedPids))
        };
    }

    private static MediaMuxSource Probe(string path, CancellationToken token, TsProbeEvidence? evidence = null)
    {
        path = Path.GetFullPath(path);
        var stamp = new FileInfo(path);
        var size = stamp.Length;
        var modified = stamp.LastWriteTimeUtc;
        var deadline = new MediaReadDeadline(TimeSpan.FromSeconds(30), token);
        try
        {
            using var input = MediaInputFile.Open(path, () => deadline.ShouldInterrupt,
                evidence?.Summary.Layout.SyncOffset ?? -1);
            if (evidence is { ScrambledPids.Count: > 0 })
            {
                AVFormatContext* context = input;
                for (var index = 0; index < context->nb_streams; index++)
                    if (evidence.ScrambledPids.Contains(context->streams[index]->id))
                        context->streams[index]->discard = AVDiscard.AVDISCARD_ALL;
                context->max_analyze_duration = 1_000_000;
                context->probesize = Math.Min(context->probesize, TsScramblingDetector.MaximumProbeBytes);
                FF.av_opt_set_int(context, "skip_estimate_duration_from_pts", 1, 0);
            }
            input.LoadStreamInfo();
            deadline.ThrowIfInterrupted();
            var source = DescribeSource(path, size, modified, input);
            EnsureUnchanged(source);
            return source;
        }
        catch (FFmpegException) when (deadline.ShouldInterrupt)
        {
            deadline.ThrowIfInterrupted();
            throw;
        }
    }

    private static MediaMuxSource DescribeSource(string path, long size, DateTime modified, FormatContext input)
    {
        var streams = new List<MediaMuxStream>();
        var allStreams = new List<MediaMuxStream>();
        foreach (var stream in input.Streams)
        {
            var codec = stream.Codecpar;
            if (codec is null)
                continue;
            AVStream* raw = stream;
            stream.Metadata.TryGetValue("language", out var language);
            stream.Metadata.TryGetValue("title", out var title);
            if (title.Length == 0)
                stream.Metadata.TryGetValue("name", out title);
            var parameters = codec.CodecType switch
            {
                AVMediaType.AVMEDIA_TYPE_VIDEO => $"{raw->codecpar->width} × {raw->codecpar->height}",
                AVMediaType.AVMEDIA_TYPE_AUDIO => $"{raw->codecpar->sample_rate} Hz · {raw->codecpar->ch_layout.nb_channels} ch",
                _ => ""
            };
            var conversions = new Dictionary<string, AVCodecID>();
            var containers = new List<string>();
            foreach (var container in Containers)
            {
                if (Supports(container, raw))
                    containers.Add(container);
                else if (SubtitleTarget(container, raw) is { } target)
                {
                    conversions.Add(container, target);
                    if (CanConvert(raw->codecpar->codec_id, target))
                        containers.Add(container);
                }
            }
            var item = new MediaMuxStream(stream.Index, codec.CodecType, codec.CodecId, codec.CodecName,
                parameters, language, title, raw->disposition, containers)
            {
                SubtitleConversions = conversions,
                Programs = Programs(input, stream.Index),
                Channels = codec.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO ? raw->codecpar->ch_layout.nb_channels : 0,
                Video = codec.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO && !CoverArt.Is(raw) ? VideoFormat(raw->codecpar) : null,
                Pid = input.InputFormat?.Name == "mpegts" && stream.Id is >= 0 and <= 0x1FFE ? stream.Id : null
            };
            allStreams.Add(item);
            if (codec.CodecType is AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO or
                AVMediaType.AVMEDIA_TYPE_SUBTITLE or AVMediaType.AVMEDIA_TYPE_ATTACHMENT)
                streams.Add(item);
        }
        var label = FormatLabel(input.InputFormat?.Name);
        return new(path, size, modified, label, Math.Max(0, input.Duration / 1_000_000d), streams) { AllStreams = allStreams };
    }

    private static IReadOnlyList<int> Programs(AVFormatContext* input, int index)
    {
        var programs = new List<int>();
        for (var i = 0; i < input->nb_programs; i++)
        {
            var program = input->programs[i];
            if (new ReadOnlySpan<uint>(program->stream_index, (int)program->nb_stream_indexes).Contains((uint)index))
                programs.Add(program->id);
        }
        return programs;
    }

    private static MediaMuxVideoFormat VideoFormat(AVCodecParameters* parameters)
    {
        var descriptor = FF.av_pix_fmt_desc_get((AVPixelFormat)parameters->format);
        var dolbyVision = FrameAccurateVideoEncoder.DolbyVisionConfiguration(parameters);
        var needsDolbyVision = dolbyVision is { Compatibility: 0, EnhancementLayer: false };
        return new(parameters->width, parameters->height,
            parameters->field_order is not (AVFieldOrder.AV_FIELD_UNKNOWN or AVFieldOrder.AV_FIELD_PROGRESSIVE),
            descriptor == null ? 8 : descriptor->comp[0].depth, VideoTranscodeEncoder.IsHdr(parameters->color_trc) || needsDolbyVision,
            dolbyVision?.Profile, needsDolbyVision);
    }

    /// <summary>把 FFmpeg 解复用器名称换成显示用的容器名，例如 mpegts 显示为 MPEG-TS。</summary>
    public static string FormatLabel(string? demuxer)
    {
        var format = demuxer ?? "";
        var names = format.Split(',');
        return names.Contains("mov") ? "MP4 / MOV" : names.Contains("matroska") ? "Matroska" :
            format == "mpegts" ? "MPEG-TS" : format.ToUpperInvariant();
    }

    private static bool Supports(string container, AVStream* stream)
    {
        if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_ATTACHMENT)
            return container == "mkv";
        if (CoverArt.Is(stream))
            return CoverArt.Supports(container, stream->codecpar->codec_id);
        // 蓝光模式只能自动分配 PGS／TextST 字幕 PID，DVB 等字幕不能沿用普通 TS 的判断。
        if (container == "m2ts" && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_SUBTITLE &&
            stream->codecpar->codec_id is not (AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE or AVCodecID.AV_CODEC_ID_HDMV_TEXT_SUBTITLE))
            return false;
        return container == "ts" ? TransportStreamMuxer.Supports(stream->codecpar) : SupportsCodec(container, stream->codecpar->codec_id);
    }

    /// <summary>不经转码即可保留该轨道的换封装容器（见 <see cref="TsExportContainers"/>）；数据轨与未识别的编码为空。</summary>
    internal static IReadOnlyList<string> DescribeCopyContainers(MediaStream stream)
    {
        AVStream* raw = stream;
        if (raw->codecpar->codec_id == AVCodecID.AV_CODEC_ID_NONE || raw->codecpar->codec_type is not
                (AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO or AVMediaType.AVMEDIA_TYPE_SUBTITLE))
            return [];
        return TsExportContainers.All.Where(container => Supports(container, raw)).ToArray();
    }

    /// <summary>该容器能否原样保留这种编码；具体轨道的编码配置另由 <see cref="Supports"/> 检查。</summary>
    internal static bool SupportsCodec(string container, AVCodecID codec)
    {
        if (container == "ts")
            return TransportStreamMuxer.Supports(codec);
        var format = FF.av_guess_format(RemuxExportService.FormatName(container), null!, null!);
        if (format == null)
            throw FFmpegException.FromErrorCode(FF.AVERROR_INVALIDDATA);
        // 使用正常兼容级别，避免 Matroska 的非标准 VFW/ACM 回退误报支持未知编码。
        var support = FF.avformat_query_codec(format, codec, 0);
        // MPEG-TS 没有完整的 query_codec 回调，负值表示未知，不能误判为拒绝 H.264 等标准轨道。
        if (support >= 0 || container != "m2ts")
            return support > 0;
        return codec is AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC or
                AVCodecID.AV_CODEC_ID_MPEG1VIDEO or AVCodecID.AV_CODEC_ID_MPEG2VIDEO or AVCodecID.AV_CODEC_ID_MPEG4 or
                AVCodecID.AV_CODEC_ID_VC1 or AVCodecID.AV_CODEC_ID_CAVS or AVCodecID.AV_CODEC_ID_AVS2 or AVCodecID.AV_CODEC_ID_AVS3 or
                AVCodecID.AV_CODEC_ID_AAC or AVCodecID.AV_CODEC_ID_AAC_LATM or AVCodecID.AV_CODEC_ID_MP1 or
                AVCodecID.AV_CODEC_ID_MP2 or AVCodecID.AV_CODEC_ID_MP3 or AVCodecID.AV_CODEC_ID_AC3 or
                AVCodecID.AV_CODEC_ID_EAC3 or AVCodecID.AV_CODEC_ID_DTS or AVCodecID.AV_CODEC_ID_TRUEHD or
                AVCodecID.AV_CODEC_ID_PCM_BLURAY or AVCodecID.AV_CODEC_ID_OPUS or
                AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE or AVCodecID.AV_CODEC_ID_HDMV_TEXT_SUBTITLE;
    }

    private static AVCodecID? SubtitleTarget(string container, AVStream* stream)
    {
        if (stream->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_SUBTITLE)
            return null;
        var descriptor = FF.avcodec_descriptor_get(stream->codecpar->codec_id);
        // 只进行文字字幕之间的转换；图形字幕需要渲染或 OCR，不能直接转成文字。
        if (descriptor == null || (descriptor->props & FF.CodecPropTextSubtitle) == 0)
            return null;
        return container switch
        {
            "mp4" => AVCodecID.AV_CODEC_ID_MOV_TEXT,
            "mkv" => AVCodecID.AV_CODEC_ID_SUBRIP,
            _ => null
        };
    }

    private static bool CanConvert(AVCodecID source, AVCodecID target) =>
        FF.avcodec_find_decoder(source) != null && FF.avcodec_find_encoder(target) != null;

    public static void Validate(MediaMuxRequest request)
    {
        if (!Containers.Contains(request.Container) || request.Tracks.Count is 0 or > 256 ||
            string.IsNullOrWhiteSpace(request.OutputPath) ||
            RemuxContainers.OfFile(request.OutputPath) != request.Container)
            throw new MediaMuxException(MediaMuxError.InvalidRequest);
        var selectedStreams = new Dictionary<string, HashSet<int>>(MediaFileUtil.PathComparer);
        foreach (var track in request.Tracks)
        {
            var sourcePath = MediaFileUtil.CanonicalPath(track.Source.Path);
            if (!selectedStreams.TryGetValue(sourcePath, out var indices))
                selectedStreams.Add(sourcePath, indices = []);
            if (!indices.Add(track.Stream.Index))
                throw new MediaMuxException(MediaMuxError.InvalidRequest);
            if (MediaFileUtil.ConflictsWithSource(request.OutputPath, track.Source.Path))
                throw new MediaMuxException(MediaMuxError.SameFile, track.Source.Path);
            if (track.Stream.Index < 0 ||
                Math.Abs(track.OffsetMilliseconds) > MediaMuxTrackSettings.MaximumOffsetMilliseconds ||
                MediaMuxTrackSettings.NormalizeLanguage(track.Language) != track.Language)
                throw new MediaMuxException(MediaMuxError.InvalidRequest);
            if (track.Transcode is { } transcode)
            {
                if (request.CopyOnly || !Matches(transcode, track.Stream))
                    throw new MediaMuxException(MediaMuxError.InvalidRequest);
                if (!SupportsTranscode(request.Container, transcode))
                    throw new MediaMuxException(MediaMuxError.UnsupportedTrack, $"{Path.GetFileName(track.Source.Path)} #{track.Stream.Index}: {request.Container}");
            }
            else if (!track.Stream.CanMuxTo(request.Container, request.CopyOnly))
                throw new MediaMuxException(MediaMuxError.UnsupportedTrack, $"{Path.GetFileName(track.Source.Path)} #{track.Stream.Index}: {track.Stream.Codec}");
            if (!MediaMuxTrackSettings.CanOffset(track.Stream, track.OffsetMilliseconds))
                throw new MediaMuxException(MediaMuxError.InvalidRequest);
        }
        if (request.Tracks.All(track => !track.Stream.IsTimed))
            throw new MediaMuxException(MediaMuxError.NoPackets);
        if (selectedStreams.Count > 32)
            throw new MediaMuxException(MediaMuxError.InvalidRequest);
        if (request.UsesRanges)
            ValidateRanges(request);
    }

    private static bool Matches(TrackTranscodeSettings settings, MediaMuxStream stream) => stream.IsTimed && settings switch
    {
        VideoTranscodeSettings => stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO,
        AudioTranscodeSettings => stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO,
        _ => false
    };

    /// <summary>转码后的编码能否写入该容器；蓝光 M2TS 对码流另有要求，不作为转码的输出格式。</summary>
    public static bool SupportsTranscode(string container, TrackTranscodeSettings settings)
    {
        var codec = settings switch
        {
            VideoTranscodeSettings video => video.CodecId,
            AudioTranscodeSettings audio => audio.CodecId,
            _ => AVCodecID.AV_CODEC_ID_NONE
        };
        return codec != AVCodecID.AV_CODEC_ID_NONE && container switch
        {
            "ts" => TransportStreamMuxer.Supports(codec),
            "m2ts" => false,
            _ => SupportsCodec(container, codec)
        };
    }

    private static void EnsureUnchanged(MediaMuxSource source, bool allowAppend = false)
    {
        var file = new FileInfo(source.Path);
        if (!file.Exists || file.Length < source.Size ||
            (!allowAppend || file.Length == source.Size) && (file.Length != source.Size || file.LastWriteTimeUtc != source.Modified))
            throw new MediaMuxException(MediaMuxError.SourceChanged, source.Path);
    }

    private static MediaMuxResult Export(MediaMuxRequest request, IProgress<MediaMuxProgress>? progress,
        IMediaFileAccess fileAccess, CancellationToken token, TransportStreamInput? transport = null, Func<Stream>? reopenClip = null,
        IReadOnlyCollection<int>? excludedPids = null, ClipRemuxLinks? links = null)
    {
        var (joins, subtitles) = (links?.Joins, links?.Subtitles);
        Validate(request);
        token.ThrowIfCancellationRequested();
        using var logs = new FFmpegLogCapture();
        var configurationRecovered = false;
        var operation = MediaMuxOperation.OpenInput;
        var context = "";
        var cursors = new Dictionary<string, InputCursor>(MediaFileUtil.PathComparer);
        var transcodes = request.Tracks.Any(track => track.Transcode is not null);
        AVFormatContext* output = null;
        // 普通 TS 由 TSCutter 封装，见 TransportStreamMuxer；其余格式使用 FFmpeg 的封装器。
        TransportStreamMuxer? muxer = null;
        AVIOInterruptCB_callback interrupt = _ => token.IsCancellationRequested ? 1 : 0;
        fileAccess.DemandOutput(request.OutputPath);
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!, $".tscutter-mux-{Guid.NewGuid():N}.tmp");
        using var record = TemporaryOutputLog.Record(temporary);
        var temporaryOwned = false;
        try
        {
            foreach (var group in request.Tracks.GroupBy(track => MediaFileUtil.CanonicalPath(track.Source.Path), MediaFileUtil.PathComparer))
            {
                var source = group.First().Source;
                EnsureUnchanged(source, allowAppend: transport is not null);
                context = source.Name;
                logs.Clear();
                operation = MediaMuxOperation.OpenInput;
                var cursor = new InputCursor(source, token, transport, excludedPids ?? []);
                cursors.Add(group.Key, cursor);
                cursor.Open();
                if (transport is null)
                    cursor.CompleteAudioParameters(group.Select(track => track.Stream.Index),
                        required: request.Container != "ts" || group.Any(track => track.Transcode is AudioTranscodeSettings));
                if (request.Container == "mp4")
                {
                    operation = MediaMuxOperation.PrepareTracks;
                    var indices = group.Where(track => track.Transcode is null).Select(track => track.Stream.Index).ToArray();
                    if (indices.Any(index => index < 0 || index >= cursor.Input.Streams.Count))
                        throw new MediaMuxException(MediaMuxError.SourceChanged, source.Path);
                    static MediaMuxException Unsupported(int index) =>
                        new(MediaMuxError.UnsupportedTrack, $"#{index}: AV3A");
                    var recovered = transport is null
                        ? Av3aConfiguration.Recover(cursor.Input, indices, token, Unsupported)
                        : Av3aConfiguration.RecoverTransport(transport, indices, token, Unsupported, reopenClip);
                    configurationRecovered |= recovered;
                    if (recovered && transport is null)
                    {
                        // 配置预读会移动输入位置，混流从容器的时间轴起点重新读取所有选中轨道。
                        AVFormatContext* raw = cursor.Input;
                        cursor.Input.SeekFrame(raw->start_time == FF.AV_NOPTS_VALUE ? 0 : raw->start_time, -1);
                    }
                }
            }
            logs.Clear();
            operation = MediaMuxOperation.CreateOutput;
            context = "";
            FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null, RemuxExportService.FormatName(request.Container), temporary));
            if (output == null)
                throw new OutOfMemoryException();
            output->interrupt_callback = new AVIOInterruptCB { callback = interrupt };
            output->strict_std_compliance = -1;
            output->max_interleave_delta = (transcodes ? EncoderDelaySeconds : 1L) * FF.AV_TIME_BASE;
            // 与 FFmpeg -itsoffset 一样只移动所选轨道，负时间戳由封装器按默认规则处理。
            output->avoid_negative_ts = -1;
            var outputIndex = 0;
            operation = MediaMuxOperation.OpenInput;
            var ranges = LocateRanges(request, token);
            // 没有任何数据的音轨缺少采样率，FFmpeg 的封装器不接受，因此不输出；自己的 TS 封装不需要采样率，仍保留声明。
            var tracks = request.Tracks.Where(track =>
                !cursors[MediaFileUtil.CanonicalPath(track.Source.Path)].EmptyAudio.Contains(track.Stream.Index)).ToArray();
            if (tracks.All(track => !track.Stream.IsTimed))
                throw new MediaMuxException(MediaMuxError.NoPackets);
            foreach (var track in tracks)
            {
                logs.Clear();
                operation = MediaMuxOperation.PrepareTracks;
                context = $"{track.Source.Name} #{track.Stream.Index} · {track.Stream.Codec}";
                var cursor = cursors[MediaFileUtil.CanonicalPath(track.Source.Path)];
                AVFormatContext* input = cursor.Input;
                if (track.Stream.Index >= input->nb_streams)
                    throw new MediaMuxException(MediaMuxError.SourceChanged, track.Source.Path);
                var source = input->streams[track.Stream.Index];
                var canCopy = Supports(request.Container, source);
                var conversion = canCopy ? null : SubtitleTarget(request.Container, source);
                if (!cursor.MatchesCodec(track.Stream) || !canCopy && request.CopyOnly ||
                    !canCopy && track.Transcode is null && (conversion is null || !CanConvert(source->codecpar->codec_id, conversion.Value)))
                    throw new MediaMuxException(MediaMuxError.UnsupportedTrack, track.Stream.Codec);
                var stream = FF.avformat_new_stream(output, null);
                if (stream == null)
                    throw new OutOfMemoryException();
                // 按段读取时，各包的时间已经换算到输出的时间轴。
                var shift = ranges is not null ? 0 : track.OffsetMilliseconds / 1000m - (decimal)cursor.Origin;
                var state = new OutputTrack(track, outputIndex++, (double)shift);
                cursor.Tracks.Add(track.Stream.Index, state);
                if (track.Transcode is VideoTranscodeSettings video)
                    state.Transcoder = new VideoTranscoder(track.Source.Path, source, video, request.Container, token,
                        settings => AnalyzeFirstPass(track, settings, request, ranges, progress, token), plan: ranges);
                else if (track.Transcode is AudioTranscodeSettings audio)
                    state.Transcoder = new AudioTranscoder(source, audio);
                else if (conversion is { } target)
                    state.Subtitle = new MediaMuxSubtitleTranscoder(source, stream, target);
                else
                    FFmpegException.Check(FF.avcodec_parameters_copy(stream->codecpar, source->codecpar));
                if (state.Transcoder is null)
                    stream->codecpar->codec_tag = RemuxCodecTag.Select(request.Container, source->codecpar);
                if (state.Transcoder is not null)
                    state.Transcoder.Describe(stream, request.Container);
                else if (request.Container == "mp4" && source->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HEVC && !track.Stream.IsCover)
                {
                    state.Converter = HevcMp4PacketConverter.Create(stream->codecpar);
                    // 参数集只在码流中：按文件开头关键帧中的参数集补全配置记录，改标 hvc1／dvh1。
                    if (state.Converter is null && transport is null &&
                        HevcInBandConfiguration.TryFill(stream->codecpar, [(track.Source.Path, track.Stream.Index, null)], token))
                        stream->codecpar->codec_tag = RemuxCodecTag.Select(request.Container, stream->codecpar);
                }
                else if (request.Container == "ts" && source->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO &&
                         KeepsHeadersOutOfPackets(cursor.Input))
                    state.Converter = TsVideoPacketConverter.Create(stream->codecpar);
                if (state.Transcoder is null)
                {
                    if (state.Subtitle is null)
                        stream->time_base = source->time_base;
                    stream->avg_frame_rate = source->avg_frame_rate;
                    stream->sample_aspect_ratio = source->sample_aspect_ratio;
                }
                stream->disposition = (source->disposition & ~(1 | 64)) | (track.Default ? 1 : 0) | (track.Forced ? 64 : 0);
                FFmpegException.Check(FF.av_dict_copy(&stream->metadata, source->metadata, 0));
                FFmpegException.Check(FF.av_dict_set(&stream->metadata, "language", track.Language.Length == 0 ? null! : track.Language, 0));
                FFmpegException.Check(FF.av_dict_set(&stream->metadata, "title", track.Title.Length == 0 ? null! : track.Title, 0));
                // 旧容器的统计和轨道名称不能覆盖新的时长及名称。
                RemuxExportService.RemoveDurationTags(&stream->metadata);
                foreach (var key in new[] { "language_ietf", "language-ietf", "name" })
                    FFmpegException.Check(FF.av_dict_set(&stream->metadata, key, null!, 0));
                if (track.Stream.IsCover)
                    CoverArt.Configure(request.Container, stream, source);
            }
            var shortestEnd = double.PositiveInfinity;
            if (request.Shortest)
            {
                operation = MediaMuxOperation.OpenInput;
                var inputs = cursors.Values.Select(cursor =>
                    (Cursor: cursor, Tracks: cursor.Tracks.Values.Select(state => state.Track).ToArray())).ToArray();
                // 先汇总全部输入的已知终点，缺时长的输入即使排在前面，也能利用此上限提前结束预读。
                foreach (var input in inputs)
                    shortestEnd = Math.Min(shortestEnd, MediaMuxShortest.FindKnownEnd(input.Cursor.Input,
                        input.Tracks, input.Cursor.Origin, request.ShortestIncludesSubtitles));
                foreach (var input in inputs)
                {
                    context = input.Cursor.Source.Name;
                    shortestEnd = Math.Min(shortestEnd, MediaMuxShortest.FindEnd(input.Cursor.Input,
                        input.Tracks, input.Cursor.Origin, request.ShortestIncludesSubtitles, shortestEnd, token));
                }
                if (shortestEnd <= 0 && request.Container == "mp4")
                    throw new MediaMuxException(MediaMuxError.NoPackets);
            }
            logs.Clear();
            operation = MediaMuxOperation.OpenInput;
            foreach (var cursor in cursors.Values)
            {
                context = cursor.Source.Name;
                logs.Clear();
                if (ranges is not null)
                    cursor.UseRanges(ranges, readsSubtitles: true);
                cursor.Initialize();
                cursor.Advance();
            }
            logs.Clear();
            operation = MediaMuxOperation.CreateOutput;
            context = "";
            token.ThrowIfCancellationRequested();
            fileAccess.BeginMediaOutput(request.OutputPath, request.Tracks.Select(track => track.Source.Path));
            using (fileAccess.OpenOutput(temporary, FileMode.CreateNew))
                temporaryOwned = true;
            FFmpegException.Check(FF.avio_open2(&output->pb, temporary, 2, &output->interrupt_callback, null));
            AVDictionary* options = null;
            try
            {
                if (request.Container == "mp4")
                {
                    FFmpegException.Check(FF.av_dict_set(&options, "use_editlist", "1", 0));
                    RemuxExportService.KeepMillisecondTimescale(output, &options);
                    if (request.FastStart)
                        FFmpegException.Check(FF.av_dict_set(&options, "movflags", "+faststart", 0));
                }
                if (request.Container == "m2ts")
                {
                    FFmpegException.Check(FF.av_dict_set(&options, "mpegts_m2ts_mode", "1", 0));
                    FFmpegException.Check(FF.av_dict_set(&options, "mpegts_copyts", "1", 0));
                }
                logs.Clear();
                operation = MediaMuxOperation.WriteHeader;
                if (request.Container == "ts")
                    muxer = new TransportStreamMuxer(output, InterleaveAllowance(cursors.Values) +
                        (transcodes ? EncoderDelaySeconds * 90_000L : 0));
                else
                    FFmpegException.Check(FF.avformat_write_header(output, &options));
            }
            finally { FF.av_dict_free(&options); }
            using var writer = new H264FieldPairWriter(output, request.Container);
            long packets = 0;
            var strictTimestamps = (output->oformat->flags & ffmpeg.AVFMT_TS_NONSTRICT) == 0;
            progress?.Report(new(0, 0, 0));
            token.ThrowIfCancellationRequested();
            foreach (var state in cursors.Values.SelectMany(cursor => cursor.Tracks.Values))
            {
                var timeBase = output->streams[state.OutputIndex]->time_base;
                state.DeltaTicks = Rescale((long)Math.Round(state.Shift * FF.AV_TIME_BASE), Microseconds, timeBase);
                if (double.IsFinite(shortestEnd))
                    state.EndTicks = Rescale(checked((long)Math.Round(shortestEnd * FF.AV_TIME_BASE)), Microseconds, timeBase);
                state.Transcoder?.Start(timeBase, state.DeltaTicks, encoded => Write(state, encoded));
            }
            logs.Clear();
            operation = MediaMuxOperation.WritePackets;
            foreach (var cursor in cursors.Values)
            foreach (var state in cursor.Tracks.Values.Where(item => item.Track.Stream.IsCover))
            {
                context = state.Label;
                AVFormatContext* input = cursor.Input;
                CoverArt.Write(request.Container, output, state.OutputIndex, input->streams[state.Track.Stream.Index]);
            }
            var timer = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            long bytes = 0;
            var duration = cursors.Values.SelectMany(cursor => cursor.Tracks.Values.Where(state => state.Track.Stream.IsTimed).Select(state =>
                cursor.Source.Duration + state.Shift + cursor.Origin)).DefaultIfEmpty(0).Max();
            duration = Math.Min(duration, shortestEnd);
            var lastVideoPts = 0L;
            // 字幕随画面的进度写入；作为依据的视频不在输出中时照常复制字幕。
            if (subtitles is not null && !cursors.Values.Any(item => item.Tracks.Values.Any(track => track.Track.Stream.Pid == subtitles.VideoPid)))
                subtitles = null;
            // 接缝只按一条视频轨计算，其他视频轨不一定能提前同样的时间。
            var videos = cursors.Values.SelectMany(item => item.Tracks.Values).Where(track =>
                track.Track.Stream is { Type: AVMediaType.AVMEDIA_TYPE_VIDEO, IsCover: false }).ToArray();
            if (videos.Length != 1)
                joins = null;
            joins?.VideoIndex = videos[0].Track.Stream.Index;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                InputCursor? cursor = null;
                foreach (var candidate in cursors.Values)
                {
                    if (candidate.HasPacket && (cursor is null || candidate.PacketTime < cursor.PacketTime))
                        cursor = candidate;
                }
                if (cursor is null)
                    break;
                if (cursor.AtRangeEnd)
                {
                    logs.Clear();
                    operation = MediaMuxOperation.WritePackets;
                    context = cursor.Source.Name;
                    cursor.CompleteRange();
                    operation = MediaMuxOperation.OpenInput;
                    cursor.Advance();
                    continue;
                }
                AVPacket* packet = cursor.Packet;
                var state = cursor.Tracks[packet->stream_index];
                var stream = output->streams[state.OutputIndex];
                // 补写的字幕按剪辑 TS 中的时间与画面对应，写出时再换算。
                var (transportPts, transportDts) = (packet->pts, packet->dts);
                var kept = joins?.Place(packet, cursor.Input, cursor.LookAhead()) != false;
                if (subtitles is not null)
                {
                    logs.Clear();
                    operation = MediaMuxOperation.WritePackets;
                    if (state.Track.Stream.Pid == subtitles.VideoPid)
                    {
                        lastVideoPts = transportPts;
                        context = state.Label;
                        packets += WriteSubtitles(output, cursor, subtitles.Advance(transportPts, transportDts), lastVideoPts, joins);
                    }
                    else if (state.Track.Stream.Pid is { } pid &&
                             subtitles.Read(pid, new ReadOnlySpan<byte>(packet->data, packet->size), transportPts))
                        kept = false;
                }
                if (!kept)
                {
                    cursor.Advance();
                    continue;
                }
                // 按 DTS 截止，保留截止点前 B 帧所需的前向参考包，不按重排后的 PTS 丢参考帧。
                if (state.EndTicks != long.MaxValue && packet->dts != FF.AV_NOPTS_VALUE &&
                    checked(Rescale(packet->dts, cursor.TimeBase, stream->time_base) + state.DeltaTicks) >= state.EndTicks)
                {
                    cursor.FinishTrack(state);
                    cursor.Advance();
                    continue;
                }
                var time = packet->pts == FF.AV_NOPTS_VALUE ? packet->dts : packet->pts;
                var seconds = time == FF.AV_NOPTS_VALUE ? cursor.PacketTime : Seconds(time, cursor.TimeBase) + state.Shift;
                var packetSize = packet->size;
                context = state.Label;
                if (state.Transcoder is { } transcoder)
                {
                    logs.Clear();
                    operation = MediaMuxOperation.WritePackets;
                    transcoder.Transcode(packet);
                }
                else if (state.Subtitle is { } subtitle)
                {
                    logs.Clear();
                    operation = MediaMuxOperation.ConvertSubtitle;
                    packets += subtitle.Write(packet, output, state.OutputIndex, state.DeltaTicks, state.EndTicks);
                }
                else
                {
                    logs.Clear();
                    operation = MediaMuxOperation.WritePackets;
                    packet->pts = Rescale(packet->pts, cursor.TimeBase, stream->time_base);
                    packet->dts = Rescale(packet->dts, cursor.TimeBase, stream->time_base);
                    packet->duration = Rescale(packet->duration, cursor.TimeBase, stream->time_base);
                    var delta = state.DeltaTicks;
                    if (packet->pts != FF.AV_NOPTS_VALUE)
                        packet->pts = checked(packet->pts + delta);
                    if (packet->dts != FF.AV_NOPTS_VALUE)
                        packet->dts = checked(packet->dts + delta);
                    if (state.Track.Stream.Type != AVMediaType.AVMEDIA_TYPE_SUBTITLE ||
                        TrimSubtitleToOutputRange(packet, request.Container == "mp4", state.EndTicks))
                        Write(state, packet);
                }
                bytes += packetSize;
                if (timer.Elapsed - lastReport > TimeSpan.FromMilliseconds(100))
                {
                    lastReport = timer.Elapsed;
                    // 时间戳中途跳变的录像算不准总时长，转码时按读到的位置计算进度。
                    var fraction = cursor.ReadFraction ?? (duration > 0 ? seconds / duration : 0);
                    progress?.Report(new(Math.Clamp(fraction * 100, 0, 99.9),
                        bytes, bytes / Math.Max(timer.Elapsed.TotalSeconds, 0.001)));
                }
                logs.Clear();
                operation = MediaMuxOperation.OpenInput;
                context = cursor.Source.Name;
                cursor.Advance();
            }
            foreach (var state in cursors.Values.SelectMany(cursor => cursor.Tracks.Values))
                if (state.Transcoder is { } transcoder)
                {
                    logs.Clear();
                    operation = MediaMuxOperation.WritePackets;
                    context = state.Label;
                    transcoder.Complete();
                }
            if (subtitles is not null)
                packets += WriteSubtitles(output, cursors.Values.Single(), subtitles.Complete(lastVideoPts), lastVideoPts, joins);
            writer.Flush();
            if (packets == 0)
                throw new MediaMuxException(MediaMuxError.NoPackets);
            token.ThrowIfCancellationRequested();
            logs.Clear();
            operation = MediaMuxOperation.FinalizeOutput;
            context = "";
            if (muxer is not null)
                muxer.Complete();
            else
                FFmpegException.Check(FF.av_write_trailer(output));
            FFmpegException.Check(FF.avio_closep(&output->pb));
            foreach (var cursor in cursors.Values)
                EnsureUnchanged(cursor.Source, allowAppend: transport is not null);
            token.ThrowIfCancellationRequested();
            fileAccess.PublishOutput(temporary, request.OutputPath, overwrite: false);
            temporaryOwned = false;
            progress?.Report(new(100, bytes, bytes / Math.Max(timer.Elapsed.TotalSeconds, 0.001)));
            var transcoders = cursors.Values.SelectMany(cursor => cursor.Tracks.Values).Select(state => state.Transcoder)
                .OfType<VideoTranscoder>().ToArray();
            return new MediaMuxResult(configurationRecovered, cursors.Values.Any(cursor => cursor.ExcludedStreamAppeared))
            {
                EncodedSeconds = transcoders.Select(transcoder => transcoder.EncodedSeconds).DefaultIfEmpty(0).Max(),
                VideoEncoder = transcoders.FirstOrDefault()?.Encoder
            };

            // 写出一个时间戳已换算为输出时基的包。
            void Write(OutputTrack state, AVPacket* packet)
            {
                // TS 音频的帧头跨两个 PES 时，解复用器把后一个 PES 的时间戳同时给了这一帧和下一帧。
                // MP4 等格式不接受相同的时间，后一帧延后一个单位，不影响之后的各帧。
                if (muxer is null && state.Track.Stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO && packet->dts == state.LastDts &&
                    packet->dts != FF.AV_NOPTS_VALUE && packet->pts == packet->dts && strictTimestamps)
                    packet->pts = ++packet->dts;
                if (packet->dts != FF.AV_NOPTS_VALUE && state.LastDts != FF.AV_NOPTS_VALUE && packet->dts < state.LastDts)
                {
                    // 转码耗时长，录像中少量重叠的数据不中止任务；重叠的部分只保留先到的。
                    if (!transcodes)
                        throw new MediaMuxException(MediaMuxError.NonMonotonicTimestamp, state.Label);
                    FF.av_packet_unref(packet);
                    return;
                }
                state.LastDts = packet->dts;
                packet->stream_index = state.OutputIndex;
                packet->pos = -1;
                var converted = state.Converter is { } converter ? converter.Convert(packet) : packet;
                if (muxer is not null)
                    muxer.Write(converted);
                else
                    writer.Write(converted);
                packets++;
            }
        }
        catch (FFmpegException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (FFmpegException exception)
        {
            throw new MediaMuxFailureException(operation, request.Container, context, logs.Messages, exception);
        }
        catch (InvalidDataException exception) when (muxer is not null)
        {
            // 轨道的码流没有 TS 要求的帧头或起始码。
            throw new MediaMuxException(MediaMuxError.UnsupportedTrack, $"{context} · {exception.Message}");
        }
        finally
        {
            if (output != null)
            {
                if (output->pb != null)
                    FF.avio_closep(&output->pb);
                FF.avformat_free_context(output);
            }
            foreach (var cursor in cursors.Values)
                cursor.Dispose();
            if (temporaryOwned)
                fileAccess.DiscardOutput(temporary);
            GC.KeepAlive(interrupt);
        }
    }

    /// <summary>
    /// 两遍编码的第一遍：按与正式输出相同的方式读取整个来源并编码，只留下统计。同一来源的其他轨道照常读取，时间跳变的处理因此一致。
    /// </summary>
    private static TwoPassStatistics AnalyzeFirstPass(MediaMuxTrack track, VideoTranscodeSettings settings, MediaMuxRequest request,
        MediaRangePlan? ranges, IProgress<MediaMuxProgress>? progress, CancellationToken token)
    {
        var statistics = new TwoPassStatistics(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!, settings.Codec);
        try
        {
            using var cursor = new InputCursor(track.Source, token, null, []);
            cursor.Open();
            foreach (var item in request.Tracks.Where(item => MediaFileUtil.PathComparer.Equals(
                         MediaFileUtil.CanonicalPath(item.Source.Path), MediaFileUtil.CanonicalPath(track.Source.Path))))
                cursor.Tracks.TryAdd(item.Stream.Index, new OutputTrack(item, 0, -cursor.Origin));
            var stream = ((AVFormatContext*)cursor.Input)->streams[track.Stream.Index];
            var transcoder = new VideoTranscoder(track.Source.Path, stream, settings, request.Container, token, firstPass: statistics, plan: ranges);
            cursor.Tracks[track.Stream.Index].Transcoder = transcoder;
            if (ranges is not null)
                cursor.UseRanges(ranges, readsSubtitles: false);
            cursor.Initialize();
            transcoder.Start(stream->time_base, 0, _ => { });
            var timer = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            long bytes = 0;
            progress?.Report(new(0, 0, 0, IsFirstPass: true));
            for (cursor.Advance(); cursor.HasPacket; cursor.Advance())
            {
                token.ThrowIfCancellationRequested();
                if (cursor.AtRangeEnd)
                {
                    cursor.CompleteRange();
                    continue;
                }
                AVPacket* packet = cursor.Packet;
                bytes += packet->size;
                if (packet->stream_index == track.Stream.Index)
                    transcoder.Transcode(packet);
                if (timer.Elapsed - lastReport <= TimeSpan.FromMilliseconds(100))
                    continue;
                lastReport = timer.Elapsed;
                var fraction = cursor.ReadFraction ?? (track.Source.Duration > 0 ? cursor.PacketTime / track.Source.Duration : 0);
                progress?.Report(new(Math.Clamp(fraction * 100, 0, 99.9), bytes, bytes / timer.Elapsed.TotalSeconds, IsFirstPass: true));
            }
            transcoder.Complete();
            // 关闭编码器，写出统计文件。
            transcoder.Dispose();
            statistics.Publish();
        }
        catch
        {
            statistics.Dispose();
            throw;
        }
        return statistics;
    }

    /// <summary>写入补写或暂存的 PGS 显示集合，其时间相对 <paramref name="videoPts"/> 给出（剪出的 TS 的时间基为 90 kHz）。</summary>
    private static int WriteSubtitles(AVFormatContext* output, InputCursor cursor, IReadOnlyList<PgsClipSubtitles.Output> sets,
        long videoPts, RemuxJoinAligner? joins)
    {
        var written = 0;
        foreach (var set in sets)
        {
            if (cursor.Tracks.Values.FirstOrDefault(item => item.Track.Stream.Pid == set.Pid) is not { } track)
                continue;
            using var packet = new Packet();
            AVPacket* raw = packet;
            FFmpegException.Check(FF.av_new_packet(raw, set.Data.Length));
            set.Data.CopyTo(new Span<byte>(raw->data, set.Data.Length));
            raw->pts = raw->dts = checked(track.DeltaTicks + Rescale(joins?.Map(videoPts + set.Offset) ?? videoPts + set.Offset, cursor.TimeBase,
                output->streams[track.OutputIndex]->time_base));
            if (track.LastDts != FF.AV_NOPTS_VALUE && raw->dts < track.LastDts)
                throw new MediaMuxException(MediaMuxError.NonMonotonicTimestamp, track.Label);
            track.LastDts = raw->dts;
            raw->stream_index = track.OutputIndex;
            raw->flags |= ffmpeg.AV_PKT_FLAG_KEY;
            FFmpegException.Check(FF.av_interleaved_write_frame(output, raw));
            written++;
        }
        return written;
    }

    /// <summary>来源容器把参数集、序列头存放在包之外，写入 TS 时须补进码流。TS 等来源的包中已有随内容变化的参数，不能再加开头的那一份。</summary>
    private static bool KeepsHeadersOutOfPackets(FormatContext input) =>
        input.InputFormat?.Name.Split(',').Any(name => name is "mov" or "matroska" or "avi" or "flv" or "asf") == true;

    /// <summary>
    /// 同一来源的各轨按文件中的顺序到达，偏移不同时与输出时间相差这么久（90 kHz）；最多计 60 秒，避免缓存过多数据。
    /// </summary>
    private static long InterleaveAllowance(IEnumerable<InputCursor> cursors) => (long)(90_000 * Math.Min(60, cursors
        .Select(cursor => cursor.Tracks.Values.Where(state => state.Track.Stream.IsTimed).Select(state => state.Shift).ToArray())
        .Where(shifts => shifts.Length > 0).Select(shifts => shifts.Max() - shifts.Min()).DefaultIfEmpty(0).Max()));

    private sealed class OutputTrack(MediaMuxTrack track, int outputIndex, double shift)
    {
        public MediaMuxTrack Track { get; } = track;
        public int OutputIndex { get; } = outputIndex;
        public double Shift { get; } = shift;
        public MediaMuxSubtitleTranscoder? Subtitle { get; set; }
        public IVideoPacketConverter? Converter { get; set; }
        public ITrackTranscoder? Transcoder { get; set; }
        public long DeltaTicks { get; set; }
        public long EndTicks { get; set; } = long.MaxValue;
        public bool Finished { get; set; }
        public long LastDts { get; set; } = FF.AV_NOPTS_VALUE;
        public long NextDts { get; set; } = FF.AV_NOPTS_VALUE;
        /// <summary>TS 音轨以残帧开头，正在修正首个 PES 中各帧的时间。</summary>
        public bool ShiftsFirstPes { get; set; }
        /// <summary>按段读取时，从来源时间到输出时间的平移，以来源时基计。</summary>
        public long RangeShift { get; set; }
        /// <summary>当前段在输出中的起止，以来源时基计；终点未知时为最大值。</summary>
        public long RangeStart { get; set; }
        public long RangeEnd { get; set; } = long.MaxValue;
        /// <summary>当前段还没有输出过带有解码配置的音频帧。</summary>
        public bool AwaitsConfiguration { get; set; }
        public string Label { get; } = $"{track.Source.Name} #{track.Stream.Index} · {track.Stream.Codec}";
    }

    /// <summary>
    /// 一个输入的读取位置。顺序读取的剪辑 TS（<paramref name="transport"/>）在探测之后才出现的音视频或字幕流，
    /// 源 PID 在 <paramref name="excludedPids"/> 中时跳过并记为已排除，否则视为输入已变化。
    /// </summary>
    private sealed partial class InputCursor(MediaMuxSource source, CancellationToken token, TransportStreamInput? transport,
        IReadOnlyCollection<int> excludedPids) : IDisposable
    {
        public MediaMuxSource Source { get; } = source;
        public FormatContext Input { get; private set; } = null!;
        public Dictionary<int, OutputTrack> Tracks { get; } = [];
        public Packet Packet { get; } = new();
        // 推算首个解码时间时向后多读的包，依次取用。
        private readonly Queue<Packet> ahead = [];
        public bool HasPacket { get; private set; }
        public double PacketTime { get; private set; }
        public AVRational TimeBase { get; private set; }
        public double Origin { get; private set; }
        /// <summary>转码 TS、FLV 时已读取的文件比例，按段读取时为已完成的时长比例，其他情况为空。</summary>
        public double? ReadFraction { get; private set; }
        /// <summary>探测之后出现了源 PID 被排除的流。</summary>
        public bool ExcludedStreamAppeared { get; private set; }
        /// <summary>整个来源中都没有数据的所选音轨。</summary>
        public IReadOnlySet<int> EmptyAudio { get; private set; } = new HashSet<int>();
        private readonly Dictionary<int, AVCodecID> completedCodecs = [];
        private bool hasTimedTracks;
        private bool isTransportStream;
        private TimelineJumpAligner? timeline;
        public bool SubtitlesOnly => Source.Streams.All(stream => stream.Type is AVMediaType.AVMEDIA_TYPE_SUBTITLE or AVMediaType.AVMEDIA_TYPE_ATTACHMENT);

        public void Open()
        {
            Input = (FormatContext?)transport ?? MediaInputFile.Open(Source.Path, () => token.IsCancellationRequested);
            if (transport is null)
                Input.LoadStreamInfo();
            AVFormatContext* raw = Input;
            // 外部字幕的首条提示可能在片中，不能把第一条字幕归零。
            Origin = SubtitlesOnly ? 0 : raw->start_time != FF.AV_NOPTS_VALUE ? raw->start_time / 1_000_000d :
                Input.Streams.Where(stream => stream.StartTime != FF.AV_NOPTS_VALUE)
                    .Select(stream => Seconds(stream.StartTime, stream.TimeBase)).DefaultIfEmpty(0).Min();
        }

        /// <summary>
        /// TS 文件中探测范围之后才有数据的所选音轨，继续读取来源取得采样率等参数；参数齐全时不读取。
        /// 参数不是必需时只在有限的位置抽查，不会为没有数据的音轨读完整个文件。
        /// </summary>
        public void CompleteAudioParameters(IEnumerable<int> indices, bool required)
        {
            if (Input.InputFormat?.Name != "mpegts")
                return;
            AVFormatContext* raw = Input;
            foreach (var index in indices)
                if (index >= 0 && index < raw->nb_streams && AudioStreamParameters.IsIncomplete(raw->streams[index]->codecpar))
                    completedCodecs[index] = raw->streams[index]->codecpar->codec_id;
            if (completedCodecs.Count == 0)
                return;
            if (!required)
            {
                LateAudioParameters.CompleteFromSamples(Input, completedCodecs.Keys, Source.Path, token);
                foreach (var index in completedCodecs.Keys)
                    if (AudioStreamParameters.IsIncomplete(raw->streams[index]->codecpar))
                        Input.MarkCompletedAudio(index);
            }
            else
                EmptyAudio = LateAudioParameters.Complete(Input, completedCodecs.Keys,
                    () => MediaFileUtil.OpenRead(Source.Path, 1, FileOptions.SequentialScan), token);
        }

        /// <summary>编码与选择轨道时一致；补全参数时可能从 MPEG 音频的帧头得到更准确的层。</summary>
        public bool MatchesCodec(MediaMuxStream stream) =>
            (completedCodecs.TryGetValue(stream.Index, out var codec)
                ? codec : ((AVFormatContext*)Input)->streams[stream.Index]->codecpar->codec_id) == stream.CodecId;

        public void Initialize()
        {
            hasTimedTracks = Tracks.Values.Any(state => state.Track.Stream.IsTimed);
            isTransportStream = Input.InputFormat?.Name == "mpegts";
            AVFormatContext* input = Input;
            // 直播录制的 TS 与 FLV 都可能在中途重新计时。
            if (Input.InputFormat?.Name is "mpegts" or "flv" && Tracks.Values.Any(state => state.Transcoder is not null))
                timeline = CreateTimeline();
            for (var index = 0; index < input->nb_streams; index++)
            {
                if (!Tracks.TryGetValue(index, out var state) || !state.Track.Stream.IsTimed)
                    input->streams[index]->discard = AVDiscard.AVDISCARD_ALL;
            }
        }

        private TimelineJumpAligner CreateTimeline() => new(((AVFormatContext*)Input)->streams[0]->time_base, ReturnsBefore);

        public void FinishTrack(OutputTrack state)
        {
            state.Finished = true;
            AVFormatContext* input = Input;
            input->streams[state.Track.Stream.Index]->discard = AVDiscard.AVDISCARD_ALL;
            hasTimedTracks = Tracks.Values.Any(item => item.Track.Stream.IsTimed && !item.Finished);
        }

        public void Advance()
        {
            if (plan is null)
                ReadPacket();
            else
                AdvanceInRanges();
        }

        /// <summary>读取所选轨道的下一个包，返回 false 时已到文件结尾。</summary>
        private bool ReadPacket()
        {
            Packet.Unref();
            HasPacket = false;
            if (!hasTimedTracks)
                return false;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                AVPacket* raw = Packet;
                if (ahead.TryDequeue(out var next))
                {
                    FF.av_packet_move_ref(raw, next);
                    next.Dispose();
                }
                else
                {
                    var code = Input.ReadPacket(Packet);
                    if (code == FF.AVERROR_EOF)
                        return false;
                    FFmpegException.Check(code);
                }
                if (transport is not null && raw->stream_index >= Input.Streams.Count &&
                    ((AVFormatContext*)Input)->streams[raw->stream_index]->codecpar->codec_type is
                        AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO or AVMediaType.AVMEDIA_TYPE_SUBTITLE)
                {
                    // 剪辑后段才出现的流按实际 PID 判断：已排除的不输出，其余仍视为输入已变化。
                    var added = ((AVFormatContext*)Input)->streams[raw->stream_index];
                    if (!excludedPids.Contains(added->id))
                        throw new MediaMuxException(MediaMuxError.SourceChanged, Source.Path);
                    added->discard = AVDiscard.AVDISCARD_ALL;
                    ExcludedStreamAppeared = true;
                    Packet.Unref();
                    continue;
                }
                if (!Tracks.TryGetValue(raw->stream_index, out var state) || !state.Track.Stream.IsTimed || state.Finished)
                {
                    Packet.Unref();
                    continue;
                }
                AVFormatContext* input = Input;
                var stream = input->streams[raw->stream_index];
                TimeBase = stream->time_base;
                if (timeline is not null)
                {
                    packetOffset = timeline.Align(raw, stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_SUBTITLE);
                    if (raw->pos >= 0 && Source.Size > 0 && plan is null)
                        ReadFraction = (double)raw->pos / Source.Size;
                }
                // 顺序读取剪辑 TS 时，同一 PES 中后续的音频帧可能没有时长和时间戳；读取可定位的剪辑文件时解复用器按每帧样本数推算，
                // 这里同样按每帧样本数补时长，并从上一帧的结束时间接续。
                if (transport is not null && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    if (raw->duration <= 0 && stream->codecpar->frame_size > 0 && stream->codecpar->sample_rate > 0)
                        raw->duration = Rescale(stream->codecpar->frame_size,
                            new AVRational { num = 1, den = stream->codecpar->sample_rate }, TimeBase);
                    if (raw->pts == FF.AV_NOPTS_VALUE && raw->dts == FF.AV_NOPTS_VALUE && state.NextDts != FF.AV_NOPTS_VALUE)
                        raw->pts = raw->dts = state.NextDts;
                }
                if (isTransportStream && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO &&
                    !AlignAudio(state, raw, stream->codecpar))
                {
                    Packet.Unref();
                    continue;
                }
                if (state.Transcoder is not null)
                {
                    // 解码后才确定每帧的时间，包中的时间只用于排列各输入的先后。
                    var time = raw->dts != FF.AV_NOPTS_VALUE ? raw->dts : raw->pts != FF.AV_NOPTS_VALUE ? raw->pts : state.NextDts;
                    if (time != FF.AV_NOPTS_VALUE)
                    {
                        state.NextDts = checked(time + raw->duration);
                        PacketTime = Seconds(time, TimeBase) + state.Shift;
                        // 按段裁剪声音需要每个包的时间。
                        if (plan is not null && raw->pts == FF.AV_NOPTS_VALUE && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                            raw->pts = time;
                    }
                    HasPacket = true;
                    return true;
                }
                if (raw->pts == FF.AV_NOPTS_VALUE)
                {
                    // 定位到文件中间后，首个完整的包之前可能有没有时间的残余数据。
                    if (plan is not null && state.NextDts == FF.AV_NOPTS_VALUE)
                    {
                        Packet.Unref();
                        continue;
                    }
                    throw new MediaMuxException(MediaMuxError.MissingTimestamp, state.Label);
                }
                if (raw->dts == FF.AV_NOPTS_VALUE)
                {
                    if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                    {
                        var duration = raw->duration > 0 ? raw->duration :
                            stream->avg_frame_rate.num > 0 ? Rescale(1,
                                new AVRational { num = stream->avg_frame_rate.den, den = stream->avg_frame_rate.num }, TimeBase) : 0;
                        if (duration <= 0)
                            throw new MediaMuxException(MediaMuxError.MissingTimestamp, state.Label);
                        // Matroska 可能省略首批 DTS：从后面已知的 DTS 回推；没有时按探测得到的重排序深度补齐解码预滚。PTS 不变。
                        raw->dts = state.NextDts != FF.AV_NOPTS_VALUE ? state.NextDts :
                            FirstDts(raw->stream_index, duration) ?? checked(raw->pts - stream->codecpar->video_delay * duration);
                        raw->duration = duration;
                    }
                    else
                        raw->dts = raw->pts;
                }
                state.NextDts = checked(raw->dts + raw->duration);
                PacketTime = Seconds(raw->dts, TimeBase) + state.Shift;
                HasPacket = true;
                return true;
            }
        }

        // 损坏的 PES 可能含有十几个音频帧，往后多看一些；轨道提前结束时也不预读太多数据。
        private bool ReturnsBefore(int stream, long time)
        {
            var remaining = 40;
            foreach (var packet in LookAhead().Take(2000))
            {
                if (packet.StreamIndex != stream)
                    continue;
                AVPacket* raw = packet;
                var next = raw->dts != FF.AV_NOPTS_VALUE ? raw->dts : raw->pts;
                if (next != FF.AV_NOPTS_VALUE && next < time)
                    return true;
                if (--remaining == 0)
                    break;
            }
            return false;
        }

        /// <summary>当前包之后的各包，预读的包之后照常取用；读到结尾或出错时停止，之后读取时再照常报告。</summary>
        public IEnumerable<Packet> LookAhead()
        {
            foreach (var packet in ahead.ToArray())
                yield return packet;
            while (true)
            {
                var next = new Packet();
                if (Input.ReadPacket(next) < 0)
                {
                    next.Dispose();
                    yield break;
                }
                ahead.Enqueue(next);
                yield return next;
            }
        }

        /// <summary>
        /// 当前包没有 DTS 时，读到同一轨道第一个带 DTS 的包，减去其间各包的时长。首个关键帧之后的画面可能显示更早，
        /// 只按重排序深度从首帧的显示时间回推会偏晚。缺少 DTS 的包不超过重排序深度，只需多读少量包。
        /// </summary>
        private long? FirstDts(int index, long duration)
        {
            const int Limit = 1024;
            var elapsed = duration;
            // 同一文件有多条视频轨时，其他轨道预读的包已在队列中，先从这些包里找。
            foreach (var packet in ahead)
                if (Find(packet) is { } known)
                    return known;
            while (ahead.Count < Limit)
            {
                var next = new Packet();
                if (Input.ReadPacket(next) < 0)
                {
                    // 读到结尾或出错，依次取用后会再次读取并照常报告。
                    next.Dispose();
                    return null;
                }
                ahead.Enqueue(next);
                if (Find(next) is { } found)
                    return found;
            }
            return null;

            long? Find(AVPacket* raw)
            {
                if (raw->stream_index != index)
                    return null;
                if (raw->dts != FF.AV_NOPTS_VALUE)
                    return raw->dts - elapsed;
                elapsed += raw->duration > 0 ? raw->duration : duration;
                return null;
            }
        }

        /// <summary>
        /// 修正 TS 音频帧的时间，返回 false 时丢弃该包。PES 可以从一帧的中间开始，它的时间戳属于其中第一个完整帧，
        /// 解复用器却给了开头的残帧，使这个 PES 中的各帧都晚一帧。音轨以残帧开头时丢弃它，其后各帧从 PES 的时间戳起接续，
        /// 直到下一个 PES。同一 PES 中的帧首尾相接，解复用器没有推进时间时也从上一帧的结束时间接续。
        /// </summary>
        private static bool AlignAudio(OutputTrack state, AVPacket* packet, AVCodecParameters* codec)
        {
            // 剪辑末尾可能只剩 ADTS 帧头的前几个字节，封装器无法处理。
            if (codec->codec_id == AVCodecID.AV_CODEC_ID_AAC && packet->size < 7)
                return false;
            // 残帧可能被拆成几个包；其所在的 PES 中没有新的帧开始时不带时间戳。
            if ((state.NextDts == FF.AV_NOPTS_VALUE || state.ShiftsFirstPes && packet->pos < 0) &&
                StartsInsideFrame(new ReadOnlySpan<byte>(packet->data, packet->size), codec))
            {
                if (state.NextDts == FF.AV_NOPTS_VALUE && packet->pts != FF.AV_NOPTS_VALUE)
                {
                    state.ShiftsFirstPes = true;
                    state.NextDts = packet->pts;
                }
                return false;
            }
            if (packet->pts == FF.AV_NOPTS_VALUE || state.NextDts == FF.AV_NOPTS_VALUE)
                return true;
            // 只有每个 PES 的首帧带有位置和自己的时间戳。
            if (packet->pos >= 0 || packet->duration <= 0)
                state.ShiftsFirstPes = false;
            else if (state.ShiftsFirstPes || packet->pts + packet->duration / 2 < state.NextDts)
                packet->pts = packet->dts = state.NextDts;
            return true;
        }

        // 只判断解析器会把残帧单独拆成一个包的编码；LATM 的残帧与第一帧在同一个包中，时间正确。
        private static bool StartsInsideFrame(ReadOnlySpan<byte> data, AVCodecParameters* codec) => data.Length >= 2 && codec->codec_id switch
        {
            AVCodecID.AV_CODEC_ID_AC3 or AVCodecID.AV_CODEC_ID_EAC3 => (data[0], data[1]) is not ((0x0B, 0x77) or (0x77, 0x0B)),
            AVCodecID.AV_CODEC_ID_AAC => data[0] != 0xFF || (data[1] & 0xF6) != 0xF0,
            AVCodecID.AV_CODEC_ID_MP2 or AVCodecID.AV_CODEC_ID_MP3 => !ContainsMpegAudioFrame(data, codec->sample_rate),
            _ => false
        };

        // MPEG 音频的残帧通常与第一帧在同一个包中，此时时间正确；残帧里恰好有形似帧头的数据时才会被单独拆出，
        // 因此按层和采样率排除这种假帧头。数据出现得晚的音轨可能尚未分清第 II、III 层，两者都接受。
        private static bool ContainsMpegAudioFrame(ReadOnlySpan<byte> data, int expectedRate)
        {
            for (var offset = 0; offset + 4 <= data.Length; offset++)
                if (TsClipMergeAudioFrames.ReadMpegAudioFrameLength(data[offset..], out var rate, out var layer) is > 0 and var length &&
                    length <= data.Length - offset && layer != 3 && (expectedRate <= 0 || rate == expectedRate))
                    return true;
            return false;
        }

        public void Dispose()
        {
            foreach (var state in Tracks.Values)
            {
                state.Subtitle?.Dispose();
                state.Converter?.Dispose();
                state.Transcoder?.Dispose();
            }
            Packet.Dispose();
            foreach (var packet in ahead)
                packet.Dispose();
            foreach (var item in ready)
                item.Packet.Dispose();
            if (transport is null)
                Input?.Dispose();
        }
    }

    // mov_text 的负起点会干扰 MP4 字幕样本时长；零点前的提示跳过，跨零点的提示保留剩余显示时间。
    internal static bool TrimSubtitleToOutputRange(AVPacket* packet, bool trimAtZero, long end)
    {
        if (packet->pts == FF.AV_NOPTS_VALUE)
            return true;
        if (end != long.MaxValue)
        {
            if (packet->pts >= end)
                return false;
            if (packet->duration > 0)
                packet->duration = Math.Min(packet->duration, checked(end - packet->pts));
        }
        if (!trimAtZero || packet->pts >= 0)
            return true;
        if (packet->duration <= 0 || packet->pts <= -packet->duration)
            return false;
        packet->duration += packet->pts;
        packet->pts = packet->dts = 0;
        return true;
    }

    internal static long Rescale(long value, AVRational source, AVRational destination)
    {
        if (value != FF.AV_NOPTS_VALUE && (source.num <= 0 || source.den <= 0 || destination.num <= 0 || destination.den <= 0))
            throw new MediaMuxException(MediaMuxError.MissingTimestamp);
        return MediaTime.Rescale(value, source, destination);
    }

    private static double Seconds(long value, AVRational timeBase) => MediaTime.Seconds(value, timeBase);
}
