using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels;

namespace TSCutter.GUI.ViewModels.Editing;

public partial class RemuxExportTrackChoice : ObservableObject
{
    public int Index { get; init; }
    public string Description { get; init; } = "";
    public bool CanChange { get; init; } = true;
    /// <summary>不转码即可保留此轨道的封装；为 null 时不限制（来源格式，或轨道必须输出）。</summary>
    public IReadOnlyList<string>? CopyContainers { get; init; }
    public bool UsesSubtitleSeek { get; init; }
    /// <summary>光盘中的字幕：导出为 M2TS 时节目表不写它的语言。</summary>
    public bool IsDiscSubtitle { get; init; }
    /// <summary>分组标题（TS 多节目时的节目名），只在每组第一条轨道上；没有分组时为空。</summary>
    public string GroupHeader { get; init; } = "";
    public bool HasGroupHeader => GroupHeader.Length > 0;
    /// <summary>音轨在源文件中的流序号，静音检测用；不是音轨时为 -1。</summary>
    public int AudioStreamIndex { get; init; } = -1;
    [ObservableProperty] private bool _isSelected;

    /// <summary>来源各轨道与已保存设置中的语言，便于用于其他轨道。</summary>
    public IReadOnlyList<string> KnownLanguages { get; private set; } = [];
    /// <summary>为轨道指定的语言代码；保持来源的语言时为空。</summary>
    [ObservableProperty] private string _language = "";
    /// <summary>可以指定语言的音轨或字幕轨；语言由音轨重建设置决定时为 false。</summary>
    internal bool HasLanguage { get; private set; }
    /// <summary>所选封装能写入语言（VOB 的语言记录在光盘的 IFO 中，文件本身不含；光盘字幕写成 M2TS 时不带语言）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetLanguage))]
    private bool _containerHoldsLanguage = true;
    public bool CanSetLanguage => ContainerHoldsLanguage && HasLanguage;
    internal bool DropsLanguage { get; private set; }

    /// <param name="language">已指定的语言；保持来源的语言时为 null。</param>
    internal void EnableLanguage(IReadOnlyList<string> knownLanguages, string? language)
    {
        KnownLanguages = knownLanguages;
        HasLanguage = true;
        Language = language ?? "";
        OnPropertyChanged(nameof(CanSetLanguage));
    }

    /// <summary>静音检测的结果（峰值或“静音”），检测前为空。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLevel))]
    private string _levelText = "";
    [ObservableProperty] private bool _isSilent;
    public bool HasLevel => LevelText.Length > 0;

    /// <summary>所选封装无法保留此轨道时的说明；可以保留时为空。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnsupported), nameof(CanSelect))]
    private string _unsupportedText = "";
    public bool IsUnsupported => UnsupportedText.Length > 0;
    public bool CanSelect => CanChange && !IsUnsupported;

    private bool _selectedWhenSupported;
    /// <summary>用户的勾选；因封装不支持而未输出的轨道取变为不支持之前的状态，换回其他封装时恢复。</summary>
    internal bool IsWanted => IsUnsupported ? _selectedWhenSupported : IsSelected;

    /// <summary>取消勾选；轨道因封装不支持而未输出时，换回其他封装后也保持取消。</summary>
    internal void Deselect()
    {
        _selectedWhenSupported = false;
        IsSelected = false;
    }

    /// <param name="container">所选封装；为 null 表示保持来源格式。</param>
    internal void UpdateContainer(string? container)
    {
        DropsLanguage = IsDiscSubtitle && container == "m2ts";
        ContainerHoldsLanguage = container != "vob" && !DropsLanguage;
        var supported = container is null || !CanChange || CopyContainers is null || CopyContainers.Contains(container);
        if (supported && IsUnsupported)
        {
            UnsupportedText = "";
            IsSelected = _selectedWhenSupported;
        }
        else if (!supported)
        {
            if (!IsUnsupported)
                _selectedWhenSupported = IsSelected;
            UnsupportedText = string.Format(LocalizationManager.Instance.String_RemuxExport_TrackUnsupported,
                container!.ToUpperInvariant());
            IsSelected = false;
        }
    }
}

