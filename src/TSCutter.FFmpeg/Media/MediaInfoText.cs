using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Discs;

namespace TSCutter.FFmpeg.Media;

/// <summary>把 <see cref="MediaInfo"/> 排成“字段名 : 值”的文字报告，桌面端和 CLI 共用。</summary>
internal static partial class MediaInfoText
{
    internal static string Render(MediaInfo info)
    {
        var sb = new StringBuilder();
        if (info.Disc is { } disc)
            WriteDisc(sb, info, disc);
        else if (info.General.Encrypted && info.Streams.All(stream => stream.Index is null))
            WriteEncryptedTs(sb, info);
        else
            WriteFile(sb, info);
        return sb.ToString().TrimEnd();
    }

    private static void WriteFile(StringBuilder sb, MediaInfo info)
    {
        var general = info.General;
        AppendSection(sb, "General");
        if (general.TransportStreamId is int transportId)
            AppendField(sb, "ID", FormatId(transportId));
        AppendField(sb, "Complete name", general.Path);
        AppendField(sb, "Format", general.IsTransportStream ? "MPEG-TS" : general.Container ?? "Unknown");
        AppendField(sb, "File size", ToSize(general.FileSize ?? 0));
        if (general.Encrypted)
            AppendField(sb, "Encryption", info.Streams.Any(stream => !stream.Encrypted) ? "Partially encrypted" : "Encrypted");
        if (general.IsTransportStream) AppendValues(sb, "Network name", general.NetworkNames);
        AppendField(sb, "Duration", FormatDuration(general.Duration / 1_000_000.0));
        if (general.OverallBitRate is { } bitRate)
            AppendField(sb, "Overall bit rate", FormatDecimal(bitRate / 1_000_000.0) + " Mb/s");
        if (general.FrameRate is { } frameRate)
            AppendField(sb, "Frame rate", frameRate.ToString("F3") + " FPS");
        sb.AppendLine();

        WriteStreams(sb, info);

        if (info.Programs.Count > 0)
        {
            AppendSection(sb, "Menu");
            foreach (var program in info.Programs)
            {
                if (program.PmtPid is int pid) AppendField(sb, "ID", FormatId(pid));
                AppendField(sb, "Menu ID", FormatId(program.Number));
                AppendField(sb, "Duration", FormatDuration(program.Duration / 1_000_000.0));
                AppendValues(sb, "Service name", program.ServiceNames);
                AppendValues(sb, "Service provider", program.ServiceProviders);
                AppendValues(sb, "Service type", program.ServiceTypes.Select(ServiceTypeName));
            }
            sb.AppendLine();
        }
    }

