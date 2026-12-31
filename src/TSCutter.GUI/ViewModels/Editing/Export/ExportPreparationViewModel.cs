using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>打开导出窗口前的检查与确认：逐行刷新、节目表、时间戳和磁盘空间。</summary>
public sealed partial class ExportPreparationViewModel : ObservableObject
{
    private readonly IEditorContext context;
    private readonly IDialogService dialogs;
    private readonly CutModeViewModel cutMode;
    private readonly INotifyPropertyChanged owner;
    private CancellationTokenSource? timestampCancellation;
    private VideoInstance? gradualRefreshWarnedVideo;

    /// <param name="owner">发起导出的窗口，进度与提示都以它为所属窗口；为 null 时是主窗口。</param>
    internal ExportPreparationViewModel(IEditorContext context, IDialogService dialogs, CutModeViewModel cutMode,
        INotifyPropertyChanged? owner = null)
    {
        this.context = context;
        this.dialogs = dialogs;
        this.cutMode = cutMode;
        this.owner = owner ?? context;
    }

    [ObservableProperty]
    public partial bool IsCheckingTimestamps { get; set; }

    /// <summary>检查持续一小段时间后才显示进度，避免闪现。</summary>
    [ObservableProperty]
    public partial bool ShowProgress { get; set; }

    [RelayCommand]
    internal void Cancel() => timestampCancellation?.Cancel();

    /// <summary>
    /// 依次确认逐行刷新提示、节目表和时间戳的处理方式；用户取消、检查失败或任务已过期时返回 false。
    /// </summary>
    /// <param name="isCurrent">任务对应的片段与设置是否仍未改变。</param>
    /// <param name="clips">节目表提示中列出的片段；为 null 时列出文件名。</param>
    internal async Task<bool> PrepareAsync(OutputWindowViewModel output, Func<bool> isCurrent,
        IReadOnlyList<string>? clips = null) =>
        await ConfirmGradualRefreshAsync() && await PrepareSourcesAsync(output, isCurrent, clips);

    /// <summary>确认节目表和时间戳的处理方式。</summary>
    internal async Task<bool> PrepareSourcesAsync(OutputWindowViewModel output, Func<bool> isCurrent,
        IReadOnlyList<string>? clips = null) =>
        await PrepareProgramTablesAsync(output, isCurrent, clips) && await PrepareTimestampsAsync(output, isCurrent);

    /// <summary>执行较慢的准备工作，超过显示延迟后才弹出进度窗口。</summary>
    internal async Task<T> RunAsync<T>(Func<IProgress<ExportPreparationProgress>, CancellationToken, Task<T>> operation,
        Func<bool>? isCurrent = null, string? caption = null, bool canCancel = true)
    {
        var progressViewModel = dialogs.CreateViewModel<ExportPreparationWindowViewModel>();
        if (caption is not null) progressViewModel.Caption = caption;
        progressViewModel.CanCancel = canCancel;
        progressViewModel.ProgressOwner = owner;
        using var cancellation = new CancellationTokenSource();
        using var delayCancellation = new CancellationTokenSource();
        progressViewModel.CancelOperation = cancellation.Cancel;
        var work = operation(progressViewModel, cancellation.Token);
        progressViewModel.Operation = work;
        try
        {
            // 快速完成时不创建窗口；同一任务只判断一次，避免进度窗口反复闪现。
            await Task.WhenAny(work, Task.Delay(ExportPreparationWindowViewModel.DisplayDelay, delayCancellation.Token));
            if (!work.IsCompleted && (isCurrent?.Invoke() ?? true))
                await dialogs.ShowDialogAsync(owner, progressViewModel);
            return await work;
        }
        finally
        {
            delayCancellation.Cancel();
            if (!work.IsCompleted)
            {
                cancellation.Cancel();
                try { await work; } catch { }
            }
            progressViewModel.CancelOperation = null;
        }
    }

