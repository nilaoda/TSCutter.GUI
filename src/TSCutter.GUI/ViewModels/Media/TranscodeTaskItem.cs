using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Media;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.ViewModels.Media;

public enum TranscodeTaskState { Reading, Waiting, Running, Completed, Failed }

/// <summary>任务中的一条轨道：是否输出，以及在当前设置下的处理方式。</summary>
public sealed partial class TranscodeTrackItem : ObservableObject
{
    private static LocalizationManager Strings => LocalizationManager.Instance;

    private readonly string? chosenLanguage;

    /// <param name="language">在主窗口另外指定的语言；为空时使用来源的语言。</param>
    internal TranscodeTrackItem(MediaMuxStream stream, string? language, bool isSelected)
    {
        Stream = stream;
        chosenLanguage = language;
        _isSelected = isSelected;
    }

    public MediaMuxStream Stream { get; }
    /// <summary>选择输出这条轨道；格式放不下时仍然记住，换回能放下的格式后恢复。</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIncluded))] private bool _isSelected;
    /// <summary>输出格式能放下这条轨道，可以选择是否输出。</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIncluded))] private bool _canInclude = true;
    public bool IsIncluded { get => IsSelected && CanInclude; set => IsSelected = value; }
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _actionText = "";
    [ObservableProperty] private bool _needsAttention;

    internal void Refresh(TranscodeTaskSettings settings)
    {
        var kind = Stream.IsCover ? Strings.String_MediaMux_Cover : Stream.Type switch
        {
            AVMediaType.AVMEDIA_TYPE_VIDEO => Strings.String_MediaMux_Video,
            AVMediaType.AVMEDIA_TYPE_AUDIO => Strings.String_MediaMux_Audio,
            AVMediaType.AVMEDIA_TYPE_SUBTITLE => Strings.String_MediaMux_Subtitle,
            _ => Strings.String_MediaMux_Attachment
        };
        var parts = new List<string> { kind, Stream.Codec.ToUpperInvariant() };
        if (Stream.Parameters.Length > 0)
            parts.Add(Stream.Parameters);
        if (MediaMuxDefaults.NormalizeLanguage(chosenLanguage ?? Stream.Language) is { Length: > 0 } and not "und" and var language)
            parts.Add(TrackLanguageText.Name(language));
        if (Stream.Title.Trim() is { Length: > 0 } title)
            parts.Add(title);
        Title = string.Join(" · ", parts);

        var plan = TranscodePlan.Plan(Stream, settings);
        var container = settings.Container.ToUpperInvariant();
        CanInclude = plan.Action != TranscodeTrackAction.Exclude;
        NeedsAttention = plan.IsFallback || plan.Action is TranscodeTrackAction.Exclude or TranscodeTrackAction.ConvertSubtitle;
        ActionText = plan.Action switch
        {
            TranscodeTrackAction.Encode when Stream.Video is not null =>
                string.Format(Strings.String_Transcoder_Track_Convert, TranscodeText.Codec(settings.VideoCodec)),
            TranscodeTrackAction.Encode when plan.IsFallback =>
                string.Format(Strings.String_Transcoder_Track_Fallback, container, TranscodeText.Audio(plan.Audio!, TranscodePlan.SourceChannels(Stream))),
            TranscodeTrackAction.Encode => string.Format(Strings.String_Transcoder_Track_Convert,
                TranscodeText.Audio(plan.Audio!, TranscodePlan.SourceChannels(Stream))),
            TranscodeTrackAction.Copy => Strings.String_Transcoder_Track_Copy,
            TranscodeTrackAction.ConvertSubtitle => Strings.String_Transcoder_Track_ConvertSubtitle,
            _ => string.Format(Strings.String_Transcoder_Track_Exclude, container)
        };
    }
}

