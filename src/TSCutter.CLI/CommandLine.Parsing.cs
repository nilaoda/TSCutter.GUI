using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TSCutter.Core.Editing;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Muxing;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private static long ParseByteOffset(string value) =>
        long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);

    /// <summary>解析 &lt;起始字节&gt;:&lt;结束字节&gt;:&lt;起始秒&gt;:&lt;结束秒&gt;；字节为非负整数，秒为非负小数，终点都须大于起点。</summary>
    internal static bool TryParseRange(string value, out TsClipMergeRange range)
    {
        range = default;
        var parts = value.Split(':');
        if (parts.Length != 4 ||
            !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
            !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var end) ||
            !double.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var startSeconds) ||
            !double.TryParse(parts[3], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var endSeconds) ||
            end <= start || !double.IsFinite(startSeconds) || startSeconds < 0 ||
            !double.IsFinite(endSeconds) || endSeconds <= startSeconds)
            return false;
        range = new TsClipMergeRange(start, end, startSeconds, endSeconds);
        return true;
    }

    /// <summary>
    /// 解析 cut 的 &lt;起点&gt;:&lt;终点&gt;：相对所选视频播放起点的十进制秒数（不受界面语言影响），起点不能为空或为负，
    /// 终点须大于起点；终点留空（如 35:）表示到素材结尾。
    /// </summary>
    internal static bool TryParseCutRange(string value, out ManualRange range)
    {
        range = default;
        var parts = value.Split(':');
        if (parts.Length != 2 || parts[0].Length == 0 ||
            !double.TryParse(parts[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var start) ||
            !double.IsFinite(start) || start < 0)
            return false;
        if (parts[1].Length == 0)
        {
            range = new ManualRange(start, null);
            return true;
        }
        if (!double.TryParse(parts[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var end) ||
            !double.IsFinite(end) || end <= start)
            return false;
        range = new ManualRange(start, end);
        return true;
    }

    /// <summary>与桌面端相同的音频延迟上限（毫秒）。</summary>
    internal const int MaximumAudioDelayMs = 5000;

    /// <summary>节目号为 1–65535 的十进制数（0 在 PAT 中表示网络 PID，不是节目）。</summary>
    internal static bool TryParseProgram(string value, out int program) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out program) && program is >= 1 and <= 0xFFFF;

    /// <summary>音频延迟为 -5000 到 5000 的整数毫秒，正数表示声音推后。</summary>
    internal static bool TryParseAudioDelay(string value, out int milliseconds) =>
        int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out milliseconds) &&
        milliseconds is >= -MaximumAudioDelayMs and <= MaximumAudioDelayMs;

    /// <summary>PID 可写成十进制或 0x 开头的十六进制，范围 0–8190（8191 是空包）。</summary>
    internal static bool TryParsePid(string value, out int pid)
    {
        var parsed = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out pid)
            : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out pid);
        return parsed && pid is >= 0 and <= 0x1FFE;
    }

    /// <summary>为音轨或字幕轨指定的语言，写作 轨道=代码：轨道是 TS 来源的 PID 或其他来源的流序号，写法与 PID 相同；代码是三个字母，转为小写。</summary>
    internal static bool TryParseTrackLanguage(string value, out (int Track, string Code) entry)
    {
        entry = default;
        var separator = value.IndexOf('=');
        if (separator <= 0 || !TryParsePid(value[..separator], out var track))
            return false;
        entry = (track, value[(separator + 1)..].ToLowerInvariant());
        return AudioTrackLanguages.IsCode(entry.Code);
    }

    /// <summary>
    /// 多轨合并的映射：三个以逗号分隔的 PID，依次为前置（L/R）、中置与低音（C/LFE）、环绕（Ls/Rs），
    /// PID 后加 s 表示该音轨左右互换；PID 可写成十进制或 0x 十六进制，三个 PID 不能重复。
    /// </summary>
    internal static bool TryParseMergeMapping(string value, out MergeMapping? mapping)
    {
        mapping = null;
        var parts = value.Split(',');
        if (parts.Length != ChannelMergeSettings.SlotCount)
            return false;
        var slots = new List<(int Pid, bool Swap)>();
        foreach (var part in parts)
        {
            var swap = part.EndsWith('s') || part.EndsWith('S');
            if (!TryParsePid(swap ? part[..^1] : part, out var pid) || pid == 0)
                return false;
            slots.Add((pid, swap));
        }
        if (slots.Select(slot => slot.Pid).Distinct().Count() != slots.Count)
            return false;
        mapping = new MergeMapping(slots);
        return true;
    }

    /// <summary>
    /// remux 的轨道标识：来源编号:流索引（如 1:0），来源编号是 -i 出现的顺序（从 0 开始），流索引是该来源的原始 FFmpeg 流索引；
    /// 只有一个来源时可只写流索引（Source 为 null）。两部分都是非负十进制整数。
    /// </summary>
    internal static bool TryParseTrackReference(string value, out (int? Source, int Index) track)
    {
        track = default;
        var separator = value.IndexOf(':');
        if (separator < 0)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                return false;
            track = (null, index);
            return true;
        }
        if (!int.TryParse(value.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var source) ||
            !int.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var stream))
            return false;
        track = (source, stream);
        return true;
    }

    /// <summary>
    /// 逐轨设置：轨道标识=值，只在第一个等号处分割。语言与延迟按与桌面端共用的 <see cref="MediaMuxTrackSettings"/> 检查：
    /// 语言为三个字母（转成小写），留空表示不写语言；延迟为毫秒数（最多三位小数，正数推后），绝对值不超过上限。
    /// 标题原样保留，写出时按同一规则整理；默认与强制标记为 yes 或 no。
    /// </summary>
    internal static bool TryParseTrackSetting(string value, TrackProperty property, out (int? Source, int Index) track,
        out string setting)
    {
        setting = "";
        var separator = value.IndexOf('=');
        if (separator <= 0 || !TryParseTrackReference(value[..separator], out track))
        {
            track = default;
            return false;
        }
        var raw = value[(separator + 1)..];
        switch (property)
        {
            case TrackProperty.Language:
                setting = MediaMuxTrackSettings.NormalizeLanguage(raw) ?? "";
                return MediaMuxTrackSettings.NormalizeLanguage(raw) is not null;
            case TrackProperty.Title:
                setting = raw;
                return true;
            case TrackProperty.Delay:
                if (!decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var delay) || Math.Abs(delay) > MediaMuxTrackSettings.MaximumOffsetMilliseconds ||
                    delay.Scale > 3)
                    return false;
                setting = delay.ToString("0.###", CultureInfo.InvariantCulture);
                return true;
            default:
                setting = raw;
                return raw is "yes" or "no";
        }
    }

    /// <summary>逐轨设置取值的写法，用于参数错误的说明。</summary>
    private static string SettingFormat(CLIText text, TrackProperty property) => property switch
    {
        TrackProperty.Language => text.String_Remux_SettingFormatLanguage,
        TrackProperty.Title => text.String_Remux_SettingFormatTitle,
        TrackProperty.Delay => text.String_Remux_SettingFormatDelay(MediaMuxTrackSettings.MaximumOffsetMilliseconds),
        _ => text.String_Remux_SettingFormatFlag
    };

    /// <summary>只在第一个等号处分割，输出路径中的等号与空格原样保留。</summary>
    internal static bool TryParseExtractionTrack(string value, out TsEsExtractionOutput? track)
    {
        track = null;
        var separator = value.IndexOf('=');
        if (separator <= 0 || !TryParsePid(value[..separator], out var pid) ||
            string.IsNullOrWhiteSpace(value[(separator + 1)..]))
            return false;
        track = new TsEsExtractionOutput { Pid = pid, OutputPath = value[(separator + 1)..] };
        return true;
    }
}
