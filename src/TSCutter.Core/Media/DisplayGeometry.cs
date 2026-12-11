using System;

namespace TSCutter.Core.Media;

// 非方形像素帧换算为方形显示像素：宽度按采样宽高比伸缩，高度保持编码高度。
public static class DisplayGeometry
{
    public static bool RequiresSampleAspectRatioCorrection(int numerator, int denominator) =>
        numerator > 0 && denominator > 0 && numerator != denominator;

    /// <summary>编码尺寸按采样宽高比换算后的显示尺寸；编码尺寸无效时返回 (0, 0)。</summary>
    public static (int Width, int Height) CalculateDisplayPixelSize(
        int codedWidth, int codedHeight, int numerator, int denominator)
    {
        if (codedWidth <= 0 || codedHeight <= 0)
            return (0, 0);
        if (!RequiresSampleAspectRatioCorrection(numerator, denominator))
            return (codedWidth, codedHeight);

        var displayWidth = codedWidth * (double)numerator / denominator;
        if (!double.IsFinite(displayWidth) || displayWidth <= 0 || displayWidth > int.MaxValue)
            return (codedWidth, codedHeight);
        return (Math.Max(1, (int)Math.Round(displayWidth)), codedHeight);
    }

    /// <summary>
    /// 保持源图高度、按显示宽高比得到的方形像素宽度。无需校正或尺寸无效时返回源宽度。
    /// </summary>
    public static int CorrectedWidth(
        int sourceWidth, int sourceHeight, int displayWidth, int displayHeight, bool requiresCorrection)
    {
        if (!requiresCorrection || sourceWidth <= 0 || sourceHeight <= 0 || displayWidth <= 0 || displayHeight <= 0)
            return sourceWidth;
        var corrected = (int)Math.Round(sourceHeight * (displayWidth / (double)displayHeight));
        return corrected > 0 ? corrected : sourceWidth;
    }
}
