using System;
using System.Collections.Generic;
using System.Linq;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Muxing;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>开始之前就能确定转码不会成功的原因。</summary>
public enum TranscodeProblem
{
    None,
    /// <summary>HDR 需要 10 位，H.264 只输出 8 位。</summary>
    HdrWithH264,
    /// <summary>杜比视界 5 只有输出为 HEVC 时能保留，去掉它颜色会错。</summary>
    DolbyVisionNeedsHevc,
    /// <summary>指定的显卡不能编码这种格式。</summary>
    EncoderUnavailable,
    /// <summary>保留隔行的 H.264 只能用软件编码。</summary>
    InterlacedNeedsSoftware
}

/// <summary>一条轨道的处理方式。</summary>
public enum TranscodeTrackAction
{
    Encode,
    Copy,
    /// <summary>文字字幕转换为输出格式支持的编码。</summary>
    ConvertSubtitle,
    /// <summary>输出格式放不下，或来源不能转码，不输出。</summary>
    Exclude
}

/// <summary>输出不能保留的 HDR 信息。</summary>
public enum TranscodeHdrLoss
{
    None,
    /// <summary>杜比视界，输出为 HEVC 才能保留。</summary>
    DolbyVision,
    /// <summary>这种杜比视界，或改为 8 位时的杜比视界，都不能保留。</summary>
    UnsupportedDolbyVision,
    /// <summary>HDR10+ 与 HDR Vivid 的动态信息。</summary>
    DynamicMetadata
}

/// <param name="Audio">音轨转码的设置。</param>
/// <param name="IsFallback">输出格式放不下所选的编码，音轨改为 AAC。</param>
public readonly record struct TranscodeTrackPlan(TranscodeTrackAction Action, AudioTranscodeSettings? Audio = null, bool IsFallback = false);

/// <summary>由来源规格与任务设置得出实际使用的编码器、各轨道的处理方式与导出请求。</summary>
internal static class TranscodePlan
{
    /// <summary>默认输出一条视频轨及同一节目的其他轨道；没有节目信息时输出全部非视频轨道。</summary>
    /// <param name="video">要转码的视频轨；为空时取第一条。</param>
    public static bool IsIncludedByDefault(MediaMuxSource source, MediaMuxStream stream, MediaMuxStream? video = null)
    {
        video ??= MainVideo(source);
        if (stream.Video is not null)
            return stream == video;
        return video is null || video.Programs.Count == 0 || stream.Programs.Count == 0 || stream.Programs.Intersect(video.Programs).Any();
    }

    /// <summary>要转码的视频轨；片段以加入时预览的一条为准。</summary>
    public static MediaMuxStream? MainVideo(MediaMuxSource source, TranscodeClip? clip = null) => clip is not null
        ? source.Streams.FirstOrDefault(stream => stream.Index == clip.VideoIndex && stream.Video is not null) :
        source.Streams.FirstOrDefault(stream => stream.Video is { Width: > 0, Height: > 0 }) ??
        source.Streams.FirstOrDefault(stream => stream.Video is not null);

    /// <summary>输出为 10 位，显卡须支持这种编码的 10 位格式。</summary>
    public static bool IsTenBit(MediaMuxVideoFormat video, TranscodeTaskSettings settings) =>
        video.IsHdr || settings.BitDepth == TranscodeBitDepth.Ten ||
        settings.BitDepth == TranscodeBitDepth.Automatic && video.BitDepth > 8 && settings.VideoCodec != TranscodeVideoCodec.H264;

    /// <summary>输出为 HEVC 时可以保留这种杜比视界；其他类型和改为 8 位时只输出基础画面。</summary>
    public static bool CanKeepDolbyVision(MediaMuxVideoFormat video, TranscodeTaskSettings settings) =>
        video.DolbyVisionProfile is 5 or 8 && (video.IsHdr || settings.BitDepth != TranscodeBitDepth.Eight);

    /// <summary>按这些设置输出时不能保留的 HDR 信息，用于提示。</summary>
    public static TranscodeHdrLoss FindHdrLoss(MediaMuxVideoFormat video, TranscodeTaskSettings settings)
    {
        if (video.DolbyVisionProfile is not null)
        {
            if (!CanKeepDolbyVision(video, settings))
                return TranscodeHdrLoss.UnsupportedDolbyVision;
            if (settings.VideoCodec != TranscodeVideoCodec.Hevc)
                return TranscodeHdrLoss.DolbyVision;
        }
        return settings.VideoCodec == TranscodeVideoCodec.Av1 && video.IsHdr
            ? TranscodeHdrLoss.DynamicMetadata : TranscodeHdrLoss.None;
    }

    /// <summary>“自动”实际会用的编码器。</summary>
    public static TranscodeVideoEncoder AutomaticEncoder(MediaMuxVideoFormat video, TranscodeTaskSettings settings,
        IReadOnlyCollection<HardwareEncoderSupport> supports)
    {
        if (settings.VideoCodec == TranscodeVideoCodec.H264 && KeepsInterlacing(video, settings))
            return TranscodeVideoEncoder.Software;
        var tenBit = IsTenBit(video, settings);
        return VideoTranscoder.AutomaticEncoders(settings.ToVideoSettings()).First(encoder => encoder == TranscodeVideoEncoder.Software ||
            supports.Contains(new(encoder, settings.VideoCodec, tenBit)));
    }