    private static void WriteDisc(StringBuilder sb, MediaInfo info, MediaInfoDisc disc)
    {
        AppendSection(sb, "General");
        AppendField(sb, "Complete name", info.General.Path);
        AppendField(sb, "Format", disc.Kind == DiscKind.Dvd ? "DVD-Video" : "Blu-ray");
        AppendField(sb, "Source type", disc.IsFolder ? "Disc folder" : "ISO image");
        if (disc.ImageSize is { } imageSize)
            AppendField(sb, "Image size", ToSize(imageSize));
        if (disc.Kind == DiscKind.BluRay)
            AppendField(sb, "Playlist", disc.TitleNumber.ToString("D5", CultureInfo.InvariantCulture) + ".mpls");
        else
            AppendField(sb, "Title", disc.TitleNumber.ToString(CultureInfo.InvariantCulture));
        AppendField(sb, "Angle", disc.AngleCount is { } angles
            ? $"{disc.Angle} / {angles}" : disc.Angle.ToString(CultureInfo.InvariantCulture));
        AppendField(sb, "Duration", FormatDuration(disc.Duration));
        AppendField(sb, "Chapter count", disc.ChapterCount.ToString(CultureInfo.InvariantCulture));
        if (disc.PlayItemCount is { } playItems)
            AppendField(sb, "PlayItem count", playItems.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine();

        WriteStreams(sb, info);
        if (disc.Chapters.Count > 0)
        {
            AppendSection(sb, "Chapters");
            for (var i = 0; i < disc.Chapters.Count; i++)
            {
                var chapter = disc.Chapters[i];
                var timestamp = string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:mm\\:ss\\.fff}",
                    (int)chapter.Start.TotalHours, chapter.Start);
                AppendField(sb, timestamp, string.IsNullOrWhiteSpace(chapter.Name) ? $"Chapter {i + 1}" : chapter.Name);
            }
        }
    }

    /// <summary>加密传输流只有传输层信息：轨道按视频、音频、其他分组，各节之间空一行。</summary>
    private static void WriteEncryptedTs(StringBuilder sb, MediaInfo info)
    {
        var general = info.General;
        AppendSection(sb, "General");
        if (general.TransportStreamId is int id) AppendField(sb, "ID", FormatId(id));
        AppendField(sb, "Complete name", general.Path);
        AppendField(sb, "Format", "MPEG-TS");
        AppendField(sb, "File size", ToSize(general.FileSize ?? 0));
        AppendField(sb, "Duration", "Unknown");
        AppendField(sb, "Encryption", info.Streams.Any(stream => !stream.Encrypted) ? "Partially encrypted" : "Encrypted");
        AppendValues(sb, "Network name", general.NetworkNames);
        foreach (var stream in info.Streams.OrderBy(stream => stream.Type switch
        {
            AVMediaType.AVMEDIA_TYPE_VIDEO => 0, AVMediaType.AVMEDIA_TYPE_AUDIO => 1, _ => 2
        }).ThenBy(stream => stream.Id))
        {
            sb.AppendLine();
            AppendSection(sb, stream.Type switch
            {
                AVMediaType.AVMEDIA_TYPE_VIDEO => "Video", AVMediaType.AVMEDIA_TYPE_AUDIO => "Audio", _ => "Data"
            });
            WriteIds(sb, stream);
            AppendValues(sb, "Format", stream.Formats);
            if (stream.FormatInfo is { } formatInfo) AppendField(sb, "Format/Info", formatInfo);
            AppendValues(sb, "Format profile", stream.Profiles);
            if (stream.CodecId is { } codecId) AppendField(sb, "Codec ID", codecId);
            if (stream.CompressionMode is { } compression) AppendField(sb, "Compression mode", compression);
            AppendValues(sb, "Language", stream.Languages.Select(LanguageName), stream.LanguagesChanged);
            AppendField(sb, "Encryption", stream.Encrypted ? "Encrypted" : "Clear");
        }
        foreach (var program in info.Programs)
        {
            sb.AppendLine();
            AppendSection(sb, "Menu");
            if (program.PmtPid is int pid) AppendField(sb, "ID", FormatId(pid));
            AppendField(sb, "Menu ID", FormatId(program.Number));
            AppendValues(sb, "Service name", program.ServiceNames);
            AppendValues(sb, "Service provider", program.ServiceProviders);
            AppendValues(sb, "Service type", program.ServiceTypes.Select(ServiceTypeName));
        }
    }

    private static void WriteStreams(StringBuilder sb, MediaInfo info)
    {
        foreach (var stream in info.Streams)
        {
            switch (stream.Type)
            {
                case AVMediaType.AVMEDIA_TYPE_VIDEO: WriteVideo(sb, stream, info.General.FileSize); break;
                case AVMediaType.AVMEDIA_TYPE_AUDIO: WriteAudio(sb, stream, info.General.FileSize); break;
                case AVMediaType.AVMEDIA_TYPE_SUBTITLE:
                    AppendSection(sb, "Subtitle");
                    AppendField(sb, "ID", FormatId(stream.Id));
                    AppendValues(sb, "Format", stream.Formats);
                    WriteTitle(sb, stream);
                    if (stream.Language is { } language) AppendField(sb, "Language", language);
                    break;
                default:
                    AppendSection(sb, stream.Type.ToString().Replace("AVMEDIA_TYPE_", ""));
                    AppendField(sb, "ID", FormatId(stream.Id));
                    AppendValues(sb, "Codec", stream.Formats);
                    break;
            }
            if (info.General.Encrypted)
                AppendField(sb, "Encryption", stream.Encrypted ? "Encrypted" : "Clear");
            sb.AppendLine();
        }
    }

    private static void WriteVideo(StringBuilder sb, MediaInfoStream stream, long? fileSize)
    {
        AppendSection(sb, "Video");
        WriteIds(sb, stream);
        AppendValues(sb, "Format", stream.Formats);
        if (stream.FormatInfo is { } formatInfo) AppendField(sb, "Format/Info", formatInfo);
        AppendValues(sb, "Format profile", stream.Profiles);
        if (stream.HdrFormat is { } hdrFormat) AppendField(sb, "HDR format", hdrFormat);
        if (stream.CodecId is { } codecId) AppendField(sb, "Codec ID", codecId);
        AppendField(sb, "Duration", FormatDuration(stream.Duration));
        if (stream.BitRate is { } bitRate)
            AppendField(sb, "Bit rate", FormatDecimal(bitRate / 1_000_000.0) + " Mb/s");
        if (stream.Width is { } width) AppendField(sb, "Width", width + " pixels");
        if (stream.Height is { } height) AppendField(sb, "Height", height + " pixels");
        if (stream.DisplayAspectRatio is { } aspect)
            AppendField(sb, "Display aspect ratio", aspect.Numerator + ":" + aspect.Denominator);
        if (stream.FrameRate is { } frameRate) AppendField(sb, "Frame rate", frameRate.ToString("F3") + " FPS");
        if (stream.ColorSpace is { } colorSpace) AppendField(sb, "Color space", colorSpace);
        if (stream.ChromaSubsampling is { } chroma) AppendField(sb, "Chroma subsampling", chroma);
        if (stream.BitDepth is { } depth) AppendField(sb, "Bit depth", depth + " bits");
        var scan = stream.Scan;
        if (scan.ScanType is not null) AppendField(sb, "Scan type", scan.ScanType);
        if (scan.StoreMethod is not null) AppendField(sb, "Scan type, store method", scan.StoreMethod);
        if (scan.ScanOrder is not null) AppendField(sb, "Scan order", scan.ScanOrder);
        if (scan.PictureStructure is not null) AppendField(sb, "Format settings, picture structure", scan.PictureStructure);
        if (stream.ColorRange is { } range)
            AppendField(sb, "Color range", range == AVColorRange.AVCOL_RANGE_JPEG ? "Full" : "Limited");
        if (stream.ColorPrimaries is { } primaries)
            AppendField(sb, "Color primaries", primaries == AVColorPrimaries.AVCOL_PRI_BT2020
                ? "BT.2020" : primaries.ToString().Replace("AVCOL_PRI_", ""));
        if (stream.TransferCharacteristics is { } transfer)
            AppendField(sb, "Transfer characteristics", transfer switch
            {
                AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084 => "PQ",
                AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67 => "HLG",
                _ => transfer.ToString().Replace("AVCOL_TRC_", "")
            });
        if (stream.MatrixCoefficients is { } matrix)
            AppendField(sb, "Matrix coefficients", matrix switch
            {
                AVColorSpace.AVCOL_SPC_BT2020_NCL => "BT.2020 non-constant",
                AVColorSpace.AVCOL_SPC_IPT_C2 => "IPT-PQ-C2",
                _ => matrix.ToString().Replace("AVCOL_SPC_", "")
            });
        if (stream.BitsPerPixelFrame is { } bitsPerPixel)
            AppendField(sb, "Bits/(Pixel*Frame)", bitsPerPixel.ToString("F3"));
        WriteStreamSize(sb, stream, fileSize);
        WriteTitle(sb, stream);
        WriteMetadata(sb, stream);
    }

    private static void WriteAudio(StringBuilder sb, MediaInfoStream stream, long? fileSize)
    {
        AppendSection(sb, "Audio");
        WriteIds(sb, stream);
        AppendValues(sb, "Format", stream.Formats);
        if (stream.FormatInfo is { } formatInfo) AppendField(sb, "Format/Info", formatInfo);
        if (stream.CommercialName is { } commercialName) AppendField(sb, "Commercial name", commercialName);
        if (stream.CodecId is { } codecId) AppendField(sb, "Codec ID", codecId);
        AppendField(sb, "Duration", FormatDuration(stream.Duration));
        if (stream.BitRate is { } bitRate)
            AppendField(sb, "Bit rate", FormatDecimal(bitRate / 1000.0) + " kb/s");
        AppendValues(sb, "Format profile", stream.Profiles);
        if (stream.Channels is { } channels)
        {
            AppendField(sb, "Channel(s)", channels + " channels");
            if (stream.ChannelLayout is { } layout) AppendField(sb, "Channel layout", layout);
        }
        if (stream.Objects is { } objects) AppendField(sb, "Number of objects", objects.ToString());
        if (stream.SampleRate is { } sampleRate)
            AppendField(sb, "Sampling rate", FormatDecimal(sampleRate / 1000.0) + " kHz");
        if (stream.FrameRate is { } frameRate) AppendField(sb, "Frame rate", frameRate.ToString("F3") + " FPS");
        if (stream.CompressionMode is { } compression) AppendField(sb, "Compression mode", compression);
        if (stream.DelayRelativeToVideo is { } delay) AppendField(sb, "Delay relative to video", delay + " ms");
        WriteStreamSize(sb, stream, fileSize);
        WriteTitle(sb, stream);
        if (stream.Languages.Count > 0)
            AppendValues(sb, "Language", stream.Languages.Select(LanguageName), stream.LanguagesChanged);
        else if (stream.Language is { } language)
            AppendField(sb, "Language", language);
        if (stream.ServiceKind is { } serviceKind) AppendField(sb, "Service kind", serviceKind);
        WriteMetadata(sb, stream);
    }

    private static void WriteIds(StringBuilder sb, MediaInfoStream stream)
    {
        AppendField(sb, "ID", FormatId(stream.Id));
        foreach (var program in stream.Programs)
            AppendField(sb, "Menu ID", FormatId(program));
    }

    private static void WriteStreamSize(StringBuilder sb, MediaInfoStream stream, long? fileSize)
    {
        if (stream.StreamSize is { } size && fileSize is > 0 and var total)
            AppendField(sb, "Stream size", ToSize(size) + " (" + (100.0 * size / total).ToString("F0") + "%)");
    }

    private static void WriteTitle(StringBuilder sb, MediaInfoStream stream)
    {
        if (stream.Title is { } title)
            AppendField(sb, "Title", title.ReplaceLineEndings(" "));
    }

    private static void WriteMetadata(StringBuilder sb, MediaInfoStream stream)
    {
        foreach (var (key, value) in stream.Metadata)
            AppendField(sb, key, value);
    }

    private static string ServiceTypeName(int type) => type switch
    {
        1 => "digital television", 2 => "digital radio", 0x19 => "HD digital television",
        _ => $"0x{type:X2}"
    };

    private static string LanguageName(string code) =>
        CultureInfo.GetCultures(CultureTypes.NeutralCultures).FirstOrDefault(c =>
            c.ThreeLetterISOLanguageName.Equals(code, StringComparison.OrdinalIgnoreCase))?.EnglishName
            ?? EnglishLanguageNames.GetValueOrDefault(code, code);

    private static void AppendSection(StringBuilder sb, string title) => sb.AppendLine(title);

    private static void AppendField(StringBuilder sb, string key, string value)
        => sb.AppendLine(key.PadRight(35) + ": " + value);

    private static void AppendValues(StringBuilder sb, string key, IEnumerable<string> values, bool changesDetected = true)
    {
        var items = values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (items.Length > 0)
            AppendField(sb, key, string.Join(" / ", items) + (items.Length > 1 && changesDetected ? " (changes detected)" : ""));
    }

    private static string FormatId(int id) => $"{id} (0x{id:X})";

    private static string FormatDecimal(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string FormatDuration(double? seconds)
    {
        if (seconds is not > 0) return "Unknown";
        var ts = TimeSpan.FromSeconds(seconds.Value);
        return ts.TotalHours >= 1
            ? ((int)ts.TotalHours).ToString("D2") + " h " + ts.Minutes.ToString("D2") + " min " + ts.Seconds.ToString("D2") + " s"
            : ((int)ts.TotalMinutes) + " min " + ts.Seconds.ToString("D2") + " s";
    }

    private static string ToSize(long bytes)
    {
        const double GiB = 1024 * 1024 * 1024;
        const double MiB = 1024 * 1024;
        return bytes >= GiB
            ? (bytes / GiB).ToString("F2") + " GiB"
            : (bytes / MiB).ToString("F1") + " MiB";
    }
}
