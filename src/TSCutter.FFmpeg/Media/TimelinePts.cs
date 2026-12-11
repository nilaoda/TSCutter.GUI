namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 视频包时间戳能否放上预览与剪辑的时间轴。
/// FFmpeg 读取 TS 时按 33 位回绕展开时间戳：文件开头离回绕点不到 60 秒时，回绕前的时间戳减去 2^33 成为负数，
/// 之后的时间戳保持原值，整条时间轴单调连续，定位也在同一时间域内进行；因此 TS 的负时间戳是有效画面。
/// 其他容器的负时间戳是编辑列表裁掉的前置画面，不放上时间轴。
/// </summary>
public static class TimelinePts
{
    /// <summary>FFmpeg 表示无时间戳的值（AV_NOPTS_VALUE）。</summary>
    public const long None = long.MinValue;

    public static bool IsUsable(long pts, bool transportStream) =>
        pts != None && (pts >= 0 || transportStream);
}