    /// <param name="supports">本机可用的显卡编码；检测还没有完成时为 null，此时不判断显卡是否可用。</param>
    public static TranscodeProblem FindProblem(MediaMuxVideoFormat video, TranscodeTaskSettings settings,
        IReadOnlyCollection<HardwareEncoderSupport>? supports)
    {
        var hardware = settings.Encoder is not (TranscodeVideoEncoder.Automatic or TranscodeVideoEncoder.Software);
        if (video.NeedsDolbyVision && settings.VideoCodec != TranscodeVideoCodec.Hevc)
            return TranscodeProblem.DolbyVisionNeedsHevc;
        if (video.IsHdr && settings.VideoCodec == TranscodeVideoCodec.H264)
            return TranscodeProblem.HdrWithH264;
        if (!hardware)
            return TranscodeProblem.None;
        if (supports?.Contains(new(settings.Encoder, settings.VideoCodec, IsTenBit(video, settings))) == false)
            return TranscodeProblem.EncoderUnavailable;
        return settings.VideoCodec == TranscodeVideoCodec.H264 && KeepsInterlacing(video, settings)
            ? TranscodeProblem.InterlacedNeedsSoftware : TranscodeProblem.None;
    }

    // 缩小后两场不再对应原来的行，按逐行画面编码。
    private static bool KeepsInterlacing(MediaMuxVideoFormat video, TranscodeTaskSettings settings) =>
        video.IsInterlaced && !settings.Deinterlace &&
        (settings.MaximumHeight is not { } height || height >= Math.Min(video.Width, video.Height));

    public static TranscodeTrackPlan Plan(MediaMuxStream stream, TranscodeTaskSettings settings)
    {
        if (stream.Video is not null)
            return new(TranscodeTrackAction.Encode);
        var container = settings.Container;
        if (stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO)
        {
            if (settings.AudioCodec is null && stream.CanCopyTo(container))
                return new(TranscodeTrackAction.Copy);
            var chosen = AudioSettings(stream, settings, settings.AudioCodec ?? AudioOutputCodec.Aac);
            return settings.AudioCodec is not null && MediaMuxService.SupportsTranscode(container, chosen)
                ? new(TranscodeTrackAction.Encode, chosen)
                : new(TranscodeTrackAction.Encode, AudioSettings(stream, settings with { AudioBitrateKbps = null }, AudioOutputCodec.Aac), IsFallback: true);
        }
        return stream.CanCopyTo(container) ? new(TranscodeTrackAction.Copy)
            : stream.Containers.Contains(container) ? new(TranscodeTrackAction.ConvertSubtitle) : new(TranscodeTrackAction.Exclude);
    }

    /// <summary>音轨的声道数；读不到时按立体声。</summary>
    public static int SourceChannels(MediaMuxStream stream) => stream.Channels > 0 ? stream.Channels : 2;

    // 声道与码率按音轨实际的声道数调整：单声道不会变成立体声，编码不支持的码率改用默认值。
    private static AudioTranscodeSettings AudioSettings(MediaMuxStream stream, TranscodeTaskSettings settings, AudioOutputCodec codec)
    {
        var channels = SourceChannels(stream);
        var layout = settings.AudioCodec is not null && AudioOutputCodecInfo.Layouts(codec, channels).Contains(settings.AudioLayout)
            ? settings.AudioLayout : AudioOutputLayout.Original;
        return new(codec)
        {
            Layout = layout,
            BitrateKbps = settings.AudioBitrateKbps is { } bitrate && !AudioOutputCodecInfo.IsLossless(codec)
                ? AudioOutputCodecInfo.NormalizeBitrate(codec, AudioOutputCodecInfo.OutputChannels(codec, layout, channels), bitrate) : null
        };
    }

    /// <param name="selected">选中的轨道索引；输出格式放不下的会跳过。</param>
    /// <param name="clip">只转码来源中的片段；为空时转码整个文件。</param>
    public static MediaMuxRequest CreateRequest(MediaMuxSource source, IEnumerable<int> selected, TranscodeTaskSettings settings, string outputPath,
        TranscodeClip? clip = null)
    {
        var indices = selected.ToHashSet();
        var kept = source.Streams.Where(stream => indices.Contains(stream.Index) && Plan(stream, settings).Action != TranscodeTrackAction.Exclude);
        var tracks = MediaMuxDefaults.Select(source, kept.Select(stream => stream.Index).ToArray())
            .Select(track => track.Stream.Video is not null
                ? track with { Transcode = settings.ToVideoSettings() } : track with
                {
                    Transcode = Plan(track.Stream, settings).Audio,
                    Language = clip?.Language(track.Stream) ?? track.Language,
                    OffsetMilliseconds = track.Stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO ? clip?.AudioDelayMs ?? 0 : 0
                });
        return new MediaMuxRequest(outputPath, settings.Container, tracks.ToArray()) { Ranges = clip?.CreateRanges() ?? [] };
    }
}
