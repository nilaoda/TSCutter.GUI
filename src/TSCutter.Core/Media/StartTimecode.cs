using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TSCutter.Core.Media;

/// <summary>视频的起始时间码（时:分:秒:帧，丢帧计数时最后一个分隔符为分号或句点）。</summary>
public static partial class StartTimecode
{
    [GeneratedRegex(@"^(\d{2}):(\d{2}):(\d{2})([:;.])(\d{2,3})$")]
    private static partial Regex Pattern();

    /// <summary>推迟 <paramref name="seconds"/> 后的时间码；格式或帧率不支持时返回 null。</summary>
    public static string? Shift(string timecode, double seconds, double frameRate)
    {
        var match = Pattern().Match(timecode.Trim());
        if (!match.Success || !double.IsFinite(seconds) || !double.IsFinite(frameRate) || frameRate < 1)
            return null;
        int Part(int group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);
        var rate = (long)Math.Round(frameRate);
        // 丢帧计数每分钟跳过 rate/15 个编号，逢整十分钟不跳；只用于 29.97、59.94 等 30 的倍数帧率。
        var drop = match.Groups[4].Value != ":";
        if (drop && rate % 30 != 0)
            return null;
        var skipped = drop ? rate / 15 : 0;
        var minutes = Part(1) * 60L + Part(2);
        var frame = (minutes * 60 + Part(3)) * rate + Part(5) - skipped * (minutes - minutes / 10);
        frame += (long)Math.Round(seconds * frameRate);
        var tenMinutes = rate * 600 - skipped * 9;
        frame = ((frame % (tenMinutes * 144)) + tenMinutes * 144) % (tenMinutes * 144);
        if (drop)
        {
            var inBlock = frame % tenMinutes;
            frame += skipped * 9 * (frame / tenMinutes);
            if (inBlock >= rate * 60)
                frame += skipped * (1 + (inBlock - rate * 60) / (rate * 60 - skipped));
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"{frame / (rate * 3600) % 24:00}:{frame / (rate * 60) % 60:00}:{frame / rate % 60:00}{match.Groups[4].Value}{frame % rate:00}");
    }
}
