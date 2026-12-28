using System;
using System.Globalization;
using TSCutter.Core.Media;

namespace TSCutter.Core.Discs;

/// <summary>
/// DVD 中的一帧：所在位置附近某个关键帧压缩包的签名，加上该帧相对这个关键帧的 PTS 偏移。
/// dvdvideo 每次定位都以目标时间重建时间戳，同一帧在不同次读取中的 PTS 不同；关键帧签名与帧间距不随定位变化。
/// </summary>
internal readonly record struct DvdFrameAnchor(PacketEndSignature Key, long Offset)
{
    public bool IsValid => Key.IsValid;

    /// <summary>文本形式为关键帧签名，偏移不为 0 时在后面加“|偏移”；只有签名的文本即关键帧本身。</summary>
    public string? ToTextOrNull() => !IsValid ? null
        : Offset == 0 ? Key.ToText() : $"{Key.ToText()}|{Offset.ToString(CultureInfo.InvariantCulture)}";

    public static bool TryParse(string? text, out DvdFrameAnchor anchor)
    {
        anchor = default;
        if (string.IsNullOrEmpty(text))
            return false;
        var separator = text.IndexOf('|');
        var offset = 0L;
        if (separator >= 0 && !long.TryParse(text.AsSpan(separator + 1), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out offset))
            return false;
        if (!PacketEndSignature.TryParse(separator >= 0 ? text[..separator] : text, out var key))
            return false;
        anchor = new DvdFrameAnchor(key, offset);
        return true;
    }
}
