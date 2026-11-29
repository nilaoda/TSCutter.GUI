using System;
using Avalonia;
using Avalonia.Controls;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.Views;

public partial class MainWindow
{
    private void OnInitialVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property != IsVisibleProperty || !IsVisible)
            return;
        PropertyChanged -= OnInitialVisibilityChanged;
        if (WebUiSession.Current is not null || WindowState != WindowState.Normal)
            return;

        // 与居中定位使用同一块屏幕；可用区域排除任务栏，尺寸换算为逻辑像素。
        var screen = Screens.ScreenFromPoint(Position) ?? Screens.Primary;
        if (screen is null)
            return;
        var decorations = default(Size);
        if (PlatformImpl is { } platform && platform.FrameSize is { } outer)
        {
            var client = platform.ClientSize;
            decorations = new Size(Math.Max(0, outer.Width - client.Width), Math.Max(0, outer.Height - client.Height));
        }
        var requested = new Size(Math.Max(Width, MinWidth), Math.Max(Height, MinHeight));
        var fitted = FitInitialClientSize(requested, screen.WorkingArea.Size, screen.Scaling, decorations);

        // 最小尺寸也受可用区域约束，避免高缩放比例下被最小尺寸重新撑出屏幕。
        MinWidth = Math.Min(MinWidth, fitted.Width);
        MinHeight = Math.Min(MinHeight, fitted.Height);
        Width = fitted.Width;
        Height = fitted.Height;
    }

    internal static Size FitInitialClientSize(Size requested, PixelSize workingArea, double scaling, Size decorations)
    {
        if (workingArea.Width <= 0 || workingArea.Height <= 0 || !double.IsFinite(scaling) || scaling <= 0)
            return requested;
        // 宽高表示客户区，原生标题栏和边框需要在可用区域中单独预留。
        var width = Math.Max(1, Math.Floor(workingArea.Width / scaling - Math.Max(0, decorations.Width)));
        var height = Math.Max(1, Math.Floor(workingArea.Height / scaling - Math.Max(0, decorations.Height)));
        return new Size(Math.Min(requested.Width, width), Math.Min(requested.Height, height));
    }
}