/// <summary>转码台中的一个任务：来源文件、自己的设置、选中的轨道，以及进度和结果。</summary>
public sealed partial class TranscodeTaskItem : ObservableObject
{
    private static LocalizationManager Strings => LocalizationManager.Instance;
    private IReadOnlyCollection<HardwareEncoderSupport>? supports;
    private Exception? error;
    private string? hardwareFailure;
    private long outputSize;
    private TimeSpan elapsed;
    private TranscodeProgressEstimate estimate;
    private bool isPaused;
    // 两遍编码时正在做第几遍，只编码一遍时为 0。
    private int pass;

    /// <param name="clip">只转码来源中的片段；为空时转码整个文件。</param>
    internal TranscodeTaskItem(string path, TranscodeTaskSettings settings, IReadOnlyCollection<HardwareEncoderSupport>? supports, TranscodeClip? clip = null)
    {
        SourcePath = path;
        Clip = clip;
        _settings = settings;
        this.supports = supports;
        RefreshTexts();
    }

    public string SourcePath { get; }
    public TranscodeClip? Clip { get; }
    public string Name => Clip?.OutputName ?? Path.GetFileName(SourcePath);
    /// <summary>默认的输出文件名，不含扩展名。</summary>
    internal string OutputName => Clip?.OutputName ?? Path.GetFileNameWithoutExtension(SourcePath);
    /// <summary>要转码的时长（秒），未知时为 0。</summary>
    internal double Duration => Clip?.Seconds ?? Source?.Duration ?? 0;
    public MediaMuxSource? Source { get; private set; }
    public ObservableCollection<TranscodeTrackItem> Tracks { get; } = [];
    public string? OutputPath { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsFailed), nameof(IsCompleted), nameof(CanEdit),
        nameof(CanRetry), nameof(CanRetryWithSoftware), nameof(CanOpenTrial))]
    private TranscodeTaskState _state = TranscodeTaskState.Reading;
    [ObservableProperty] private TranscodeTaskSettings _settings;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _sourceText = "";
    [ObservableProperty] private string _outputText = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _errorDetails = "";
    [ObservableProperty] private bool _hasProblem;
    /// <summary>当前设置的试转结果；还没有试转，或之后改过设置时为空。</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanOpenTrial))] private TranscodeTrial? _trial;

    public bool IsRunning => State == TranscodeTaskState.Running;
    public bool IsCompleted => State == TranscodeTaskState.Completed;
    public bool IsFailed => State == TranscodeTaskState.Failed;
    /// <summary>可以修改设置；正在转码和已经完成的任务只读。</summary>
    public bool CanEdit => State is TranscodeTaskState.Reading or TranscodeTaskState.Waiting or TranscodeTaskState.Failed;
    public bool CanRetry => State is TranscodeTaskState.Failed;
    internal bool IsTrialFailure { get; private set; }
    /// <summary>指定的显卡不能用或中途出错，可以改用软件编码再试。</summary>
    public bool CanRetryWithSoftware => IsFailed && error is TranscodeException { Code: TranscodeError.HardwareEncoderFailed } or
        TranscodeProblemException { Problem: TranscodeProblem.EncoderUnavailable or TranscodeProblem.InterlacedNeedsSoftware };

    /// <summary>输出文件夹不存在或不能写入，可以换一个文件夹再试。</summary>
    public bool CanChangeOutputFolder => IsFailed && error is TranscodeOutputFolderException;

    /// <summary>可以打开试转的结果；网页端不能用播放器打开服务器上的文件。</summary>
    public bool CanOpenTrial => State == TranscodeTaskState.Waiting && Trial is not null && WebUiSession.Current is null;

    private MediaMuxStream? MainVideo => Source is null ? null : TranscodePlan.MainVideo(Source, Clip);

    public MediaMuxVideoFormat? Video => MainVideo?.Video;
    internal TranscodeProblem Problem => Video is { } video ? TranscodePlan.FindProblem(video, Settings, supports) : TranscodeProblem.None;

    partial void OnSettingsChanged(TranscodeTaskSettings value)
    {
        DiscardTrial();
        // 失败的任务改过设置后可以再试，回到等待。
        if (IsFailed && Source is not null)
            Wait();
        else
            RefreshTexts();
    }

    partial void OnStateChanged(TranscodeTaskState value) => RefreshTexts();

    internal void SetSupports(IReadOnlyCollection<HardwareEncoderSupport> value)
    {
        supports = value;
        RefreshTexts();
    }

    /// <summary>读取来源完成；重新读取时保留之前对轨道的选择。</summary>
    internal void SetSource(MediaMuxSource source)
    {
        var previous = Tracks.ToDictionary(track => (track.Stream.Index, track.Stream.CodecId), track => track.IsSelected);
        foreach (var track in Tracks)
            track.PropertyChanged -= OnTrackChanged;
        Tracks.Clear();
        DiscardTrial();
        Source = source;
        foreach (var stream in source.Streams)
        {
            // 片段的起止以加入时预览的视频为准，不能换成另一条。
            if (Clip is not null && stream.Video is not null && stream != MainVideo)
                continue;
            var track = new TranscodeTrackItem(stream, Clip?.Language(stream), previous.TryGetValue((stream.Index, stream.CodecId), out var selected)
                ? selected : Clip?.StreamIndices.Contains(stream.Index) ?? TranscodePlan.IsIncludedByDefault(source, stream));
            track.PropertyChanged += OnTrackChanged;
            Tracks.Add(track);
        }
        OnPropertyChanged(nameof(Video));
        Wait();
    }

    internal bool HasSelectedVideo => Tracks.Any(track => track.IsSelected && track.Stream.Video is not null);

    private void OnTrackChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(TranscodeTrackItem.IsSelected))
            return;
        DiscardTrial();
        if (IsFailed)
            Wait();
        else
            RefreshTexts();
    }

    internal void Wait()
    {
        error = null;
        hardwareFailure = null;
        Percent = 0;
        ChangeState(TranscodeTaskState.Waiting);
    }

    internal void Read()
    {
        error = null;
        ChangeState(TranscodeTaskState.Reading);
    }

    internal void Start()
    {
        estimate = default;
        isPaused = false;
        pass = 0;
        Percent = 0;
        ChangeState(TranscodeTaskState.Running);
    }

    /// <param name="isTrial">在试转时失败，重试时也只试转。</param>
    internal void Fail(Exception exception, bool isTrial = false)
    {
        error = exception;
        IsTrialFailure = isTrial;
        ChangeState(TranscodeTaskState.Failed);
    }

    internal void Complete(string outputPath, long size, TimeSpan time, string? hardwareEncoderFailure)
    {
        DiscardTrial();
        (OutputPath, outputSize, elapsed, hardwareFailure) = (outputPath, size, time, hardwareEncoderFailure);
        Percent = 100;
        ChangeState(TranscodeTaskState.Completed);
    }

    /// <summary>试转完成，回到等待。</summary>
    /// <param name="setup">开始编码之前的准备时间，不随时长增加。</param>
    internal void CompleteTrial(string outputPath, long size, TimeSpan time, TimeSpan setup, double encodedSeconds, string? hardwareEncoderFailure)
    {
        double? ratio = Duration > 0 && encodedSeconds > 0 && Tracks.Count(track => track.IsSelected && track.Stream.Video is not null) == 1
            ? Math.Max(1, Duration / encodedSeconds) : null;
        Wait();
        // 不足一秒的估算按一秒显示。
        var estimated = setup + (time - setup) * ratio;
        Trial = new(outputPath)
        {
            EstimatedBytes = (long?)(size * ratio),
            EstimatedTime = estimated < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : estimated,
            HardwareFailure = hardwareEncoderFailure
        };
        if (WebUiSession.Current is not null)
            Trial.Delete();
        RefreshTexts();
    }

    /// <summary>设置或轨道改变后，之前试转的画质和大小不再适用。</summary>
    internal void DiscardTrial()
    {
        Trial?.Delete();
        Trial = null;
    }

    /// <summary>
    /// 开始前能估算的输出大小：试转的结果，或平均码率与时长的乘积；按画质编码又没有试转时无法估算，为空。
    /// </summary>
    internal ExportSpaceDemand? SpaceDemand
    {
        get
        {
            // 试转只看中间一段，各段画面的复杂程度不同，留更大的余量。
            if (Trial?.EstimatedBytes is { } bytes)
                return new(bytes, bytes / 4);
            if (Settings.BitrateKbps is not { } kbps || Duration <= 0)
                return null;
            var total = (long)(kbps * 125.0 * Duration);
            return new(total, total / 10);
        }
    }

    /// <param name="percent">这一遍的进度；两遍编码时各占总进度的一半。</param>
    /// <param name="duration">这次转码的时长（秒）。</param>
    internal void ReportProgress(double percent, bool isFirstPass, TimeSpan time, double duration)
    {
        var current = isFirstPass ? 1 : pass > 0 ? 2 : 0;
        // 两遍的速度不同，分别计时。
        if (current != pass)
            estimate = new(0, 0, null, time);
        pass = current;
        estimate = estimate.Update(percent, time, duration);
        Percent = pass switch { 1 => percent / 2, 2 => 50 + percent / 2, _ => percent };
        StatusText = FormatStatus();
    }

    internal void SetPaused(bool value)
    {
        isPaused = value;
        StatusText = FormatStatus();
    }

    private void ChangeState(TranscodeTaskState state)
    {
        if (State == state)
            RefreshTexts();
        else
            State = state;
        OnPropertyChanged(nameof(CanRetryWithSoftware));
        OnPropertyChanged(nameof(CanChangeOutputFolder));
    }

    internal void RefreshTexts()
    {
        SourceText = Source is { } source ? FormatSource(source) : "";
        OutputText = "→ " + TranscodeText.Summary(Settings);
        HasProblem = State == TranscodeTaskState.Waiting && (Problem != TranscodeProblem.None || !HasSelectedVideo);
        StatusText = FormatStatus();
        ErrorDetails = error is not null ? FormatError(error)
            : hardwareFailure ?? (State == TranscodeTaskState.Waiting ? Trial?.HardwareFailure : null) ?? "";
        foreach (var track in Tracks)
            track.Refresh(Settings);
    }

    private static string FormatError(Exception exception)
    {
        var text = ExportErrorText.Format(exception);
        return exception is not MediaMuxFailureException failure ? text
            : string.Join(Environment.NewLine, new[] { text, failure.Message, failure.Diagnostic }.Where(line => line.Length > 0));
    }

    private string FormatSource(MediaMuxSource source)
    {
        var parts = new List<string>();
        if (Clip is not null)
            parts.Add(TranscodeText.Ranges(Clip));
        if (MainVideo is { Video: { } video } stream)
        {
            parts.Add(TranscodeText.Codec(stream));
            parts.Add($"{video.Width} × {video.Height}" + (video.IsInterlaced ? " " + Strings.String_Transcoder_Interlaced : ""));
            if (video.DolbyVisionProfile is { } profile)
                parts.Add(string.Format(Strings.String_Transcoder_DolbyVision, profile));
            else if (video.IsHdr)
                parts.Add("HDR");
        }
        // 片段的时长已经写在起止中，整个来源的大小与它无关。
        if (Clip is not null)
            return string.Join(" · ", parts);
        if (source.Duration > 0)
            parts.Add(TranscodeText.Duration(TimeSpan.FromSeconds(source.Duration)));
        parts.Add(CommonUtil.FormatFileSize(source.Size));
        return string.Join(" · ", parts);
    }

    private string FormatStatus() => State switch
    {
        TranscodeTaskState.Reading => Strings.String_Transcoder_Status_Reading,
        TranscodeTaskState.Waiting when !HasSelectedVideo => Strings.String_Transcoder_Problem_NoVideo,
        TranscodeTaskState.Waiting when Problem != TranscodeProblem.None => TranscodeText.Problem(Problem, Settings),
        TranscodeTaskState.Waiting => Strings.String_Transcoder_Status_Waiting + (Trial is { } trial ? " · " + FormatTrial(trial) : ""),
        TranscodeTaskState.Running => (isPaused ? Strings.String_Transcoder_Status_Paused + " · " : "") +
            (pass > 0 ? string.Format(Strings.String_Transcoder_Status_Pass, pass) + " · " : "") + estimate.Format(showsRemaining: pass != 1),
        TranscodeTaskState.Completed => FormatResult(),
        _ => error is null ? "" : ExportErrorText.Format(error).Split('\n')[0].Trim()
    };

    private static string FormatTrial(TranscodeTrial trial)
    {
        var text = trial is { EstimatedBytes: { } bytes, EstimatedTime: { } time }
            ? string.Format(Strings.String_Transcoder_Status_Estimate, CommonUtil.FormatFileSize(bytes), TranscodeText.Duration(time))
            : Strings.String_Transcoder_Status_Tried;
        return trial.HardwareFailure is null ? text : text + " · " + Strings.String_Transcoder_Status_SoftwareFallback;
    }

    private string FormatResult()
    {
        var text = Clip is not null
            ? string.Format(Strings.String_Transcoder_Status_ClipCompleted, CommonUtil.FormatFileSize(outputSize), TranscodeText.Duration(elapsed))
            : string.Format(Strings.String_Transcoder_Status_Completed, CommonUtil.FormatFileSize(Source?.Size ?? 0),
                CommonUtil.FormatFileSize(outputSize), TranscodeText.Duration(elapsed));
        return hardwareFailure is null ? text : text + " · " + Strings.String_Transcoder_Status_SoftwareFallback;
    }
}

