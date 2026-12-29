using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FileSystem;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.Utils.TransportStream.Analysis;
using TSCutter.GUI.Utils.TransportStream.Packets;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.Views.Editing;

namespace TSCutter.GUI.ViewModels.Editing;

public partial class RawCutterWindowViewModel : ViewModelBase, IModalDialogViewModel
{
    [ObservableProperty]
    public partial bool? DialogResult { get; set; }

    private readonly IDialogService _dialogService;
    public int PacketSize { get; private set; } = TsUtil.TsPacketSize;
    private string _extension = "ts";
    private bool _isOutputting; // 防止输出命令重入
    private CancellationTokenSource? _statusCts; // 状态消息自动消失计时
    private bool _syncingSlider; // 防止滑块与输入框循环同步
    private bool _isClosing;

    public RawCutterWindowViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;
        App.LocalizationService.LanguageChanged += OnLanguageChanged;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    private string _filePath = string.Empty;

    public string WindowTitle => $"{LocalizationManager.Instance.String_RawCutter_Title} - {Path.GetFileName(FilePath)}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncInfo))]
    private long _syncOffset;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PacketInfoStr))]
    private long _totalPackets;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileSizeStr))]
    private long _fileSize;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOffsetMode))]
    private bool _isPacketMode = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RangeInfoStr))]
    private long _startPacket;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RangeInfoStr))]
    private long _endPacket;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RangeInfoStr), nameof(SliderStart))]
    private long _startOffset;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RangeInfoStr), nameof(SliderEnd))]
    private long _endOffset;

    /// <summary>
    /// 输出状态消息，为空时不显示。设置后 2 秒自动清空。
    /// </summary>
    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public bool IsOffsetMode => !IsPacketMode;

    public string SyncInfo => $"Sync: {SyncOffset:N0} Byte";

    public string FileSizeStr => CommonUtil.FormatFileSize(FileSize);

    public string PacketInfoStr => TotalPackets.ToString("N0");

    public string RangeInfoStr => $"{StartOffset:N0} - {EndOffset:N0} ({CommonUtil.FormatFileSize(Math.Max(0, EndOffset - StartOffset + 1))})";

    /// <summary>
    /// Packet 模式 NumericUpDown 上限。
    /// </summary>
    public double PacketMax => Math.Max(0, TotalPackets - 1);

    /// <summary>
    /// 偏移模式 NumericUpDown 上限。
    /// </summary>
    public double OffsetMax => Math.Max(SyncOffset, FileSize - 1);

    /// <summary>
    /// 滑块范围最小值（始终为 SyncOffset）。
    /// </summary>
    public double SliderMin => SyncOffset;

    /// <summary>
    /// 滑块范围最大值（始终为 FileSize - 1）。
    /// </summary>
    public double SliderMax => Math.Max(0, FileSize - 1);

    /// <summary>
    /// 起始滑块值，双向同步 StartOffset。
    /// </summary>
    public double SliderStart
    {
        get => StartOffset;
        set
        {
            if (_syncingSlider) return;
            var v = (long)Math.Round(value);
            v = Math.Clamp(v, SyncOffset, Math.Max(SyncOffset, FileSize - 1));

            if (IsPacketMode)
            {
                var packet = Math.Min(OffsetToPacketIndex(v), EndPacket);
                v = TsUtil.PacketToOffset(packet, SyncOffset, PacketSize);
                _syncingSlider = true;
                StartPacket = packet;
                StartOffset = v;
                _syncingSlider = false;
                return;
            }

            if (v > SliderEnd) v = (long)SliderEnd;
            _syncingSlider = true;
            StartOffset = v;
            StartPacket = Math.Max(0, (v - SyncOffset) / PacketSize);
            _syncingSlider = false;
        }
    }

    /// <summary>
    /// 结束滑块值，双向同步 EndOffset。
    /// </summary>
    public double SliderEnd
    {
        get => EndOffset;
        set
        {
            if (_syncingSlider) return;
            var v = (long)Math.Round(value);
            v = Math.Clamp(v, SyncOffset, Math.Max(SyncOffset, FileSize - 1));

            if (IsPacketMode)
            {
                var packet = Math.Max(OffsetToPacketIndex(v), StartPacket);
                v = PacketEndOffset(packet);
                _syncingSlider = true;
                EndPacket = packet;
                EndOffset = v;
                _syncingSlider = false;
                return;
            }

            if (v < SliderStart) v = (long)SliderStart;
            _syncingSlider = true;
            EndOffset = v;
            EndPacket = Math.Min((v - SyncOffset) / PacketSize, Math.Max(0, TotalPackets - 1));
            _syncingSlider = false;
        }
    }

    public string StartPacketStr
    {
        get => StartPacket.ToString();
        set
        {
            if (long.TryParse(value, out var v) && v >= 0 && v < TotalPackets)
                StartPacket = v;
        }
    }

    public string EndPacketStr
    {
        get => EndPacket.ToString();
        set
        {
            if (long.TryParse(value, out var v) && v >= 0 && v < TotalPackets)
                EndPacket = v;
        }
    }

    public string StartOffsetStr
    {
        get => StartOffset.ToString();
        set
        {
            if (long.TryParse(value, out var v) && v >= 0 && v < FileSize)
                StartOffset = v;
        }
    }

    public string EndOffsetStr
    {
        get => EndOffset.ToString();
        set
        {
            if (long.TryParse(value, out var v) && v >= 0 && v < FileSize)
                EndOffset = v;
        }
    }

    /// <summary>
    /// Initializes the view model with the given TS file path.
    /// Must be called before displaying the window.
    /// </summary>
    public Task InitializeAsync(string filePath) => InitializeAsync(filePath, null);

    internal async Task InitializeAsync(string filePath, TsPacketRange? initialRange)
    {
        var (fileSize, layout) = await Task.Run(() =>
        {
            var size = new FileInfo(filePath).Length;
            var detected = TsPacketLayout.Detect(filePath);
            detected.RequireSupported();
            return (size, detected);
        });
        FilePath = filePath;
        FileSize = fileSize;
        PacketSize = layout.PacketSize;
        _extension = RemuxContainers.FileExtension(layout.Extension, filePath);
        SyncOffset = layout.PacketOffset;
        TotalPackets = Math.Max(0, (FileSize - SyncOffset) / PacketSize);
        OnPropertyChanged(nameof(PacketSize));

        var lastPacket = Math.Max(0, TotalPackets - 1);
        var startPacket = Math.Clamp(initialRange?.StartPacket ?? 0, 0, lastPacket);
        var endPacket = Math.Clamp(initialRange?.EndPacket ?? lastPacket, startPacket, lastPacket);

        // 联动入口直接设置包范围，避免逐个属性的回调在初始化期间互相覆盖预选值。
        _syncingSlider = true;
        IsPacketMode = true;
        StartPacket = startPacket;
        EndPacket = endPacket;
        StartOffset = TsUtil.PacketToOffset(startPacket, SyncOffset, PacketSize);
        EndOffset = PacketEndOffset(endPacket);
        _syncingSlider = false;
    }

    partial void OnStartPacketChanged(long value)
    {
        if (value < 0 || _syncingSlider) return;
        _syncingSlider = true;
        StartOffset = TsUtil.PacketToOffset(value, SyncOffset, PacketSize);
        _syncingSlider = false;
    }

    partial void OnEndPacketChanged(long value)
    {
        if (value < 0 || _syncingSlider) return;
        _syncingSlider = true;
        EndOffset = Math.Min(TsUtil.PacketToOffset(value + 1, SyncOffset, PacketSize) - 1, FileSize - 1);
        _syncingSlider = false;
    }

    partial void OnIsPacketModeChanged(bool value)
    {
        if (value && TotalPackets > 0)
        {
            var startPacket = OffsetToPacketIndex(StartOffset);
            var endPacket = Math.Max(startPacket, OffsetToPacketIndex(EndOffset));

            _syncingSlider = true;
            StartPacket = startPacket;
            EndPacket = endPacket;
            StartOffset = TsUtil.PacketToOffset(startPacket, SyncOffset, PacketSize);
            EndOffset = PacketEndOffset(endPacket);
            _syncingSlider = false;
        }

        // 切换模式时强制刷新
        OnPropertyChanged(nameof(RangeInfoStr));
        OnPropertyChanged(nameof(SliderStart));
        OnPropertyChanged(nameof(SliderEnd));
        OnPropertyChanged(nameof(PacketMax));
        OnPropertyChanged(nameof(OffsetMax));
    }

    private long OffsetToPacketIndex(long offset)
    {
        return Math.Clamp(
            (offset - SyncOffset) / PacketSize,
            0,
            Math.Max(0, TotalPackets - 1));
    }

    private long PacketEndOffset(long packetIndex)
    {
        return Math.Min(TsUtil.PacketToOffset(packetIndex + 1, SyncOffset, PacketSize) - 1, FileSize - 1);
    }

    [RelayCommand]
    private async Task OutputClickAsync()
    {
        // 防止重入
        if (_isOutputting) return;
        _isOutputting = true;
        try
        {
            await OutputClickCoreAsync();
        }
        finally
        {
            _isOutputting = false;
        }
    }

    /// <summary>
    /// 输出核心逻辑。始终以调用时刻的 IsPacketMode 为准决定切割方式。
    /// </summary>
    private async Task OutputClickCoreAsync()
    {
        long startPos, endPos;
        string defaultNameSuffix;

        if (IsPacketMode)
        {
            if (StartPacket < 0 || EndPacket >= TotalPackets || StartPacket > EndPacket)
            {
                await ShowMessageAsync(
                    LocalizationManager.Instance.String_RawCutter_InvalidRange,
                    "TSCutter", MessageBoxIcon.Warning);
                return;
            }
            startPos = TsUtil.PacketToOffset(StartPacket, SyncOffset, PacketSize);
            // CopyFileAsync interprets its end position as exclusive.  The next packet
            // boundary therefore includes all bytes of EndPacket.
            endPos = Math.Min(TsUtil.PacketToOffset(EndPacket + 1, SyncOffset, PacketSize), FileSize);
            defaultNameSuffix = $"{StartPacket}-{EndPacket}";
        }
        else
        {
            startPos = Math.Max(0, StartOffset);
            var endOffset = Math.Min(Math.Max(startPos, EndOffset), FileSize - 1);
            endPos = endOffset + 1;
            defaultNameSuffix = $"{startPos}-{endOffset}";
        }

        if (startPos >= endPos || endPos > FileSize)
        {
            await ShowMessageAsync(
                LocalizationManager.Instance.String_RawCutter_InvalidRange,
                "TSCutter", MessageBoxIcon.Warning);
            return;
        }

        var defaultName = Path.GetFileNameWithoutExtension(FilePath) + $"_{defaultNameSuffix}.{_extension}";
        var settings = new SaveFileDialogSettings
        {
            Title = LocalizationManager.Instance.String_RawCutter_Title,
            SuggestedFileName = defaultName,
            Filters = [new(LocalizationManager.Instance.String_TsFiles, [_extension])],
            DefaultExtension = _extension
        };

        var result = await _dialogService.ShowSaveFileAtExportFolderAsync(this, settings, Path.GetDirectoryName(FilePath));
        if (result is null) return;

        var outputVm = _dialogService.CreateViewModel<OutputWindowViewModel>();
        outputVm.IsRawByteRange = true;
        outputVm.SourceFilePath = FilePath;
        outputVm.StartPosition = startPos;
        outputVm.EndPosition = endPos;
        outputVm.OutputPath = result.Path!.LocalPath;
        if (!await ExportSpaceWarningViewModel.ConfirmAsync(_dialogService, this, outputVm.DescribeSpaceTasks(), null))
            return;
        await _dialogService.ShowDialogAsync(this, outputVm);

        // 仅当正常完成时在窗口内临时显示成功提示
        if (outputVm.DialogResult == true && outputVm.Exception == null)
        {
            ShowStatusMessage(LocalizationManager.Instance.String_RawCutter_OutputSuccess + " " + outputVm.OutputPath);
        }
        else if (outputVm.Exception != null)
        {
            ShowStatusMessage(LocalizationManager.Instance.String_Error + ": " + (DiskSpaceUtil.IsDiskFull(outputVm.Exception)
                ? LocalizationManager.Instance.String_Export_DiskFull
                : outputVm.Exception.Message));
        }
    }

    public void OnClosing(CancelEventArgs e)
    {
        ReleaseForClose();
    }

    public void OnClosed() => ReleaseForClose();

    private void ReleaseForClose()
    {
        if (_isClosing)
            return;
        _isClosing = true;
        App.LocalizationService.LanguageChanged -= OnLanguageChanged;
        _statusCts?.Cancel();
        _statusCts?.Dispose();
        _statusCts = null;
    }

    private void OnLanguageChanged() => OnPropertyChanged(nameof(WindowTitle));

    public event Action? RequestClose;

    /// <summary>
    /// 在窗口底部临时显示状态消息，2 秒后自动消失。
    /// </summary>
    private async void ShowStatusMessage(string message)
    {
        _statusCts?.Cancel();
        _statusCts = new CancellationTokenSource();
        var token = _statusCts.Token;

        StatusMessage = message;
        try
        {
            await Task.Delay(2000, token);
            StatusMessage = string.Empty;
        }
        catch (TaskCanceledException) { }
    }

    private async Task ShowMessageAsync(string message, string title, MessageBoxIcon icon)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopApp)
        {
            await MainWindowMessages.ShowForAsync(desktopApp.MainWindow!, message, title, MessageBoxButtons.Ok, icon);
        }
    }
}
