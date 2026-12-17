using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Preview;

namespace TSCutter.GUI.Views;

// 导航条原地展开：弹出层盖住导航条及其上下各一行，中间一行与导航条重合，三行按阅读顺序连续排列。
public partial class MainWindow
{
    internal bool IsKeyFrameStripExpanded => KeyFrameStripPopup.IsOpen;

    private int KeyFrameStripRows => IsKeyFrameStripExpanded ? KeyFrameStripViewModel.ExpandedRows : 1;

    private void InitializeExpandedKeyFrameStrip()
    {
        // 窗口移动后弹出层不会跟随，布局改变后各行的数量也会变化，这些情况都直接收起。
        PositionChanged += (_, _) => CollapseKeyFrameStrip();
        KeyFrameStripView.SizeChanged += (_, _) => CollapseKeyFrameStrip();
    }

    // 导航条隐藏、视频关闭或开始播放时收起；这些属性的通知不一定代表值变化，按当前值判断。
    private void ExpandedKeyFrameStripViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsKeyFrameStripExpanded || sender is not MainWindowViewModel vm)
            return;
        if (e.PropertyName == nameof(MainWindowViewModel.KeyFrameStripThumbnailSize) ||
            e.PropertyName is nameof(MainWindowViewModel.IsKeyFrameStripVisible) or nameof(MainWindowViewModel.IsVideoInitialized)
                or nameof(MainWindowViewModel.IsPlaybackActive) &&
            (!vm.IsKeyFrameStripVisible || !vm.IsVideoInitialized || vm.IsPlaybackActive))
            CollapseKeyFrameStrip();
    }

    private void KeyFrameStripExpand_OnClick(object? sender, RoutedEventArgs e)
    {
        if (IsKeyFrameStripExpanded || KeyFrameStripView.Parent is not Control row || !KeyFrameStripView.IsEffectivelyVisible ||
            ViewModel.IsPlaybackActive)
            return;
        var border = KeyFrameStripPopupFrame.BorderThickness;
        // 弹出层比导航条所在的一行多出边框，中间一行与导航条逐像素重合，每行放下的画面数相同。
        KeyFrameStripPopupFrame.Width = row.Bounds.Width + border.Left + border.Right;
        KeyFrameStripPopup.HorizontalOffset = -border.Left;
        KeyFrameStripPopup.VerticalOffset = -border.Top - KeyFrameStripView.Layout.Height;
        KeyFrameStripPopup.IsOpen = true;
        SyncKeyFrameStripCapacity();
    }

    private void KeyFrameStripCollapse_OnClick(object? sender, RoutedEventArgs e) => CollapseKeyFrameStrip();

    private void CollapseKeyFrameStrip()
    {
        if (IsKeyFrameStripExpanded)
            KeyFrameStripPopup.IsOpen = false;
    }

    private void KeyFrameStripPopup_OnClosed(object? sender, EventArgs e) => SyncKeyFrameStripCapacity();

    private bool HandleExpandedKeyFrameStripKey(KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !IsKeyFrameStripExpanded)
            return false;
        CollapseKeyFrameStrip();
        e.Handled = true;
        return true;
    }

    // 点击某个画面：收起并定位过去，与点击导航条相同。
    // 解码进行中时主窗口的遮罩挡住导航条，弹出层不在遮罩下，这时忽略点击，保持展开。
    private void KeyFrameStripExpanded_OnSeekRequested(object? sender, KeyFrameStripItem frame)
    {
        if (!MainTimeline.IsEffectivelyEnabled || ViewModel.IsDecoding || !ViewModel.CanTogglePreviewOptions)
            return;
        CollapseKeyFrameStrip();
        KeyFrameStrip_OnSeekRequested(sender, frame);
    }

    // 滚轮每格移动一行，展开层保持打开，内容随当前位置连续推进。
    private async void KeyFrameStripExpanded_OnWheelStepRequested(object? sender, int steps)
    {
        if (!MainTimeline.IsEffectivelyEnabled || steps == 0)
            return;
        try
        {
            await ViewModel.ScrollKeyFrameStripRowsAsync(Math.Sign(steps), KeyFrameStripView.VisibleCapacity);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
        }
    }
}
