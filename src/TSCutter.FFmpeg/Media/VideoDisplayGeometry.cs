using TSCutter.Core.Media;

namespace TSCutter.FFmpeg.Media;

// 采样宽高比依次取帧、编码参数、流上的有效值，再换算方形显示像素尺寸。
public static class VideoDisplayGeometry
{
    public static (int Width, int Height, bool RequiresCorrection) Resolve(Frame frame, MediaStream stream)
    {
        var sampleAspectRatio = frame.SampleAspectRatio;
        if (sampleAspectRatio.num <= 0 || sampleAspectRatio.den <= 0)
            sampleAspectRatio = stream.Codecpar?.SampleAspectRatio ?? default;
        if (sampleAspectRatio.num <= 0 || sampleAspectRatio.den <= 0)
            sampleAspectRatio = stream.SampleAspectRatio;
        var (width, height) = DisplayGeometry.CalculateDisplayPixelSize(
            frame.Width, frame.Height, sampleAspectRatio.num, sampleAspectRatio.den);
        return (width, height,
            DisplayGeometry.RequiresSampleAspectRatioCorrection(sampleAspectRatio.num, sampleAspectRatio.den));
    }
}
