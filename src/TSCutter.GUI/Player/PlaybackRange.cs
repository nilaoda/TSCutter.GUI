namespace TSCutter.GUI.Player;

/// <summary>
/// 播放区间（时间轴秒数）。<paramref name="End"/> 为 null 时播到文件尾；<paramref name="EndExclusive"/> 为假时包含终点显示的画面，
/// 为真时止于该画面之前。
/// </summary>
public readonly record struct PlaybackRange(double Start, double? End = null, bool EndExclusive = false);