public partial class RemuxExportOptionsViewModel : ViewModelBase, IModalDialogViewModel
{
    public IReadOnlyList<string> Containers { get; private set; } = ["mp4", "mkv"];
    public bool IsVobOutput => Container == "vob";
    /// <summary>来源为按字节剪辑的 TS：可以保持来源格式或换封装，轨道按 PID 选择（<see cref="RemuxExportTrackChoice.Index"/>）。</summary>
    public bool IsTsSource { get; private set; }
    private string _sourceContainer = "";
    private bool _sourceContainerMatchesFile;
    /// <summary>所选格式与源文件相同。</summary>
    public bool IsSourceFormat => _sourceContainerMatchesFile && Container == _sourceContainer;
    /// <summary>TS 原包导出：封装与源文件相同；TP、TRP 与 TS 只是扩展名不同。</summary>
    public bool IsTsOutput => IsTsSource && (Container == _sourceContainer || Container == "ts");
    /// <summary>TS 换封装：剪出的数据直接封装为 MP4 或 MKV。</summary>
    public bool IsTsRemux => IsTsSource && !IsTsOutput;
    /// <summary>TS 换成的封装；保持来源格式时为 null。</summary>
    internal string? TsExportContainer => IsTsRemux ? Container : null;
    public bool IsRemuxOutput => !IsTsSource;
    /// <summary>当前为智能剪辑：只输出预览视频所在节目的音视频和字幕。</summary>
    public bool ShowsFrameAccurateHint { get; private set; }
    /// <summary>设置中启用的 TS 输出处理说明；没有启用时为空，此时说明全部保留即按原样复制。</summary>
    public string TsProcessingNotice { get; private set; } = "";
    public bool HasTsProcessingNotice => TsProcessingNotice.Length > 0;
    public string TsTracksNotice => HasTsProcessingNotice
        ? LocalizationManager.Instance.String_TsTracks_NoticeProcessed
        : LocalizationManager.Instance.String_TsTracks_Notice;
    /// <summary>轨道说明的完整内容，悬停时显示。</summary>
    public string TsTracksTip => HasTsProcessingNotice
        ? LocalizationManager.Instance.String_TsTracks_NoticeProcessedTip
        : LocalizationManager.Instance.String_TsTracks_NoticeTip;
    /// <summary>MP4、MKV 等来源输出 TS：TS 没有章节与轨道名称。</summary>
    public bool ShowsTsOutputHint => IsRemuxOutput && Container == "ts";
    /// <summary>MP4、MKV 等来源导出为 TS、蓝光光盘导出为 M2TS 时同样经过设置中启用的 TS 输出处理。</summary>
    public string RemuxProcessingNotice { get; private set; } = "";
    public bool ShowsRemuxProcessingNotice => IsRemuxOutput && RemuxContainers.IsTransportStream(Container) &&
                                              RemuxProcessingNotice.Length > 0;
    /// <summary>所选格式会经过的 TS 输出处理。</summary>
    public string ProcessingNotice => IsTsSource ? TsProcessingNotice : RemuxProcessingNotice;
    public bool ShowsProcessingNotice => IsTsOutput ? HasTsProcessingNotice : ShowsRemuxProcessingNotice;
    /// <summary>都没有开启时提示可在设置中开启：TS 原包导出始终提示，其他来源只在选择 TS 或 M2TS 时提示。</summary>
    public bool ShowsProcessingAvailableHint => IsTsOutput ? !HasTsProcessingNotice
        : IsRemuxOutput && RemuxContainers.IsTransportStream(Container) && RemuxProcessingNotice.Length == 0;
    partial void OnContainerChanged(string value)
    {
        UpdateTrackSupport();
        OnPropertyChanged(nameof(IsSourceFormat));
        OnPropertyChanged(nameof(IsTsOutput));
        OnPropertyChanged(nameof(IsTsRemux));
        OnPropertyChanged(nameof(IsVobOutput));
        OnPropertyChanged(nameof(ShowsTsOutputHint));
        OnPropertyChanged(nameof(ShowsRemuxProcessingNotice));
        OnPropertyChanged(nameof(ShowsProcessingNotice));
        OnPropertyChanged(nameof(ShowsProcessingAvailableHint));
    }

    private void UpdateTrackSupport()
    {
        var container = IsTsSource ? TsExportContainer : Container;
        foreach (var track in Tracks)
            track.UpdateContainer(container);
    }

    [ObservableProperty] private string _container = "mp4";
    [ObservableProperty] private bool _fastSubtitleSeek = true;
    public List<RemuxExportTrackChoice> Tracks { get; } = [];
    private bool _isMatroskaSource;
    public bool CanUseFastSubtitleSeek => _isMatroskaSource && Tracks.Any(track => track.UsesSubtitleSeek && track.IsSelected);

