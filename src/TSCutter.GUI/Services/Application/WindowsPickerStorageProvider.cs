using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace TSCutter.GUI.Services.Application;

// Windows IFileDialog 在所属窗口的 UI 线程上创建和显示。Show 自带模态消息循环，界面照常刷新；
// 对话框与所属窗口同属一个线程，刚关闭的模态窗口留下的激活、焦点和清理工作按顺序处理，
// 不会与另一线程上的对话框交错，导致所属窗口已被禁用而对话框始终不出现。
internal sealed class WindowsPickerStorageProvider(IStorageProvider inner, TopLevel owner) : IStorageProvider
{
    internal static void Install()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var previous = AvaloniaLocator.Current.GetService<IStorageProviderFactory>();
        AvaloniaLocator.CurrentMutable.Bind<IStorageProviderFactory>().ToConstant(new Factory(previous));
    }

    private sealed class Factory(IStorageProviderFactory? previous) : IStorageProviderFactory
    {
        public IStorageProvider CreateProvider(TopLevel topLevel)
        {
            var provider = previous?.CreateProvider(topLevel)
                ?? topLevel.PlatformImpl?.TryGetFeature(typeof(IStorageProvider)) as IStorageProvider;
            return provider?.GetType().FullName == "Avalonia.Win32.Win32StorageProvider"
                ? new WindowsPickerStorageProvider(provider, topLevel) : provider!;
        }
    }

    public bool CanOpen => inner.CanOpen;
    public bool CanSave => inner.CanSave;
    public bool CanPickFolder => inner.CanPickFolder;
    public Task<IReadOnlyList<IStorageFile>> OpenFilePickerAsync(FilePickerOpenOptions options) =>
        ShowAsync(() => inner.OpenFilePickerAsync(options));
    public Task<IStorageFile?> SaveFilePickerAsync(FilePickerSaveOptions options) =>
        ShowAsync(() => inner.SaveFilePickerAsync(options));
    public Task<SaveFilePickerResult> SaveFilePickerWithResultAsync(FilePickerSaveOptions options) =>
        ShowAsync(() => inner.SaveFilePickerWithResultAsync(options));
    public Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerAsync(FolderPickerOpenOptions options) =>
        ShowAsync(() => inner.OpenFolderPickerAsync(options));
    public Task<IStorageBookmarkFile?> OpenFileBookmarkAsync(string bookmark) => inner.OpenFileBookmarkAsync(bookmark);
    public Task<IStorageBookmarkFolder?> OpenFolderBookmarkAsync(string bookmark) => inner.OpenFolderBookmarkAsync(bookmark);
    public Task<IStorageFile?> TryGetFileFromPathAsync(Uri path) => inner.TryGetFileFromPathAsync(path);
    public Task<IStorageFolder?> TryGetFolderFromPathAsync(Uri path) => inner.TryGetFolderFromPathAsync(path);
    public Task<IStorageFolder?> TryGetWellKnownFolderAsync(WellKnownFolder folder) => inner.TryGetWellKnownFolderAsync(folder);

    private Task<T> ShowAsync<T>(Func<Task<T>> show) => RunPickerAsync(async () =>
    {
        using var gate = OperatingSystem.IsWindows()
            ? PickerDispatcherGate.Enter(owner.TryGetPlatformHandle()?.Handle ?? 0) : null;
        return await show();
    });

    internal static Task<T> RunPickerAsync<T>(Func<Task<T>> show) =>
        Task.Factory.StartNew(show, CancellationToken.None, TaskCreationOptions.DenyChildAttach, PickerScheduler.Instance).Unwrap();

    private sealed class PickerScheduler : TaskScheduler
    {
        internal static readonly PickerScheduler Instance = new();

        // Avalonia 的选择器通过当前调度器创建 LongRunning 任务显示对话框，这里同样排到 UI 线程。
        // 总是排队而不在调用处直接执行，让触发它的点击、按键等输入处理先结束。
        protected override void QueueTask(Task task) => Dispatcher.UIThread.Post(() => TryExecuteTask(task));

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }
}
