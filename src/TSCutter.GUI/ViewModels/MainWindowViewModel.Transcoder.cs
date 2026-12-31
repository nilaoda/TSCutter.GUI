using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Models.Media;
using TSCutter.GUI.ViewModels.Media;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel
{
    // 首次打开时创建；关闭转码台后仍然保留，再次打开时任务还在。
    private TranscoderWindowViewModel? _transcoder;

    internal TranscoderWindowViewModel? Transcoder => _transcoder;
    public bool IsTranscoding => _transcoder?.IsRunning == true;
    public string TranscoderProgressText => _transcoder?.ProgressSummary ?? "";

    [RelayCommand]
    private void OpenTranscoder()
    {
        if (_transcoder is null)
        {
            var config = App.ConfigService;
            _transcoder = new TranscoderWindowViewModel(_dialogService, config?.CurrentConfig.Transcode ?? new TranscodePreferences(), preferences =>
            {
                if (config is null)
                    return;
                config.CurrentConfig.Transcode = preferences;
                config.Save();
            });
            _transcoder.PropertyChanged += OnTranscoderChanged;
        }
        if (!_dialogService.Activate(_transcoder))
            _dialogService.Show(null, _transcoder);
    }

    private void OnTranscoderChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TranscoderWindowViewModel.IsRunning))
            OnPropertyChanged(nameof(IsTranscoding));
        else if (e.PropertyName == nameof(TranscoderWindowViewModel.ProgressSummary))
            OnPropertyChanged(nameof(TranscoderProgressText));
    }
}
