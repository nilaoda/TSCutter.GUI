using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel
{
    internal ExportQueueWindowViewModel? ExportQueueWindow { get; private set; }

    internal bool IsExportingQueue => ExportQueueWindow is { IsExporting: true };

    [RelayCommand]
    private void OpenExportQueue()
    {
        if (ExportQueueWindow is { IsClosed: false } existing)
        {
            _dialogService.Activate(existing);
            return;
        }

        ExportQueueWindow = new ExportQueueWindowViewModel(this, _dialogService, _configService, CutMode, ExportQueue);
        _dialogService.Show(null, ExportQueueWindow);
    }

    internal Task StopQueueExportAsync() => ExportQueueWindow?.StopAsync() ?? Task.CompletedTask;

    /// <summary>队列属于主窗口中的工程，主窗口关闭后队列窗口也关闭。</summary>
    internal void CloseExportQueue()
    {
        ExportQueue.HideAdded();
        if (ExportQueueWindow is { IsClosed: false } window)
            _dialogService.Close(window);
    }
}
