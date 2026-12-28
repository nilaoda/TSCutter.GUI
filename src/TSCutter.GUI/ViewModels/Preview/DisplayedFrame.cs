using TSCutter.GUI.Models.Preview;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>预览画面上显示的一帧在源文件中的位置，标记片段起止点时使用。</summary>
internal readonly record struct DisplayedFrame(long Position, long Pts, long Pts90k, double Time,
    PacketEndSignature EndSignature, DvdFrameAnchor Anchor)
{
    /// <summary>没有显示任何画面。</summary>
    public static DisplayedFrame Empty { get; } = new(-1, long.MinValue, long.MinValue, 0, default, default);

    public static DisplayedFrame From(DecodeResult result) => new(result.FramePosition, result.FramePts, result.FramePts90k,
        result.FrameTimestamp.TotalSeconds, result.FrameEndSignature, result.FrameAnchor);
}
