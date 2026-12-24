using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Media;
using TSCutter.GUI.ViewModels.TransportStream.Analysis;
using TSCutter.GUI.ViewModels.TransportStream.Processing;
using TSCutter.GUI.ViewModels.TransportStream.Repair;

namespace TSCutter.GUI.ViewModels.Application;

/// <summary>打开各个独立工具窗口的命令，主菜单与工具栏共用。</summary>
/// <param name="owner">选择文件时作为对话框所属窗口的视图模型。</param>
/// <param name="canUseCurrentFile">当前打开的文件能否直接交给工具使用。</param>
public sealed partial class ToolWindowsViewModel(IDialogService dialogs, INotifyPropertyChanged owner, Func<bool> canUseCurrentFile)
{
    // 顶部菜单不传路径，继续选择文件；工具栏传入当前路径，直接创建独立工具窗口。
    private async Task<string?> ResolveTsToolFileAsync(string? filePath, string title, bool standardOnly = false)
    {
        if (filePath is not null)
        {
            if (!canUseCurrentFile() || !File.Exists(filePath))
                return null;
        }
        else
        {
            var settings = new OpenFileDialogSettings
            {
                Title = title,
                Filters = [new(LocalizationManager.Instance.String_TsFiles, ["ts", "m2ts", "mts", "m2t", "mpegts"])]
            };
            var result = await dialogs.ShowOpenFilesAtImportFolderAsync(owner, settings);
            filePath = result.FirstOrDefault()?.LocalPath;
        }
        if (standardOnly && filePath is not null)
        {
            try
            {
                var layout = await Task.Run(() => TsPacketLayout.Detect(filePath));
                if (layout.PacketSize != 0) layout.RequireSupported(standardOnly: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                await MainWindowMessages.ShowAsync(exception.Message, LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
                return null;
            }
        }
        return filePath;
    }

    [RelayCommand]
    private async Task RawCutterClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_OpenTsFile);
        if (filePath is null) return;

        var dialogViewModel = dialogs.CreateViewModel<RawCutterWindowViewModel>();
        try
        {
            await dialogViewModel.InitializeAsync(filePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            dialogViewModel.OnClosed();
            await MainWindowMessages.ShowAsync(exception.Message, "TSCutter", MessageBoxIcon.Error);
            return;
        }

        // 工具窗口需要与主窗口自由切换前后层级，因此不设置 Owner；文件选择框等
        // 真正的对话框仍继续以主窗口为 Owner。
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsCheckClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsCheck_OpenFile);
        if (filePath is null) return;

        var dialogViewModel = dialogs.CreateViewModel<TsCheckWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private void TsBatchCheckClick()
    {
        var dialogViewModel = dialogs.CreateViewModel<TsBatchCheckWindowViewModel>();
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsPacketViewerClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsPacketViewer_OpenFile);
        if (filePath is null) return;

        var dialogViewModel = dialogs.CreateViewModel<TsPacketViewerWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsFilterClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsFilter_OpenFile, standardOnly: true);
        if (filePath is null) return;

        var dialogViewModel = dialogs.CreateViewModel<TsFilterWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsServiceFilterClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsServiceFilter_OpenFile);
        if (filePath is null) return;

        var dialogViewModel = dialogs.CreateViewModel<TsServiceFilterWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsEsExtractorClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsEsExtractor_OpenFile);
        if (filePath is null) return;

        var dialogViewModel = dialogs.CreateViewModel<TsEsExtractorWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsRemuxClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsRemux_OpenFile, standardOnly: true);
        if (filePath is null) return;

        var dialogViewModel = dialogs.CreateViewModel<TsRemuxWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsTimelineRepairClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsTimelineRepair_OpenFile, standardOnly: true);
        if (filePath is null) return;

        var dialogViewModel = dialogs.CreateViewModel<TsTimelineRepairWindowViewModel>();
        dialogViewModel.Initialize(filePath);
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private void TsMultiSourceRepairClick()
    {
        var dialogViewModel = dialogs.CreateViewModel<TsMultiSourceRepairWindowViewModel>();
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private void MediaMuxClick()
    {
        var dialogViewModel = dialogs.CreateViewModel<MediaMuxWindowViewModel>();
        dialogs.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private void TsBinaryMergeClick()
    {
        var dialogViewModel = dialogs.CreateViewModel<TsBinaryMergeWindowViewModel>();
        dialogs.Show(null, dialogViewModel);
    }
}