    /// <summary>静音检测：由调用方提供，只在用户点击时运行（抽样解码各音轨，读取量与片长无关）。</summary>
    private Func<IReadOnlyCollection<int>, IProgress<double>, CancellationToken, Task<IReadOnlyList<AudioTrackLevel>>>? _analyzeAudio;
    private CancellationTokenSource? _detection;
    public bool CanDetectSilence => _analyzeAudio is not null && Tracks.Any(track => track.AudioStreamIndex >= 0);
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DetectSilenceCommand))]
    private bool _isDetectingSilence;
    [ObservableProperty] private string _silenceStatus = "";

    internal void EnableSilenceDetection(
        Func<IReadOnlyCollection<int>, IProgress<double>, CancellationToken, Task<IReadOnlyList<AudioTrackLevel>>> analyze)
    {
        _analyzeAudio = analyze;
        OnPropertyChanged(nameof(CanDetectSilence));
    }

    private bool CanStartSilenceDetection() => !IsDetectingSilence;

    /// <summary>检测各音轨是否静音：结果显示在轨道下方，静音的音轨取消勾选（用户可以再勾上）。</summary>
    [RelayCommand(CanExecute = nameof(CanStartSilenceDetection))]
    private async Task DetectSilenceAsync()
    {
        if (_analyzeAudio is null)
            return;
        var strings = LocalizationManager.Instance;
        var audio = Tracks.Where(track => track.AudioStreamIndex >= 0).ToList();
        using var detection = _detection = new CancellationTokenSource();
        IsDetectingSilence = true;
        SilenceStatus = string.Format(CultureInfo.CurrentCulture, strings.String_SilenceDetect_Running, 0);
        var progress = new Progress<double>(value =>
        {
            if (IsDetectingSilence)
                SilenceStatus = string.Format(CultureInfo.CurrentCulture, strings.String_SilenceDetect_Running,
                    (int)Math.Floor(value * 100));
        });
        try
        {
            var levels = (await _analyzeAudio(audio.Select(track => track.AudioStreamIndex).ToList(), progress, detection.Token))
                .ToDictionary(level => level.StreamIndex);
            var deselected = 0;
            foreach (var track in audio)
            {
                if (!levels.TryGetValue(track.AudioStreamIndex, out var level))
                    continue;
                track.IsSilent = level.Silent;
                track.LevelText = DescribeLevel(level);
                if (level.Silent && track.CanChange && track.IsWanted)
                {
                    track.Deselect();
                    deselected++;
                }
            }
            var silent = audio.Count(track => track.IsSilent);
            SilenceStatus = silent == 0 ? strings.String_SilenceDetect_NoneFound
                : string.Format(CultureInfo.CurrentCulture, strings.String_SilenceDetect_Found, silent, deselected);
        }
        catch (OperationCanceledException)
        {
            SilenceStatus = "";
        }
        catch (Exception exception)
        {
            SilenceStatus = string.Format(CultureInfo.CurrentCulture, strings.String_SilenceDetect_Failed, exception.Message);
        }
        finally
        {
            IsDetectingSilence = false;
            _detection = null;
        }
    }

    internal static string DescribeLevel(AudioTrackLevel level)
    {
        var strings = LocalizationManager.Instance;
        if (!level.Decodable)
            return strings.String_SilenceDetect_Undecodable;
        // 杜比 E：分别列出各声道组；全部静音时整条音轨才算静音。
        if (level.DolbyE is { Count: > 0 } programs)
            return string.Format(CultureInfo.CurrentCulture, strings.String_SilenceDetect_DolbyE, string.Join(" · ",
                programs.Select(program => string.Format(CultureInfo.CurrentCulture, strings.String_SilenceDetect_DolbyEGroup,
                    program.Number, program.Layout, program.Silent || program.PeakDb is null
                        ? strings.String_SilenceDetect_SilentShort
                        : string.Format(CultureInfo.CurrentCulture, strings.String_SilenceDetect_GroupPeak,
                            program.PeakDb.Value.ToString("F1", CultureInfo.CurrentCulture))))));
        var peak = level.PeakDb is { } value ? value.ToString("F1", CultureInfo.CurrentCulture) : null;
        return level.Silent
            ? peak is null ? strings.String_SilenceDetect_SilentEmpty
                : string.Format(CultureInfo.CurrentCulture, strings.String_SilenceDetect_Silent, peak)
            : string.Format(CultureInfo.CurrentCulture, strings.String_SilenceDetect_Peak, peak);
    }

    /// <param name="sourceContainer">来源默认输出的格式，排在格式列表最前。</param>
    /// <param name="matchesFile">默认格式就是源文件的格式；3GP 等默认换成其他格式的来源为 false。</param>
    internal void Initialize(RemuxExportSettings settings, IEnumerable<RemuxExportTrackChoice> tracks, string sourceContainer,
        bool matchesFile, string processingNotice = "")
    {
        RemuxProcessingNotice = processingNotice;
        var choices = tracks.ToList();
        // 光盘标题不写普通 TS。当前视频必须输出，放不下它的格式不列出；已保存的格式仍列出，便于看到原来的选择。
        string[] others = settings.Disc is null ? ["mp4", "mkv", "ts"] : ["mp4", "mkv"];
        SetContainers(sourceContainer, matchesFile, others.Where(container => container == settings.Container ||
            choices.All(choice => choice.CanChange || choice.CopyContainers?.Contains(container) != false)));
        Container = settings.Container;
        FastSubtitleSeek = settings.FastSubtitleSeek;
        _isMatroskaSource = settings.Disc is null && RemuxContainers.IsMatroskaFamily(sourceContainer);
        foreach (var choice in choices)
        {
            choice.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(RemuxExportTrackChoice.IsSelected))
                    OnPropertyChanged(nameof(CanUseFastSubtitleSeek));
            };
            Tracks.Add(choice);
        }
        UpdateTrackSupport();
        OnPropertyChanged(nameof(CanUseFastSubtitleSeek));
    }

    private void SetContainers(string source, bool matchesFile, IEnumerable<string> others)
    {
        _sourceContainer = source;
        _sourceContainerMatchesFile = matchesFile;
        Containers = [source, .. others.Where(container => container != source)];
        OnPropertyChanged(nameof(Containers));
        OnPropertyChanged(nameof(IsSourceFormat));
    }

    /// <param name="container">来源的格式（ts 或 m2ts），或来源的扩展名 tp、trp，这时还可以选择 ts。</param>
    /// <param name="remuxContainers">预览视频可以换成的封装。</param>
    /// <param name="remuxContainer">当前选择的换封装；保持来源格式时为 null。</param>
    internal void InitializeTs(string container, IEnumerable<RemuxExportTrackChoice> tracks, bool frameAccurate,
        string processingNotice = "", IReadOnlyList<string>? remuxContainers = null, string? remuxContainer = null)
    {
        IsTsSource = true;
        IEnumerable<string> others = remuxContainers ?? [];
        SetContainers(container, matchesFile: true, container is "tp" or "trp" ? others.Prepend("ts") : others);
        TsProcessingNotice = processingNotice;
        ShowsFrameAccurateHint = frameAccurate;
        Tracks.AddRange(tracks);
        Container = remuxContainer ?? container;
        UpdateTrackSupport();
    }

    public bool? DialogResult { get; private set; }
    public event Action? RequestClose;

    [RelayCommand]
    private void Confirm()
    {
        _detection?.Cancel();
        DialogResult = true;
        RequestClose?.Invoke();
    }

    [RelayCommand]
    private void Cancel()
    {
        _detection?.Cancel();
        RequestClose?.Invoke();
    }

    /// <summary>窗口以其他方式关闭（标题栏关闭按钮）时停止检测。</summary>
    internal void StopSilenceDetection() => _detection?.Cancel();

    /// <summary>指定了语言的轨道，键是轨道的 <see cref="RemuxExportTrackChoice.Index"/>；没有输出的轨道也保留选择。</summary>
    internal Dictionary<int, string> SelectedLanguages() => Tracks.Where(track => track.Language.Length > 0 && !track.DropsLanguage)
        .ToDictionary(track => track.Index, track => track.Language);

    internal RemuxExportSettings Apply(RemuxExportSettings source)
    {
        var result = source.Snapshot();
        result.Container = Container;
        result.FastSubtitleSeek = FastSubtitleSeek;
        result.AudioLanguages = AudioTrackLanguages.Snapshot(SelectedLanguages());
        result.StreamIndices = Tracks.Where(track => track.IsSelected).Select(track => track.Index).ToList();
        return result;
    }
}
