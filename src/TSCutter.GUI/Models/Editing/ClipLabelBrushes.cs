using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace TSCutter.GUI.Models.Editing;

/// <summary>片段颜色标签在界面中的画刷；可用的颜色名见 <see cref="ClipLabels"/>。</summary>
public static class ClipLabelBrushes
{
    private static readonly IBrush Blue = new ImmutableSolidColorBrush(Color.Parse("#4285D4"));
    private static readonly IBrush Green = new ImmutableSolidColorBrush(Color.Parse("#47A878"));
    private static readonly IBrush Amber = new ImmutableSolidColorBrush(Color.Parse("#D59B32"));
    private static readonly IBrush Red = new ImmutableSolidColorBrush(Color.Parse("#D95E62"));
    private static readonly IBrush Purple = new ImmutableSolidColorBrush(Color.Parse("#A079CD"));
    public static IBrush Brush(string? color) => color switch
    {
        "blue" => Blue,
        "green" => Green,
        "amber" => Amber,
        "red" => Red,
        "purple" => Purple,
        _ => Brushes.Transparent
    };
}
