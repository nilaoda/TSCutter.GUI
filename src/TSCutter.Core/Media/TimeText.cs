using System.Globalization;

namespace TSCutter.Core.Media;

/// <summary>命令行与 MCP 工具共用的时刻写法。</summary>
public static class TimeText
{
    /// <summary>
    /// 时刻：十进制秒数，或 [时:]分:秒[.小数]（例如 01:02:03.500、12:30）；不受界面语言影响，不能为负。
    /// 写出小时时分钟须小于 60，秒总须小于 60。
    /// </summary>
    public static bool TryParse(string value, out double seconds)
    {
        seconds = 0;
        var parts = value.Split(':');
        if (parts.Length == 1)
            return double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out seconds) &&
                   double.IsFinite(seconds);
        if (parts.Length > 3 ||
            !double.TryParse(parts[^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var second) ||
            second >= 60 || parts[^1].Length == 0)
            return false;
        long hours = 0;
        if (!long.TryParse(parts[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ||
            parts.Length == 3 && (minutes >= 60 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours)))
            return false;
        seconds = hours * 3600.0 + minutes * 60.0 + second;
        return double.IsFinite(seconds);
    }
}