/// <summary>由进度和已用时间推算倍速与剩余时间；改用软件编码从头再来时重新计时。</summary>
internal readonly record struct TranscodeProgressEstimate(double Percent, double Speed, TimeSpan? Remaining, TimeSpan Start)
{
    // 编码器开始时要先预读画面，刚开始的速度不准。
    private static readonly TimeSpan Settling = TimeSpan.FromSeconds(3);

    /// <param name="elapsed">不含暂停的用时。</param>
    /// <param name="duration">来源时长（秒），未知时为 0。</param>
    public TranscodeProgressEstimate Update(double percent, TimeSpan elapsed, double duration)
    {
        var start = percent < Percent ? elapsed : Start;
        var used = elapsed - start;
        if (used < Settling || percent < 0.1)
            return new(percent, 0, null, start);
        return new(percent, duration * percent / 100 / used.TotalSeconds, used * ((100 - percent) / percent), start);
    }

    /// <param name="showsRemaining">第一遍结束后还有第二遍，不显示剩余时间。</param>
    public string Format(bool showsRemaining)
    {
        var text = $"{Percent:0.0}%";
        if (Speed > 0)
            text += $" · {Speed:0.0#}×";
        return showsRemaining && Remaining is { } remaining
            ? text + " · " + string.Format(LocalizationManager.Instance.String_Transcoder_Status_Remaining, TranscodeText.Duration(remaining)) : text;
    }
}

/// <summary>开始前就能确定不能转码的任务，以这个异常记为失败。</summary>
/// <param name="writeError">文件夹存在但不能写入时，系统给出的错误；为空表示文件夹不存在。</param>
internal sealed class TranscodeOutputFolderException(string folder, Exception? writeError = null) : IOException(writeError?.Message, writeError)
{
    public string Folder => folder;
}

internal sealed class TranscodeProblemException(TranscodeProblem problem, string message) : Exception(message)
{
    public TranscodeProblem Problem { get; } = problem;
}
