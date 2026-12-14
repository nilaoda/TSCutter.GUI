using System;
using System.Collections.Generic;

namespace TSCutter.Core.Media;

// 缩略图与截图共用的取点规则，单位为秒。
public static class SamplingPoints
{
    /// <summary>把时长等分为 count 份并取每份中点，首点不会固定落在 0 秒。</summary>
    public static List<double> Uniform(double totalSeconds, int count)
    {
        var points = new List<double>(Math.Max(0, count));
        if (count <= 0 || totalSeconds <= 0)
            return points;
        var step = totalSeconds / count;
        for (var i = 0; i < count; i++)
            points.Add(Math.Min(step * (i + 0.5), totalSeconds));
        return points;
    }

    /// <summary>从 0 秒起每隔 stepSeconds 取一点，只取早于时长的点，最多 maxCount 个。</summary>
    public static List<double> Interval(double totalSeconds, double stepSeconds, int maxCount = int.MaxValue)
    {
        var points = new List<double>();
        if (stepSeconds <= 0 || totalSeconds <= 0)
            return points;
        for (var i = 0; i < maxCount; i++)
        {
            var seconds = i * stepSeconds;
            if (seconds >= totalSeconds)
                break;
            points.Add(seconds);
        }
        return points;
    }
}
