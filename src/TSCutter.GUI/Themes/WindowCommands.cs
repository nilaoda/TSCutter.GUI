using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Classic.CommonControls.Dialogs;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.Themes;

/// <summary>窗口操作统一经过 Closing 流程，保留取消和资源清理逻辑。</summary>
public static class WindowCommands
{
    private static readonly ConditionalWeakTable<Window, object> PendingCloses = new();

    public static IRelayCommand<Window> Close { get; } = new RelayCommand<Window>(window => window?.Close());

    /// <summary>任务运行时先确认关闭；确认前不取消任务，也不释放窗口状态。</summary>
    internal static void ConfirmBeforeClose(Window window, Func<bool> isBusy)
    {
        var approved = false;
        var prompting = false;
        window.DataContextChanged += (_, _) => approved = false;
        window.Closing += async (_, args) =>
        {
            if (args.Cancel || approved || !window.IsVisible)
                return;
            if (!prompting && !isBusy())
                return;
            args.Cancel = true;
            if (prompting)
                return;
            prompting = true;
            var context = window.DataContext;
            try
            {
                var result = await MessageBox.ShowDialog(window,
                    LocalizationManager.Instance.String_Window_ConfirmCloseBusy,
                    window.Title ?? LocalizationManager.Instance.String_Window_Close,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (result != MessageBoxResult.Yes || !window.IsVisible ||
                    !ReferenceEquals(context, window.DataContext))
                    return;
                // 任务取消后可能需要等待清理，后续的关闭请求沿用本次确认。
                approved = true;
                window.Close();
            }
            finally
            {
                prompting = false;
            }
        };
    }

    /// <summary>关闭请求被运行中的任务拦截时，等待取消及清理完成后继续关闭。</summary>
    internal static void CloseWhenIdle(Window window, INotifyPropertyChanged source, Func<bool> isBusy)
    {
        if (PendingCloses.TryGetValue(window, out _))
            return;

        PendingCloses.Add(window, new object());
        source.PropertyChanged += OnPropertyChanged;
        window.Closed += OnClosed;
        window.DataContextChanged += OnClosed;
        OnPropertyChanged(source, new PropertyChangedEventArgs(null));

        void OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (isBusy())
                return;

            Detach();
            // 等当前任务的 finally 和本次 Closing 事件结束后再发起关闭。
            Dispatcher.UIThread.Post(() =>
            {
                if (window.IsVisible && ReferenceEquals(window.DataContext, source))
                    window.Close();
            });
        }

        void OnClosed(object? sender, EventArgs args) => Detach();

        void Detach()
        {
            source.PropertyChanged -= OnPropertyChanged;
            window.Closed -= OnClosed;
            window.DataContextChanged -= OnClosed;
            PendingCloses.Remove(window);
        }
    }
}
