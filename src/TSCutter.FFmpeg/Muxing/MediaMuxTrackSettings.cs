using System;
using System.Linq;

namespace TSCutter.FFmpeg.Muxing;

/// <summary>
/// 混流时对单条轨道的设置规则：语言、标题、时间偏移与默认标记。桌面端混流窗口、命令行 remux 与混流引擎的检查共用这些规则。
/// </summary>
public static class MediaMuxTrackSettings
{
    /// <summary>时间偏移的上限（毫秒）：正负各一天。</summary>
    public const decimal MaximumOffsetMilliseconds = 86_400_000;

    /// <summary>
    /// 用户填写的语言：去掉首尾空白并转成小写。留空表示不写语言，否则须是三个 ASCII 字母；无效时返回 null。
    /// </summary>
    public static string? NormalizeLanguage(string? language)
    {
        var value = (language ?? "").Trim().ToLowerInvariant();
        return value.Length == 0 || value.Length == 3 && value.All(char.IsAsciiLetterLower) ? value : null;
    }

    /// <summary>标题去掉首尾空白。</summary>
    public static string NormalizeTitle(string? title) => (title ?? "").Trim();

    /// <summary>轨道能否按给定毫秒数偏移：绝对值不超过上限；附件与封面没有时间，只能为 0。</summary>
    public static bool CanOffset(MediaMuxStream stream, decimal milliseconds) =>
        Math.Abs(milliseconds) <= MaximumOffsetMilliseconds && (milliseconds == 0 || stream.IsTimed);

    /// <summary>默认标记按轨道类型互斥：把一条轨道设为默认时，与它同类型的其他轨道不再默认。</summary>
    public static bool SharesDefault(MediaMuxStream first, MediaMuxStream second) => first.Type == second.Type;
}