    /// <summary>
    /// 逐行刷新码流没有完整关键帧：关键帧剪辑的输出从恢复点开始，开头几秒在任何播放器中都可能花屏。
    /// 智能剪辑的开头由预滚解码后重新编码，不会花屏，不提示。每个打开的文件只提示一次；取消则不导出。
    /// </summary>
    private async Task<bool> ConfirmGradualRefreshAsync()
    {
        if (context.Video is not { UsesGradualRefresh: true } video || cutMode.UsesFrameAccurate ||
            ReferenceEquals(gradualRefreshWarnedVideo, video))
            return true;
        if (!await MainWindowMessages.ConfirmAsync(LocalizationManager.Instance.String_Export_GradualRefreshWarning))
            return false;
        gradualRefreshWarnedVideo = video;
        return true;
    }

    internal async Task<bool> PrepareProgramTablesAsync(OutputWindowViewModel output, Func<bool> isCurrent,
        IReadOnlyList<string>? clips = null)
    {
        try
        {
            var missing = await RunAsync(output.FindMissingProgramTablesAsync, isCurrent);
            if (!isCurrent()) return false;
            var choice = ProgramTablesChoice.Keep;
            if (missing.Count > 0)
            {
                var warning = dialogs.CreateViewModel<TsExportWarningViewModel>();
                warning.FileNames = clips ?? missing.Select(path => Path.GetFileName(path)).ToArray();
                warning.SetWarnings(output.ProgramTableWarnings);
                await dialogs.ShowDialogAsync(owner, warning);
                choice = warning.Choice;
            }
            if (choice == ProgramTablesChoice.Cancel || !isCurrent()) return false;
            output.SetProgramTableChoice(missing, choice);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception exception)
        {
            await ShowErrorAsync(exception, isCurrent);
            return false;
        }
    }

    private async Task<bool> PrepareTimestampsAsync(OutputWindowViewModel output, Func<bool> isCurrent)
    {
        if (!isCurrent() || timestampCancellation is not null)
            return false;
        using var cancellation = new CancellationTokenSource();
        timestampCancellation = cancellation;
        try
        {
            var sources = await CheckTimestampsAsync(output.FindTimestampNormalizationSourcesAsync, cancellation.Token);
            if (!isCurrent())
                return false;
            if (sources.Count > 0)
            {
                var warning = dialogs.CreateViewModel<TsTimestampWarningViewModel>();
                warning.FileNames = sources.Select(path => Path.GetFileName(path)).ToArray();
                await dialogs.ShowDialogAsync(owner, warning);
                cancellation.Token.ThrowIfCancellationRequested();
                if (warning.DialogResult != true || !isCurrent())
                    return false;
            }
            output.SetTimestampNormalizationChoice(sources);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception exception)
        {
            await ShowErrorAsync(exception, isCurrent);
            return false;
        }
        finally
        {
            timestampCancellation = null;
        }
    }

    private async Task ShowErrorAsync(Exception exception, Func<bool> isCurrent)
    {
        if (isCurrent())
            await WindowMessages.ShowAsync(owner, ExportErrorText.Format(exception), LocalizationManager.Instance.String_Error,
                MessageBoxIcon.Error);
    }

    internal async Task<IReadOnlyList<string>> CheckTimestampsAsync(
        Func<CancellationToken, Task<IReadOnlyList<string>>> check, CancellationToken token)
    {
        IsCheckingTimestamps = true;
        var loadingTimer = DispatcherTimer.RunOnce(() => ShowProgress = true, TimeSpan.FromMilliseconds(250));
        try
        {
            var result = await check(token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            loadingTimer.Dispose();
            ShowProgress = false;
            IsCheckingTimestamps = false;
        }
    }

    /// <summary>
    /// 打开导出窗口前检查目标磁盘的剩余空间；空间足够或无法判断时不打扰用户。
    /// 没有字节位置的来源按当前视频的时长估算，其他来源（如队列中别的文件）无法估算时跳过。
    /// </summary>
    internal Task<bool> ConfirmSpaceAsync(OutputWindowViewModel output, Func<bool> isCurrent)
    {
        var videoPath = context.VideoPath;
        var duration = context.DurationMax;
        double? SourceDuration(string path) =>
            duration > 0 && !string.IsNullOrEmpty(videoPath) && MediaFileUtil.PathsEqual(path, videoPath) ? duration : null;
        return ExportSpaceWarningViewModel.ConfirmAsync(dialogs, owner, output.DescribeSpaceTasks(), SourceDuration, isCurrent);
    }
}
