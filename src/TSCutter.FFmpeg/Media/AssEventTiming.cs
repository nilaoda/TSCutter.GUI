using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 裁剪 ASS 字幕时改写动画标签的时间。\move、\fad、\t 与卡拉 OK 的时间相对字幕的起点，省略时取整条字幕的时长，
/// 裁剪后按原来的时长写明，再减去起点去掉的部分，剩余时间内的画面与裁剪前相同。
/// 效果字段的滚动与横幅没有可以改写的起点，保持原样。
/// </summary>
internal static partial class AssEventTiming
{
    /// <summary>
    /// 数据为 Matroska 中的一条字幕，前 8 个字段之后是正文。<paramref name="cut"/> 是起点去掉的毫秒数，
    /// <paramref name="duration"/> 是裁剪前的时长；没有需要改写的标签时返回 null。
    /// </summary>
    public static byte[]? Clip(ReadOnlySpan<byte> data, long cut, long duration)
    {
        // 标签都是 ASCII，按单字节编码转换时其他文字的字节保持不变。
        var text = Encoding.Latin1.GetString(data);
        var body = 0;
        for (var field = 0; field < 8; field++)
        {
            body = text.IndexOf(',', body) + 1;
            if (body == 0)
                return null;
        }
        var karaokeShifted = cut == 0;
        var result = Block().Replace(text[body..], block =>
        {
            var tags = Move().Replace(block.Value, match => ShiftMove(match, cut, duration));
            tags = Fade().Replace(tags, match => ShiftFade(match, cut, duration));
            tags = Transform().Replace(tags, match => ShiftTransform(match, cut, duration));
            if (cut == 0)
                return tags;
            tags = KaraokeStart().Replace(tags, match => TryRead(match.Groups[1].Value, out var start)
                ? $@"\kt{Centiseconds(start * 10 - cut)}" : match.Value);
            // 音节时长逐个累加，在第一个音节之前补一个负的时长，后面的音节整体提前。
            return karaokeShifted ? tags : Karaoke().Replace(tags, match =>
            {
                karaokeShifted = true;
                return $@"\k{Centiseconds(-cut)}{match.Value}";
            }, 1);
        });
        return result == text[body..] ? null : Encoding.Latin1.GetBytes(text[..body] + result);
    }

    private static string ShiftMove(Match match, long cut, long duration)
    {
        var values = match.Groups[1].Value.Split(',');
        double start = 0, end = 0;
        if (values.Length != 4 && (values.Length != 6 || !TryRead(values[4], out start) || !TryRead(values[5], out end)))
            return match.Value;
        if (start > end)
            (start, end) = (end, start);
        if (start <= 0 && end <= 0)
            (start, end) = (0, duration);
        // 两个时间都不大于 0 表示整条字幕的时长；起点之前已经移动完的停在终点。
        return end <= cut
            ? $@"\move({values[2]},{values[3]},{values[2]},{values[3]})"
            : $@"\move({string.Join(',', values.Take(4))},{Number(start - cut)},{Number(end - cut)})";
    }

    private static string ShiftFade(Match match, long cut, long duration)
    {
        var values = match.Groups[1].Value.Split(',');
        var numbers = new double[values.Length];
        for (var i = 0; i < values.Length; i++)
            if (!TryRead(values[i], out numbers[i]))
                return match.Value;
        // 两个参数是淡入与淡出的时长，七个参数是三个透明度与四个时间；首尾时间都为 -1 时与两个参数的含义相同。
        var full = numbers.Length switch
        {
            2 => [255, 0, 255, -1, numbers[0], numbers[1], -1],
            7 => numbers,
            _ => null
        };
        if (full is null)
            return match.Value;
        if (full[3] == -1 && full[6] == -1)
            (full[3], full[5], full[6]) = (0, duration - full[5], duration);
        return $@"\fade({string.Join(',', full.Select((value, i) => Number(i < 3 ? value : value - cut)))})";
    }

    private static string ShiftTransform(Match match, long cut, long duration)
    {
        // 样式标签之前依次是起止时间与加速度，可以只写时间、只写加速度或都不写。
        var values = match.Groups[1].Value.Split(',')[..^1];
        double start = 0, end = 0;
        if (values.Length > 3 || values.Length >= 2 && (!TryRead(values[0], out start) || !TryRead(values[1], out end)))
            return match.Value;
        if (end == 0)
            end = duration;
        // 结束时间为 0 表示整条字幕的时长；恰好在起点变化完的改为更早结束。
        var shiftedEnd = Number(end - cut) is "0" ? "-1" : Number(end - cut);
        var acceleration = values.Length is 1 or 3 ? values[^1] + "," : "";
        return $@"\t({Number(start - cut)},{shiftedEnd},{acceleration}";
    }

    private static bool TryRead(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static string Number(double milliseconds) => Math.Round(milliseconds).ToString("0", CultureInfo.InvariantCulture);
    private static string Centiseconds(double milliseconds) => (milliseconds / 10).ToString("0.#", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex Block();
    [GeneratedRegex(@"\\move\s*\(([^()\\]*)\)")]
    private static partial Regex Move();
    [GeneratedRegex(@"\\fade?\s*\(([^()\\]*)\)")]
    private static partial Regex Fade();
    [GeneratedRegex(@"\\t\s*\(((?:[^()\\,]*,)*)(?=\s*\\)")]
    private static partial Regex Transform();
    [GeneratedRegex(@"\\kt\s*([-+.\d]+)")]
    private static partial Regex KaraokeStart();
    [GeneratedRegex(@"\\(?:k[oft]?|K)(?![A-Za-z])")]
    private static partial Regex Karaoke();
}
