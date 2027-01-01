using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace TSCutter.GUI.Services.Application;

/// <summary>
/// 自动检查到新版本后，等用户空下来再提示：主窗口在前台，没有其他窗口、播放或正在处理的任务，
/// 并且连续一段时间没有操作。打开了视频时等得更久，避免打断剪辑。
/// </summary>
internal sealed class UpdatePromptTiming
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan QuietPeriodWithVideo = TimeSpan.FromSeconds(30);

    private readonly Window _mainWindow;
    private readonly Func<IEnumerable<Window>> _windows;
    private readonly Func<bool> _isBusy;
    private readonly Func<bool> _hasVideo;
    private readonly TimeProvider _time;
    private long _lastActivity;

    public UpdatePromptTiming(Window mainWindow, Func<IEnumerable<Window>> windows, Func<bool> isBusy, Func<bool> hasVideo,
        TimeProvider? time = null)
    {
        _mainWindow = mainWindow;
        _windows = windows;
        _isBusy = isBusy;
        _hasVideo = hasVideo;
        _time = time ?? TimeProvider.System;
        _lastActivity = _time.GetTimestamp();
    }

    /// <summary>等到可以提示时返回 true；主窗口已关闭或 isCancelled 成立时返回 false。</summary>
    public async Task<bool> WaitAsync(Func<bool> isCancelled)
    {
        RoutedEvent[] inputs = [InputElement.PointerMovedEvent, InputElement.PointerPressedEvent,
            InputElement.PointerWheelChangedEvent, InputElement.KeyDownEvent];
        EventHandler<RoutedEventArgs> onInput = (_, _) => _lastActivity = _time.GetTimestamp();
        foreach (var input in inputs)
            _mainWindow.AddHandler(input, onInput, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        try
        {
            while (_mainWindow.IsVisible && !isCancelled())
            {
                if (IsQuiet())
                    return true;
                await Task.Delay(CheckInterval, _time);
            }
            return false;
        }
        finally
        {
            foreach (var input in inputs)
                _mainWindow.RemoveHandler(input, onInput);
        }
    }

    internal bool IsQuiet()
    {
        // 忙碌结束后重新计时，不在刚载入视频或刚关闭对话框时提示。
        if (!_mainWindow.IsActive || _windows().Any(window => window != _mainWindow && window.IsVisible) || _isBusy())
        {
            _lastActivity = _time.GetTimestamp();
            return false;
        }
        return _time.GetElapsedTime(_lastActivity) >= (_hasVideo() ? QuietPeriodWithVideo : QuietPeriod);
    }
}
