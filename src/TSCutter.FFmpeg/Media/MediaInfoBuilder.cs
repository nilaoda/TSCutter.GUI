using TSCutter.FFmpeg;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using TSCutter.Core.TransportStream.Analysis;

namespace TSCutter.FFmpeg.Media;

/// <summary>读取媒体信息并填充 <see cref="MediaInfo"/>；显示由 <see cref="MediaInfoText"/> 等展示层负责。</summary>
public static partial class MediaInfoBuilder
{
    /// <summary>读取文件并生成文字报告。</summary>
    public static string Build(string filePath, CancellationToken cancellationToken = default) =>
        MediaInfoText.Render(Read(filePath, cancellationToken));

    public static MediaInfo Read(string filePath, CancellationToken cancellationToken = default)
    {
        FormatContext input;
        try { input = MediaInputFile.Open(filePath, () => cancellationToken.IsCancellationRequested); }
        catch (FFmpegException exception) when (exception.ErrorCode == FF.AVERROR_INVALIDDATA)
        {
            // 自动识别失败后才检查损坏前缀中的 TS，避免覆盖已识别的普通容器。
            var candidate = TsMediaInfoProbe.Read(filePath, cancellationToken);
            if (candidate is { IsEncrypted: true, Streams.Count: > 0 })
                return ReadEncryptedTs(filePath, candidate);
            throw;
        }
        using var fc = input;
        TsMediaInfoProbe? ts = null;
        var container = fc.InputFormat?.Name;
        // 任意容器仍由 FFmpeg 识别。只有确认 TS 后才补充读取传输层信息。
        if (container == "mpegts")
        {
            ts = TsMediaInfoProbe.Read(filePath, cancellationToken);
            if (ts is { IsEncrypted: true, Streams.Count: > 0 })
            {
                var evidence = TsScramblingProbe.ProbeDetails(filePath, cancellationToken);
                if (!ts.Streams.Keys.Any(pid => !ts.ScrambledPids.Contains(pid) && evidence.HasClearPesFor(pid)))
                    return ReadEncryptedTs(filePath, ts);
            }
        }
        LoadStreamInfo(fc, ts);
        var scanTypes = new Dictionary<int, ScanTypeProbe>();
        var hdrMetadata = ReadHdrMetadata(fc, scanTypes);

        var fileSize = new FileInfo(filePath).Length;
        var firstRate = fc.Streams.Where(stream => ts?.ScrambledPids.Contains(stream.Id) != true)
            .Select(stream => stream.AvgFrameRate).FirstOrDefault();
        var general = new MediaInfoGeneral
        {
            Path = filePath,
            Container = container,
            IsTransportStream = ts is not null,
            FileSize = fileSize,
            TransportStreamId = ts?.TransportStreamId,
            NetworkNames = ts?.NetworkNames.ToArray() ?? [],
            Duration = fc.Duration >= 0 ? fc.Duration : null,
            OverallBitRate = fc.BitRate > 0 ? fc.BitRate : null,
            FrameRate = ValidRate(firstRate) ? firstRate.ToDouble() : null,
            Encrypted = ts?.IsEncrypted == true
        };
        var streams = ReadStreams(fc, fileSize, ts, null, hdrMetadata, scanTypes);
        var programs = fc.Programs.Select(program =>
        {
            var info = ts?.Programs.GetValueOrDefault(program.Id);
            return new MediaInfoProgram
            {
                Number = program.Id,
                PmtPid = container == "mpegts" && program.PmtPid >= 0 ? program.PmtPid : null,
                Duration = program.EndTime > program.StartTime && program.StartTime != long.MinValue
                    ? program.EndTime - program.StartTime : null,
                ServiceNames = Names(info?.Names, program.Metadata, "service_name"),
                ServiceProviders = Names(info?.Providers, program.Metadata, "service_provider"),
                ServiceTypes = info?.ServiceTypes.Select(type => (int)type).Order().ToArray() ?? [],
                StreamIndices = fc.Streams.Where(stream => program.ContainsStream(stream.Index))
                    .Select(stream => stream.Index).ToArray()
            };
        }).ToArray();
        return new MediaInfo(general, streams, programs);

        // PMT/SDT 里有名称时用它们，否则用 FFmpeg 的节目元数据。
        static IReadOnlyList<string> Names(HashSet<string>? names, NativeMetadata metadata, string key) =>
            names is { Count: > 0 } ? names.ToArray()
            : metadata.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value) ? [value] : [];
    }

    private static unsafe void LoadStreamInfo(FormatContext input, TsMediaInfoProbe? ts)
    {
        input.LoadStreamInfo();
        if (ts is { IsEncrypted: true })
            foreach (var stream in input.Streams)
                if (ts.ScrambledPids.Contains(stream.Id))
                    ((AVStream*)stream)->discard = AVDiscard.AVDISCARD_ALL;
    }

    /// <param name="fileSize">文件大小；光盘标题为空，此时不估算轨道大小。</param>
    /// <param name="titleDuration">光盘标题的时长，代替各轨道自己的时长。</param>
    private static MediaInfoStream[] ReadStreams(FormatContext fc, long? fileSize, TsMediaInfoProbe? ts,
        TimeSpan? titleDuration, IReadOnlyDictionary<int, HdrMetadataProbe>? hdrMetadata = null,
        IReadOnlyDictionary<int, ScanTypeProbe>? scanTypes = null)
    {
        var mpegts = fc.InputFormat?.Name == "mpegts";
        var mov = fc.InputFormat?.Name?.StartsWith("mov,", StringComparison.Ordinal) == true;
        var streams = new List<MediaInfoStream>();
        foreach (var stream in fc.Streams)
        {
            if (stream.Codecpar is not { } cp)
                continue;
            var tsStream = ts?.Streams.GetValueOrDefault(stream.Id);
            if (tsStream is not null && ts!.ScrambledPids.Contains(stream.Id))
            {
                // 加扰轨道只采用节目表信息，避免把解复用器猜测的声道、帧率或位深当成真实参数。
                streams.Add(ReadTsStream(stream.Id, tsStream, encrypted: true) with { Index = stream.Index });
                continue;
            }
            var common = new MediaInfoStream
            {
                Index = stream.Index,
                // Matroska 等解复用器未提供轨道 ID 时，各流的 id 均为 0。
                Id = stream.Id > 0 ? stream.Id : stream.Index + 1,
                Pid = mpegts && stream.Id >= 0 ? stream.Id : null,
                Type = cp.CodecType,
                Programs = fc.Programs.Where(p => p.ContainsStream(stream.Index)).Select(p => p.Id).ToArray(),
                Formats = [cp.CodecName],
                Codec = cp.CodecId == AVCodecID.AV_CODEC_ID_NONE && !cp.IsAv3a ? null : cp.CodecName,
                Duration = titleDuration is { } title
                    ? Math.Round(title.TotalSeconds * FF.AV_TIME_BASE) / FF.AV_TIME_BASE
                    : stream.Duration >= 0 && stream.TimeBase.den > 0
                        ? stream.Duration * (double)stream.TimeBase.num / stream.TimeBase.den : null,
                BitRate = cp.BitRate > 0 ? cp.BitRate : null,
                Width = cp.Width > 0 ? cp.Width : null,
                Height = cp.Height > 0 ? cp.Height : null,
                FrameRate = ValidRate(stream.AvgFrameRate) ? stream.AvgFrameRate.ToDouble() : null,
                Language = stream.Metadata.TryGetValue("language", out var language) ? language : null,
                Title = ReadTitle(stream, mov).Title,
                StreamTypes = tsStream?.Types.Order().Select(type => (int)type).ToArray() ?? [],
                Languages = tsStream?.Languages.ToArray() ?? [],
                LanguagesChanged = tsStream?.LanguagesChanged ?? false
            };
            streams.Add(cp.CodecType switch
            {
                AVMediaType.AVMEDIA_TYPE_VIDEO => ReadVideo(common, stream, cp, fc, fileSize, ts,
                    hdrMetadata?.GetValueOrDefault(stream.Index), scanTypes?.GetValueOrDefault(stream.Index), mov),
                AVMediaType.AVMEDIA_TYPE_AUDIO => ReadAudio(common, stream, cp, fc, fileSize, ts, mov),
                _ => common
            });
        }
        return streams.ToArray();
    }

    #region ----- Encrypted TS -----
    internal static string BuildEncryptedTs(string path, TsMediaInfoProbe ts) => MediaInfoText.Render(ReadEncryptedTs(path, ts));

    /// <summary>无法探测明文载荷时只报告传输层信息，按 PID 列出 PMT 登记的轨道。</summary>
    internal static MediaInfo ReadEncryptedTs(string path, TsMediaInfoProbe ts)
    {
        var general = new MediaInfoGeneral
        {
            Path = path,
            Container = "mpegts",
            IsTransportStream = true,
            FileSize = new FileInfo(path).Length,
            TransportStreamId = ts.TransportStreamId,
            NetworkNames = ts.NetworkNames.ToArray(),
            Encrypted = true
        };
        var streams = ts.Streams.OrderBy(entry => entry.Key)
            .Select(entry => ReadTsStream(entry.Key, entry.Value, ts.ScrambledPids.Contains(entry.Key))).ToArray();
        var programs = ts.Programs.Where(entry => entry.Value.PmtPid >= 0).OrderBy(entry => entry.Key)
            .Select(entry => new MediaInfoProgram
            {
                Number = entry.Key,
                PmtPid = entry.Value.PmtPid,
                ServiceNames = entry.Value.Names.ToArray(),
                ServiceProviders = entry.Value.Providers.ToArray(),
                ServiceTypes = entry.Value.ServiceTypes.Order().Select(type => (int)type).ToArray()
            }).ToArray();
        return new MediaInfo(general, streams, programs);
    }

    private static MediaInfoStream ReadTsStream(int pid, TsMediaInfoProbe.StreamInfo stream, bool encrypted) => new()
    {
        Id = pid,
        Pid = pid,
        Type = stream.ResolvedTypes.Any(TsStreamTypes.IsVideo) ? AVMediaType.AVMEDIA_TYPE_VIDEO
            : stream.ResolvedTypes.Any(type => TsStreamTypes.IsAudio(type)) ? AVMediaType.AVMEDIA_TYPE_AUDIO
            : AVMediaType.AVMEDIA_TYPE_DATA,
        Programs = stream.Programs.Order().ToArray(),
        Formats = stream.ResolvedTypes.Select(TsFormatName).ToArray(),
        FormatInfo = stream.Types.Contains(TsStreamTypes.H264) ? "Advanced Video Codec" : null,
        Profiles = stream.Profiles.ToArray(),
        CodecId = string.Join(" / ", stream.Types.Order()),
        StreamTypes = stream.Types.Order().Select(type => (int)type).ToArray(),
        CompressionMode = stream.ResolvedTypes.Any(type => type is TsStreamTypes.Mpeg1Audio or TsStreamTypes.Mpeg2Audio)
            ? "Lossy" : null,
        Languages = stream.Languages.ToArray(),
        LanguagesChanged = stream.LanguagesChanged,
        Encrypted = encrypted
    };

    private static string TsFormatName(byte type) => type switch
    {
        TsStreamTypes.H264 => "AVC", TsStreamTypes.Hevc => "HEVC", TsStreamTypes.Vvc => "VVC",
        TsStreamTypes.Mpeg1Video => "MPEG Video", TsStreamTypes.Mpeg2Video => "MPEG Video",
        TsStreamTypes.Mpeg4Video => "MPEG-4 Visual",
        TsStreamTypes.Mpeg1Audio or TsStreamTypes.Mpeg2Audio => "MPEG Audio",
        TsStreamTypes.Aac or TsStreamTypes.AacLatm or TsStreamTypes.Mpeg4Audio => "AAC",
        TsStreamTypes.Ac3 => "AC-3", TsStreamTypes.Eac3 or TsStreamTypes.Eac3Atsc => "E-AC-3",
        TsStreamTypes.Dts => "DTS", TsStreamTypes.Cavs => "AVS", TsStreamTypes.Avs2 => "AVS2",
        TsStreamTypes.Avs3 => "AVS3", TsStreamTypes.Av3a => "AV3A",
        _ => $"TS stream type 0x{type:X2}"
    };
    #endregion

    #region ----- Video -----
    private static unsafe MediaInfoStream ReadVideo(MediaInfoStream common, MediaStream stream, CodecParameters cp,
        FormatContext fc, long? fileSize, TsMediaInfoProbe? ts, HdrMetadataProbe? hdrMetadata, ScanTypeProbe? scanType,
        bool mov)
    {
        AVCodecParameters* raw = cp;
        var profile = Marshal.PtrToStringUTF8((IntPtr)FF.avcodec_profile_name(cp.CodecId, raw->profile));
        IReadOnlyList<string> profiles = !string.IsNullOrEmpty(profile)
            ? [cp.CodecId == AVCodecID.AV_CODEC_ID_H264 && raw->level > 0
                ? $"{profile}@L{raw->level / 10}.{raw->level % 10}" : profile]
            : ts?.Streams.TryGetValue(stream.Id, out var definition) == true ? definition.Profiles.ToArray() : [];

        var dolbyVision = ReadDolbyVisionConfiguration(cp);
        hdrMetadata ??= ReadHdrConfiguration(cp);
        var hdrFormat = hdrMetadata.Describe(cp.ColorTrc, cp.ColorPrimaries, GetBitDepth(cp), dolbyVision?.Description);

        MediaInfoRatio? aspect = null;
        if (cp.Width > 0 && cp.Height > 0 && ValidRate(cp.SampleAspectRatio))
        {
            AvReduce(out var numerator, out var denominator,
                cp.Width * cp.SampleAspectRatio.num, cp.Height * cp.SampleAspectRatio.den, long.MaxValue);
            aspect = new(numerator, denominator);
        }

        string? colorSpace = null, chroma = null;
        int? bitDepth = null;
        var pixelFormat = cp.Format >= 0 ? FF.av_pix_fmt_desc_get((AVPixelFormat)cp.Format) : null;
        if (pixelFormat != null)
        {
            const ulong rgbFlag = 1UL << 5;
            var rgb = (pixelFormat->flags & rgbFlag) != 0;
            colorSpace = rgb ? "RGB" : pixelFormat->nb_components == 1 ? "Gray" : "YUV";
            if (pixelFormat->nb_components >= 3 && !rgb)
                chroma = (pixelFormat->log2_chroma_w, pixelFormat->log2_chroma_h) switch
                {
                    (1, 1) => "4:2:0", (1, 0) => "4:2:2", (0, 0) => "4:4:4", _ => "Unknown"
                };
            if (GetBitDepth(cp) is > 0 and var depth)
                bitDepth = depth;
        }

        // Profile 5 使用 IPT-PQ-C2，不能将其标成普通 BT.2020 YUV 矩阵。
        var dolbyVision5 = dolbyVision?.Profile == 5;
        var transfer = hdrMetadata.EffectiveTransfer(cp.ColorTrc);
        return common with
        {
            FormatInfo = CodecLongName(cp.CodecId),
            Profiles = profiles,
            HdrFormat = hdrFormat.Length > 0 ? hdrFormat : null,
            CodecId = ts is null ? VideoCodecId(cp.CodecTag, cp.CodecId) : CodecId(cp, stream.Id, ts),
            DisplayAspectRatio = aspect,
            ColorSpace = colorSpace,
            ChromaSubsampling = chroma,
            BitDepth = bitDepth,
            Scan = DescribeScan(scanType, cp),
            ColorRange = cp.ColorRange != AVColorRange.AVCOL_RANGE_UNSPECIFIED ? cp.ColorRange : null,
            ColorPrimaries = dolbyVision5 ? AVColorPrimaries.AVCOL_PRI_BT2020
                : cp.ColorPrimaries != AVColorPrimaries.AVCOL_PRI_UNSPECIFIED ? cp.ColorPrimaries : null,
            TransferCharacteristics = dolbyVision5 ? AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084
                : transfer != AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED ? transfer : null,
            MatrixCoefficients = dolbyVision5 ? AVColorSpace.AVCOL_SPC_IPT_C2
                : cp.ColorSpace != AVColorSpace.AVCOL_SPC_UNSPECIFIED ? cp.ColorSpace : null,
            BitsPerPixelFrame = cp.BitRate > 0 && cp.Width > 0 && cp.Height > 0 && common.FrameRate is { } fps
                ? cp.BitRate / (cp.Width * cp.Height * fps) : null,
            StreamSize = StreamSize(stream, fileSize),
            Metadata = OtherMetadata(stream, "language", "title", ReadTitle(stream, mov).Key)
        };
    }
    #endregion

    #region ----- Audio -----
    private static MediaInfoStream ReadAudio(MediaInfoStream common, MediaStream stream, CodecParameters cp,
        FormatContext fc, long? fileSize, TsMediaInfoProbe? ts, bool mov)
    {
        var av3a = ReadAv3aLayout(cp);
        long? delay = null;
        var firstVideo = fc.Streams.FirstOrDefault(x => x.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO);
        if (firstVideo.IsValid && stream.StartTime != FF.AV_NOPTS_VALUE && firstVideo.StartTime != FF.AV_NOPTS_VALUE)
        {
            var milliseconds = (long)Math.Round((stream.StartTime * stream.TimeBase.ToDouble() -
                firstVideo.StartTime * firstVideo.TimeBase.ToDouble()) * 1000);
            if (milliseconds != 0)
                delay = milliseconds;
        }
        var ac3 = cp.CodecName == "AC3";
        return common with
        {
            FormatInfo = cp.IsAv3a ? "Audio Vivid" : CodecLongName(cp.CodecId),
            CommercialName = ac3 ? "Dolby Digital" : null,
            CodecId = CodecId(cp, stream.Id, ts),
            Profiles = av3a is null ? [] : [av3a.Profile],
            Channels = av3a is not null ? av3a.Channels : cp.ChLayout.nb_channels > 0 ? cp.ChLayout.nb_channels : null,
            ChannelLayout = av3a is not null ? av3a.Layout : cp.ChLayout.nb_channels > 0 ? GetChannelLayoutDescription(cp.ChLayout) : null,
            Objects = av3a?.Objects,
            SampleRate = cp.SampleRate > 0 ? cp.SampleRate : null,
            // 菁彩声没有原生参数时，FFmpeg 给出的帧率不可信。
            FrameRate = cp.HasReliableCodecParameters ? common.FrameRate : null,
            CompressionMode = "Lossy",
            DelayRelativeToVideo = delay,
            StreamSize = StreamSize(stream, fileSize),
            ServiceKind = ac3 && stream.Metadata.TryGetValue("service_type", out var kind) ? kind : null,
            Metadata = OtherMetadata(stream, "language", "title", ReadTitle(stream, mov).Key, "service_type")
        };
    }
    #endregion

    #region ----- Utility -----
    private static bool ValidRate(AVRational rate) => rate.num > 0 && rate.den > 0;

    private static KeyValuePair<string, string>[] OtherMetadata(MediaStream stream, params string?[] excluded)
    {
        var entries = new List<KeyValuePair<string, string>>();
        foreach (var entry in stream.Metadata)
            if (!excluded.Contains(entry.Key, StringComparer.OrdinalIgnoreCase))
                entries.Add(entry);
        return entries.ToArray();
    }

    /// <summary>
    /// 轨道标题及其所在的元数据键：依次取 title、MP4 的轨道名（name）；MP4 都没有时取处理器名称，
    /// 但跳过各封装工具写入的默认名称（如 SoundHandler）。没有标题时两者均为空。
    /// </summary>
    private static (string? Title, string? Key) ReadTitle(MediaStream stream, bool mov)
    {
        foreach (var key in (ReadOnlySpan<string>)["title", "name"])
            if (stream.Metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return (value, key);
        if (mov && stream.Metadata.TryGetValue("handler_name", out var handler) && !string.IsNullOrWhiteSpace(handler) &&
            !IsDefaultHandlerName(handler))
            return (handler, "handler_name");
        return (null, null);
    }

    private static bool IsDefaultHandlerName(string name) =>
        name.Contains("Handler", StringComparison.Ordinal) || name.Contains(" handler", StringComparison.Ordinal) ||
        name.StartsWith("Gestionnaire ", StringComparison.Ordinal) || name.StartsWith("Module ", StringComparison.Ordinal) ||
        name.StartsWith("Gestor ", StringComparison.Ordinal) || name.StartsWith("Procedura ", StringComparison.Ordinal);

    private static string CodecId(CodecParameters cp, int pid, TsMediaInfoProbe? ts) =>
        ts?.Streams.TryGetValue(pid, out var stream) == true
            ? string.Join(" / ", stream.Types.Order())
            : cp.IsAv3a ? "av3a" : ((int)cp.CodecId).ToString();

    private static int AvReduce(out int dstNum, out int dstDen, long num, long den, long max)
    {
        unsafe
        {
            fixed (int* pDstNum = &dstNum, pDstDen = &dstDen)
            {
                return FF.av_reduce(pDstNum, pDstDen, num, den, max);
            }
        }
    }

    private static unsafe string GetChannelLayoutDescription(AVChannelLayout chLayout)
    {
        const int bufSize = 256;
        byte[] buf = new byte[bufSize];
        fixed (byte* pBuf = buf)
        {
            FF.av_channel_layout_describe(&chLayout, pBuf, (ulong)bufSize);
        }
        int len = Array.IndexOf(buf, (byte)0);
        return Encoding.UTF8.GetString(buf, 0, len > 0 ? len : bufSize - 1);
    }

    private static unsafe int GetBitDepth(CodecParameters cp)
    {
        if (cp.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO)
        {
            var desc = FF.av_pix_fmt_desc_get((AVPixelFormat)cp.Format);
            if (desc != null)
                return desc->comp[0].depth;
        }
        else if (cp.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
        {
            return FF.av_get_bits_per_sample(cp.CodecId);
        }
        return cp.BitsPerRawSample;
    }

    private static string CodecLongName(AVCodecID id) => id switch
    {
        AVCodecID.AV_CODEC_ID_HEVC => "High Efficiency Video Coding",
        AVCodecID.AV_CODEC_ID_H264 => "Advanced Video Codec",
        AVCodecID.AV_CODEC_ID_AC3 => "Audio Coding 3",
        AVCodecID.AV_CODEC_ID_EAC3 => "Enhanced AC-3",
        AVCodecID.AV_CODEC_ID_AAC => "Advanced Audio Codec",
        _ => CodecNames.Get(id)
    };

    private static long? StreamSize(MediaStream stream, long? fileSize)
    {
        if (fileSize is null || stream.Codecpar!.BitRate <= 0 || stream.Duration <= 0)
            return null;
        var size = (long)(stream.Codecpar.BitRate * (stream.Duration * stream.TimeBase.ToDouble()) / 8);
        return size > 0 ? size : null;
    }

    #endregion
}
