using System;

namespace TSCutter.Core.Media;

/// <summary>时间轴时长：取视频流时长，流没有时长时取容器估算的时长（以微秒计）。</summary>
public static class TimelineDuration
{
    private const double MicrosecondsPerSecond = 1_000_000;

    /// <summary>返回秒数与对应的流时间基单位数；时间基无效或两者都没有时返回 0。</summary>
    public static (double Seconds, long StreamPts) Resolve(long streamDuration, int timeBaseNumerator,
        int timeBaseDenominator, long containerDuration)
    {
        if (timeBaseNumerator <= 0 || timeBaseDenominator <= 0)
            return default;

        if (streamDuration > 0)
            return (streamDuration * timeBaseNumerator / (double)timeBaseDenominator, streamDuration);

        if (containerDuration <= 0)
            return default;

        // 部分异常 TS 缺少视频流时长，此时使用 FFmpeg 已估算出的容器时长作为回退。
        var seconds = containerDuration / MicrosecondsPerSecond;
        var pts = (long)Math.Round(seconds * timeBaseDenominator / timeBaseNumerator, MidpointRounding.AwayFromZero);
        return (seconds, pts);
    }
}
