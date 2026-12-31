using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Models.Media;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Media;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel
{
    // 首次使用时创建；关闭转码台后仍然保留，再次打开时任务还在。
    private TranscoderWindowViewModel? _transcoder;
    private IDisposable? _transcoderMessageTimer;

    internal TranscoderWindowViewModel? Transcoder => _transcoder;

    /// <summary>“导出”菜单中打开转码台的一项，有等待转码的任务时写明数量。</summary>
    public string OpenTranscoderText => _transcoder is { PendingCount: > 0 and var count }
        ? string.Format(LocalizationManager.Instance.String_ClipTranscode_OpenMenuCount, count) : LocalizationManager.Instance.String_ClipTranscode_OpenMenu;

    /// <summary>正在转码或有等待的任务时，在状态栏显示。</summary>
    public bool HasTranscoderStatus => _transcoder is { IsRunning: true } or { PendingCount: > 0 };

    /// <summary>状态栏中的转码进度或等待的任务数，刚加入片段时短暂显示已加入。</summary>
    public string TranscoderStatusText => _transcoder is not { } transcoder ? ""
        : _transcoderMessageTimer is not null ? string.Format(LocalizationManager.Instance.String_ClipTranscode_Added, transcoder.PendingCount)
        : transcoder.IsRunning ? transcoder.ProgressSummary
        : string.Format(LocalizationManager.Instance.String_ClipTranscode_Count, transcoder.PendingCount);

    [RelayCommand]
    private void OpenTranscoder()
    {
        var transcoder = GetTranscoder();
        if (!_dialogService.Activate(transcoder))
            _dialogService.Show(null, transcoder);
    }

    private TranscoderWindowViewModel GetTranscoder()
    {
        if (_transcoder is not null)
            return _transcoder;
        var config = App.ConfigService;
        _transcoder = new TranscoderWindowViewModel(_dialogService, config?.CurrentConfig.Transcode ?? new TranscodePreferences(), preferences =>
        {
            if (config is null)
                return;
            config.CurrentConfig.Transcode = preferences;
            config.Save();
        }) { AddClipCommand = ClipTranscode.AddCurrentCommand };
        _transcoder.PropertyChanged += OnTranscoderChanged;
        return _transcoder;
    }

    private void AddClipsToTranscoder(string sourcePath, IReadOnlyList<TranscodeClip> clips)
    {
        var added = GetTranscoder().AddClips(sourcePath, clips);
        if (added > 0)
        {
            _transcoderMessageTimer?.Dispose();
            _transcoderMessageTimer = DispatcherTimer.RunOnce(HideTranscoderMessage, TimeSpan.FromSeconds(3));
        }
        NotifyTranscoderStatus();
        // 列表已满时打开转码台，那里写明没有全部加入。
        if (added < clips.Count)
            OpenTranscoder();
    }

    private void HideTranscoderMessage()
    {
        _transcoderMessageTimer?.Dispose();
        _transcoderMessageTimer = null;
        NotifyTranscoderStatus();
    }

    private void NotifyTranscoderStatus()
    {
        OnPropertyChanged(nameof(HasTranscoderStatus));
        OnPropertyChanged(nameof(TranscoderStatusText));
        OnPropertyChanged(nameof(OpenTranscoderText));
    }

    private void OnTranscoderChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TranscoderWindowViewModel.IsRunning) or nameof(TranscoderWindowViewModel.ProgressSummary))
            NotifyTranscoderStatus();
    }
}
