using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Models.Media;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Media;

public enum TranscodeRateControl { Quality, ConstantQuality, Bitrate }

/// <summary>
/// 转码台右侧的设置：显示并修改选中的任务。选中多个时，各任务不同的选项显示“多个值”，不改动就保持原样；
/// 正在转码和已经完成的任务不会被修改。
/// </summary>
public sealed partial class TranscodeSettingsViewModel : ObservableObject
{
    private static readonly TranscodeVideoEncoder[] HardwareEncoders =
        [TranscodeVideoEncoder.Nvidia, TranscodeVideoEncoder.Intel, TranscodeVideoEncoder.Amd, TranscodeVideoEncoder.Apple];

    private static LocalizationManager Strings => LocalizationManager.Instance;
    private readonly Action<TranscodePreferences> savePreferences;
    private IReadOnlyList<TranscodeTaskItem> tasks = [];
    private IReadOnlyCollection<HardwareEncoderSupport>? supports;
    private bool refreshing;

    /// <param name="preferences">上次使用的设置和自己存的预设。</param>
    /// <param name="savePreferences">设置或预设有变化时保存。</param>
    internal TranscodeSettingsViewModel(TranscodePreferences preferences, Action<TranscodePreferences> savePreferences)
    {
        Preferences = preferences;
        this.savePreferences = savePreferences;
        Preset = new(preset => Change(_ => preset.Settings));
        Container = new(value => Change(settings => settings with { Container = value }));
        VideoCodec = new(value => Change(settings => settings.WithEncoder(value, EncoderFor(value, settings.Encoder))));
        Encoder = new(value => Change(settings => settings.WithEncoder(settings.VideoCodec, value)));
        RateControl = new(value => Change(settings => settings with
        {
            ConstantQuality = value != TranscodeRateControl.ConstantQuality ? null : settings.ConstantQuality ??
                TranscodeTaskSettings.DefaultConstantQuality(settings.VideoCodec, settings.Encoder),
            BitrateKbps = value == TranscodeRateControl.Bitrate ? settings.BitrateKbps ?? TranscodeTaskSettings.DefaultBitrateKbps : null
        }));
        Quality = new(value => Change(settings => settings with { Quality = value }));
        LimitsBitrate = new(value => Change(settings => settings with
        {
            MaximumBitrateKbps = !value ? null : settings.MaximumBitrateKbps ?? (settings.BitrateKbps is { } bitrate
                ? Math.Min(bitrate * 2, TranscodeTaskSettings.HighestBitrateKbps) : TranscodeTaskSettings.DefaultMaximumBitrateKbps)
        }));
        TwoPass = new(value => Change(settings => settings with { TwoPass = value }));
        BitDepth = new(value => Change(settings => settings with { BitDepth = value }));
        Tune = new(value => Change(settings => settings with { Tune = value }));
        KeyFrameSeconds = new(value => Change(settings => settings with { KeyFrameSeconds = value }));
        FrameRate = new(value => Change(settings => settings with { FrameRate = value }));
        Speed = new(value => Change(settings => settings with { Speed = value }));
        MaximumHeight = new(value => Change(settings => settings with { MaximumHeight = value == 0 ? null : value }));
        Deinterlace = new(value => Change(settings => settings with { Deinterlace = value }));
        // 各编码可选的码率不同，换编码后改回默认码率。
        AudioCodec = new(value => Change(settings => settings with { AudioCodec = value, AudioBitrateKbps = null }));
        AudioBitrate = new(value => Change(settings => settings with { AudioBitrateKbps = value }));
        AudioLayout = new(value => Change(settings => settings with { AudioLayout = value }));
    }

    internal TranscodePreferences Preferences { get; private set; }

    public TranscodeOption<TranscodePreset> Preset { get; }
    public TranscodeOption<string> Container { get; }
    public TranscodeOption<TranscodeVideoCodec> VideoCodec { get; }
    public TranscodeOption<TranscodeVideoEncoder> Encoder { get; }
    public TranscodeOption<TranscodeRateControl> RateControl { get; }
    public TranscodeOption<TranscodeQuality> Quality { get; }
    /// <summary>限制最大码率。</summary>
    public TranscodeOption<bool> LimitsBitrate { get; }
    public TranscodeOption<bool> TwoPass { get; }
    public TranscodeOption<TranscodeSpeed> Speed { get; }
    public TranscodeOption<TranscodeBitDepth> BitDepth { get; }
    public TranscodeOption<TranscodeTune> Tune { get; }
    public TranscodeOption<int> KeyFrameSeconds { get; }
    /// <summary>输出画面的最大高度；0 表示与来源相同。</summary>
    public TranscodeOption<int> MaximumHeight { get; }
    public TranscodeOption<bool> Deinterlace { get; }
    /// <summary>输出帧率；为空时与来源相同。</summary>
    public TranscodeOption<double?> FrameRate { get; }
    public TranscodeOption<AudioOutputCodec?> AudioCodec { get; }
    /// <summary>音轨的码率；为空时按编码与声道数取默认值。</summary>
    public TranscodeOption<int?> AudioBitrate { get; }
    public TranscodeOption<AudioOutputLayout> AudioLayout { get; }

    public bool HasTasks => tasks.Count > 0;
    /// <summary>选中的任务中至少有一个可以修改。</summary>
    public bool CanEdit => tasks.Any(task => task.CanEdit);
    public string SelectionText => tasks.Count == 1 ? tasks[0].Name : string.Format(Strings.String_Transcoder_SelectedTasks, tasks.Count);
    public bool IsReadOnly => HasTasks && !CanEdit;
    /// <summary>只选中一个任务时列出它的轨道。</summary>
    public IReadOnlyList<TranscodeTrackItem> Tracks => tasks.Count == 1 ? tasks[0].Tracks : [];
    public bool HasTracks => Tracks.Count > 0;

    [ObservableProperty] private bool _usesQuality;
    [ObservableProperty] private bool _usesConstantQuality;
    [ObservableProperty] private bool _usesBitrate;
    [ObservableProperty] private decimal? _constantQuality;
    [ObservableProperty] private decimal _constantQualityMaximum = 51;
    [ObservableProperty] private string _constantQualityHint = "";
    [ObservableProperty] private decimal? _bitrateKbps;
    [ObservableProperty] private string _bitrateHint = "";
    [ObservableProperty] private bool _canLimitBitrate;
    [ObservableProperty] private bool _usesMaximumBitrate;
    [ObservableProperty] private decimal? _maximumBitrateKbps;
    [ObservableProperty] private bool _canUseTwoPass;
    [ObservableProperty] private string _twoPassHint = "";
    [ObservableProperty] private string _bitDepthHint = "";
    [ObservableProperty] private bool _canTune;
    [ObservableProperty] private bool _convertsAudio;
    [ObservableProperty] private bool _usesAudioBitrate;
    [ObservableProperty] private string _frameRateHint = "";
    [ObservableProperty] private string _encoderHint = "";
    [ObservableProperty] private string _problemText = "";
    [ObservableProperty] private string _resolutionHint = "";
    [ObservableProperty] private string _deinterlaceHint = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConfirmPresetCommand))]
    private string _newPresetName = "";
    [ObservableProperty] private bool _isNamingPreset;

    private IReadOnlyList<TranscodeTaskItem> Editable => CanEdit ? tasks.Where(task => task.CanEdit).ToArray() : tasks;

    internal void SetTasks(IReadOnlyList<TranscodeTaskItem> value)
    {
        if (!tasks.SequenceEqual(value))
            IsNamingPreset = false;
        tasks = value;
        Refresh();
    }

    internal void SetSupports(IReadOnlyCollection<HardwareEncoderSupport> value)
    {
        supports = value;
        Refresh();
    }

    partial void OnConstantQualityChanged(decimal? value)
    {
        if (!refreshing && value is { } quality)
            Change(settings => settings.ConstantQuality is null ? settings : settings with { ConstantQuality = (double)quality });
    }

    partial void OnBitrateKbpsChanged(decimal? value)
    {
        if (!refreshing && value is { } bitrate)
            Change(settings => settings.BitrateKbps is null ? settings : settings with { BitrateKbps = (int)bitrate });
    }

    partial void OnMaximumBitrateKbpsChanged(decimal? value)
    {
        if (!refreshing && value is { } bitrate)
            Change(settings => settings.MaximumBitrateKbps is null ? settings : settings with { MaximumBitrateKbps = (int)bitrate });
    }

    private void Change(Func<TranscodeTaskSettings, TranscodeTaskSettings> change)
    {
        var edited = Editable.Where(task => task.CanEdit).ToArray();
        foreach (var task in edited)
            task.Settings = change(task.Settings).WithoutUnsupportedOptions();
        if (edited.Length > 0)
            Save(Preferences with { LastSettings = edited[^1].Settings });
        Refresh();
    }

    // 换了编码后，原来指定的显卡不支持新的编码时改回自动。
    private TranscodeVideoEncoder EncoderFor(TranscodeVideoCodec codec, TranscodeVideoEncoder encoder) =>
        !HardwareEncoders.Contains(encoder) || supports?.Any(support => support.Encoder == encoder && support.Codec == codec) != false
            ? encoder : TranscodeVideoEncoder.Automatic;

    private void Save(TranscodePreferences preferences)
    {
        if (Preferences == preferences)
            return;
        Preferences = preferences;
        savePreferences(preferences);
    }

    internal void SetOutputFolder(string? folder) => Save(Preferences with { OutputFolder = folder });

    private T? Common<T>(Func<TranscodeTaskItem, T> select) where T : class
    {
        var values = Editable.Select(select).Distinct().Take(2).ToArray();
        return values.Length == 1 ? values[0] : null;
    }

    /// <summary>按选中任务的设置更新所有选项与说明。</summary>
    internal void Refresh()
    {
        refreshing = true;
        try
        {
            var settings = Editable.Select(task => task.Settings).ToArray();
            var multiple = Strings.String_Transcoder_MultipleValues;
            var codecs = settings.Select(item => item.VideoCodec).Distinct().ToArray();
            var videos = Editable.Select(task => task.Video).OfType<MediaMuxVideoFormat>().ToArray();
            Preset.Refresh(PresetChoices(), settings.Select(FindPreset).ToArray()!,
                settings.Distinct().Count() > 1 ? multiple : Strings.String_Transcoder_Preset_Custom);
            // AV1 不能写入 TS；任务都是 HDR 时不列出只有 8 位的 H.264。
            Container.Refresh(Choices(TranscodeTaskSettings.Containers.Where(item => item != "ts" || !codecs.Contains(TranscodeVideoCodec.Av1)),
                item => item.ToUpperInvariant()), settings.Select(item => item.Container).ToArray(), multiple);
            VideoCodec.Refresh(Choices(Enum.GetValues<TranscodeVideoCodec>().Where(item => item != TranscodeVideoCodec.H264 ||
                codecs.Contains(item) || videos.Length == 0 || videos.Any(video => !video.IsHdr)), TranscodeText.Codec),
                settings.Select(item => item.VideoCodec).ToArray(), multiple);
            Encoder.Refresh(EncoderChoices(), settings.Select(item => item.Encoder).ToArray(), multiple);
            var rateControls = settings.Select(RateControlOf).ToArray();
            RateControl.Refresh(Choices(Enum.GetValues<TranscodeRateControl>(), item => item switch
            {
                TranscodeRateControl.Quality => Strings.String_Transcoder_RateControl_Quality,
                TranscodeRateControl.ConstantQuality => Strings.String_Transcoder_RateControl_Value,
                _ => Strings.String_Transcoder_RateControl_Bitrate
            }), rateControls, multiple);
            UsesQuality = rateControls.All(item => item == TranscodeRateControl.Quality);
            UsesConstantQuality = rateControls.Length > 0 && rateControls.All(item => item == TranscodeRateControl.ConstantQuality);
            UsesBitrate = rateControls.Length > 0 && rateControls.All(item => item == TranscodeRateControl.Bitrate);
            Quality.Refresh(Choices(Enum.GetValues<TranscodeQuality>(), TranscodeText.Quality), settings.Select(item => item.Quality).ToArray(), multiple);
            Speed.Refresh(SpeedChoices(settings), settings.Select(item => item.Speed).ToArray(), multiple);
            RefreshBitrate(settings, multiple);
            var hdr = videos.Length > 0 && videos.All(video => video.IsHdr);
            BitDepth.Refresh(Choices(Enum.GetValues<TranscodeBitDepth>().Where(depth => settings.Any(item => item.BitDepth == depth) ||
                (depth != TranscodeBitDepth.Eight || !hdr) && settings.All(item => item.Allows(video => video with { BitDepth = depth }))),
                TranscodeText.BitDepth), settings.Select(item => item.BitDepth).ToArray(), multiple);
            BitDepthHint = hdr ? Strings.String_Transcoder_BitDepth_HdrHint
                : settings.Any(item => item is { BitDepth: TranscodeBitDepth.Ten, VideoCodec: TranscodeVideoCodec.H264 })
                    ? Strings.String_Transcoder_BitDepth_H264Hint : "";
            Tune.Refresh(Choices(Enum.GetValues<TranscodeTune>().Where(tune => settings.All(item => item.Allows(video => video with { Tune = tune }))),
                TranscodeText.Tune), settings.Select(item => item.Tune).ToArray(), multiple);
            CanTune = Tune.Choices.Count > 1;
            KeyFrameSeconds.Refresh(Choices(TranscodeTaskSettings.KeyFrameIntervals, item => string.Format(Strings.String_Transcoder_KeyFrames_Seconds, item)),
                settings.Select(item => item.KeyFrameSeconds).ToArray(), multiple);
            FrameRate.Refresh([new(null, Strings.String_Transcoder_Resolution_Source), .. TranscodeTaskSettings.FrameRates.Select(rate =>
                new TranscodeChoice<double?>(rate, TranscodeText.FrameRate(rate)))], settings.Select(item => item.FrameRate).ToArray(), multiple);
            FrameRateHint = settings.Any(item => item.FrameRate is not null) ? Strings.String_Transcoder_FrameRate_Hint : "";
            ConstantQualityMaximum = settings.Length == 0 ? 51 : settings.Min(item =>
                TranscodeTaskSettings.ConstantQualityRange(item.VideoCodec, item.Encoder).Maximum);
            ConstantQuality = Same(settings.Select(item => (decimal?)item.ConstantQuality));
            var higherIsBetter = settings.Select(item => TranscodeTaskSettings.HigherConstantQualityIsBetter(item.Encoder)).Distinct().ToArray();
            ConstantQualityHint = higherIsBetter.Length > 1 ? Strings.String_Transcoder_Quality_MixedValueHint
                : higherIsBetter is [true] ? Strings.String_Transcoder_Quality_HigherValueHint : Strings.String_Transcoder_Quality_ValueHint;
            BitrateKbps = Same(settings.Select(item => (decimal?)item.BitrateKbps));
            MaximumHeight.Refresh([new(0, Strings.String_Transcoder_Resolution_Source), .. Choices(TranscodeTaskSettings.Heights, item => $"{item}p")],
                settings.Select(item => item.MaximumHeight ?? 0).ToArray(), multiple);
            Deinterlace.Refresh([new(true, Strings.String_Transcoder_Deinterlace_Automatic), new(false, Strings.String_Transcoder_Deinterlace_Off)],
                settings.Select(item => item.Deinterlace).ToArray(), multiple);
            AudioCodec.Refresh([new(null, Strings.String_Transcoder_Audio_Copy), .. TranscodeTaskSettings.AudioCodecs.Select(codec =>
                new TranscodeChoice<AudioOutputCodec?>(codec, AudioOutputCodecInfo.Name(codec)))],
                settings.Select(item => item.AudioCodec).ToArray(), multiple);
            RefreshAudio(settings, multiple);

            EncoderHint = FormatEncoderHint(settings);
            ProblemText = string.Join(Environment.NewLine, Editable.Where(task => task.CanEdit && task.Problem != TranscodeProblem.None)
                .Select(task => TranscodeText.Problem(task.Problem, task.Settings)).Distinct());
            var height = Same(settings.Select(item => (decimal?)item.MaximumHeight));
            ResolutionHint = height is { } limit && videos.Length > 0 && videos.All(video => Math.Min(video.Width, video.Height) <= limit)
                ? Strings.String_Transcoder_Resolution_NotEnlarged : "";
            DeinterlaceHint = videos.Any(video => video.IsInterlaced)
                ? settings.All(item => item.Deinterlace) ? Strings.String_Transcoder_Deinterlace_AutomaticHint
                : settings.All(item => !item.Deinterlace) ? Strings.String_Transcoder_Deinterlace_OffHint : "" : "";
        }
        finally { refreshing = false; }
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(Tracks));
        OnPropertyChanged(nameof(HasTracks));
        OnPropertyChanged(nameof(CanDeletePreset));
        SavePresetCommand.NotifyCanExecuteChanged();
        ConfirmPresetCommand.NotifyCanExecuteChanged();
        DeletePresetCommand.NotifyCanExecuteChanged();
    }

    private void RefreshBitrate(TranscodeTaskSettings[] settings, string multiple)
    {
        CanLimitBitrate = settings.All(item => item.Allows(video => video with { MaximumBitrateKbps = TranscodeTaskSettings.HighestBitrateKbps }));
        LimitsBitrate.Refresh([new(false, Strings.String_Transcoder_MaximumBitrate_None), new(true, Strings.String_Transcoder_MaximumBitrate_Limited)],
            settings.Select(item => item.MaximumBitrateKbps is not null).ToArray(), multiple);
        UsesMaximumBitrate = CanLimitBitrate && settings.Length > 0 && settings.All(item => item.MaximumBitrateKbps is not null);
        MaximumBitrateKbps = Same(settings.Select(item => (decimal?)item.MaximumBitrateKbps));
        CanUseTwoPass = UsesBitrate && settings.All(item => item.Allows(video => video with { TwoPass = true }));
        TwoPass.Refresh([new(false, Strings.String_Transcoder_Passes_One), new(true, Strings.String_Transcoder_Passes_Two)],
            settings.Select(item => item.TwoPass).ToArray(), multiple);
        TwoPassHint = !UsesBitrate ? "" : !CanUseTwoPass ? Strings.String_Transcoder_Passes_Unsupported
            : !settings.All(item => item.TwoPass) ? ""
            : ActualEncoder() switch
            {
                TranscodeVideoEncoder.Nvidia => Strings.String_Transcoder_Passes_NvidiaHint,
                TranscodeVideoEncoder.Software => Strings.String_Transcoder_Passes_SoftwareHint,
                _ => ""
            };
        var bytes = Editable.Sum(task => (task.Settings.BitrateKbps ?? 0) * 125.0 * (task.Source?.Duration ?? 0));
        BitrateHint = UsesBitrate && bytes > 0
            ? string.Format(Strings.String_Transcoder_Bitrate_SizeHint, CommonUtil.FormatFileSize((long)bytes)) : "";
    }

    private void RefreshAudio(TranscodeTaskSettings[] settings, string multiple)
    {
        ConvertsAudio = settings.Length > 0 && settings.All(item => item.AudioCodec is not null);
        UsesAudioBitrate = ConvertsAudio && settings.All(item => !AudioOutputCodecInfo.IsLossless(item.AudioCodec!.Value));
        AudioLayout.Refresh(Choices(Enum.GetValues<AudioOutputLayout>(), TranscodeText.Layout), settings.Select(item => item.AudioLayout).ToArray(), multiple);
        var bitrates = !UsesAudioBitrate ? [] : Editable.SelectMany(task =>
        {
            var codec = task.Settings.AudioCodec!.Value;
            var channels = task.Tracks.Where(track => track.Stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                .Select(track => TranscodePlan.SourceChannels(track.Stream)).DefaultIfEmpty(2);
            return channels.SelectMany(count => AudioOutputCodecInfo.Bitrates(codec, AudioOutputCodecInfo.OutputChannels(codec,
                AudioOutputCodecInfo.Layouts(codec, count).Contains(task.Settings.AudioLayout) ? task.Settings.AudioLayout : AudioOutputLayout.Original, count)));
        }).Concat(settings.Select(item => item.AudioBitrateKbps ?? 0)).Where(bitrate => bitrate > 0).Distinct().Order().ToArray();
        AudioBitrate.Refresh([new(null, Strings.String_Transcoder_Encoder_Automatic), .. bitrates.Select(bitrate =>
            new TranscodeChoice<int?>(bitrate, TranscodeText.Bitrate(bitrate)))], settings.Select(item => item.AudioBitrateKbps).ToArray(), multiple);
    }

    /// <summary>选中的任务实际会用的编码器；还不能确定或各任务不同时为空。</summary>
    private TranscodeVideoEncoder? ActualEncoder()
    {
        var encoders = Editable.Select(ActualEncoder).Distinct().Take(2).ToArray();
        return encoders.Length == 1 ? encoders[0] : null;
    }

    private TranscodeVideoEncoder? ActualEncoder(TranscodeTaskItem task) =>
        task.Settings.Encoder != TranscodeVideoEncoder.Automatic ? task.Settings.Encoder
        : supports is not null && task.Video is { } video ? TranscodePlan.AutomaticEncoder(video, task.Settings, supports) : null;

    /// <summary>编码器和编码都确定时，在名称后注明它的预设；编码器中相同的速度只列一次。</summary>
    private TranscodeChoice<TranscodeSpeed>[] SpeedChoices(TranscodeTaskSettings[] settings)
    {
        var speeds = Enum.GetValues<TranscodeSpeed>();
        if (ActualEncoder() is not { } encoder || settings.Select(item => item.VideoCodec).Distinct().Count() != 1)
            return Choices(speeds, TranscodeText.Speed);
        string Preset(TranscodeSpeed speed) => VideoTranscodeEncoder.PresetName(encoder, settings[0].VideoCodec, speed);
        return Choices(speeds.OrderByDescending(speed => settings.Any(item => item.Speed == speed)).DistinctBy(Preset).Order(),
            speed => $"{TranscodeText.Speed(speed)} · {Preset(speed)}");
    }

    private static TranscodeChoice<T>[] Choices<T>(IEnumerable<T> values, Func<T, string> text) =>
        values.Select(value => new TranscodeChoice<T>(value, text(value))).ToArray();

    private static decimal? Same(IEnumerable<decimal?> values)
    {
        var distinct = values.Distinct().Take(2).ToArray();
        return distinct.Length == 1 ? distinct[0] : null;
    }

    private static TranscodeRateControl RateControlOf(TranscodeTaskSettings settings) =>
        settings.BitrateKbps is not null ? TranscodeRateControl.Bitrate
        : settings.ConstantQuality is not null ? TranscodeRateControl.ConstantQuality : TranscodeRateControl.Quality;

    /// <summary>可以选择的编码器：自动、软件编码，以及支持全部选中任务的显卡；已经选用但不能用的仍然列出并注明。</summary>
    private IReadOnlyList<TranscodeChoice<TranscodeVideoEncoder>> EncoderChoices()
    {
        var targets = Editable;
        // 各任务的编码不同时，只要有一个需要实验性的编码就注明。
        string Name(TranscodeVideoEncoder encoder) => targets.Select(task => TranscodeText.Encoder(encoder, task.Settings.VideoCodec))
            .MaxBy(text => text.Length) ?? TranscodeText.Encoder(encoder, TranscodeVideoCodec.Hevc);

        var automatic = Strings.String_Transcoder_Encoder_Automatic;
        if (supports is not null)
        {
            // 按改为自动之后的结果显示，与当前选用的编码器无关。
            var actual = targets.Where(task => task.Video is not null).Select(task => TranscodePlan.AutomaticEncoder(task.Video!,
                task.Settings with { Encoder = TranscodeVideoEncoder.Automatic }, supports)).Distinct().Take(2).ToArray();
            if (actual.Length == 1)
                automatic = string.Format(Strings.String_Transcoder_Encoder_AutomaticResult, Name(actual[0]));
        }
        var choices = new List<TranscodeChoice<TranscodeVideoEncoder>> { new(TranscodeVideoEncoder.Automatic, automatic) };
        foreach (var encoder in HardwareEncoders)
        {
            var available = supports is not null && targets.All(task => supports.Any(support => support.Encoder == encoder &&
                support.Codec == task.Settings.VideoCodec &&
                (task.Video is not { } video || support.TenBit == TranscodePlan.IsTenBit(video, (task.Settings with { Encoder = encoder }).WithoutUnsupportedOptions()))));
            if (available)
                choices.Add(new(encoder, Name(encoder)));
            else if (targets.Any(task => task.Settings.Encoder == encoder))
                choices.Add(new(encoder, supports is null ? Name(encoder) : string.Format(Strings.String_Transcoder_Encoder_Unavailable, Name(encoder))));
        }
        choices.Add(new(TranscodeVideoEncoder.Software, Strings.String_Transcoder_Encoder_Software));
        return choices;
    }

    private string FormatEncoderHint(TranscodeTaskSettings[] settings)
    {
        if (supports is null)
            return Strings.String_Transcoder_Encoder_Detecting;
        var hints = new List<string>();
        if (settings.Any(item => HardwareEncoderSupport.IsExperimentalEncoder(item.Encoder, item.VideoCodec)))
            hints.Add(Strings.String_Transcoder_Encoder_ExperimentalHint);
        foreach (var task in Editable.Where(task => task.Video is { IsHdr: true } or { DolbyVisionProfile: not null }))
        {
            var video = task.Video!;
            var encoder = ActualEncoder(task);
            if (task.Problem != TranscodeProblem.None)
                continue;
            var canKeep = TranscodePlan.CanKeepDolbyVision(video, task.Settings);
            if (video.DolbyVisionProfile is not null &&
                (!canKeep || task.Settings.VideoCodec != TranscodeVideoCodec.Hevc || encoder != TranscodeVideoEncoder.Software))
                hints.Add(canKeep ? Strings.String_Transcoder_Encoder_DropsDolbyVision : Strings.String_Transcoder_Encoder_CannotKeepDolbyVision);
            else if (task.Settings.VideoCodec == TranscodeVideoCodec.Av1)
                hints.Add(Strings.String_Transcoder_Encoder_DropsDynamicHdr);
        }
        return string.Join(Environment.NewLine, hints.Distinct());
    }

    private static IReadOnlyList<TranscodePreset> BuiltInPresets() =>
    [
        new(Strings.String_Transcoder_Preset_Compatible, new() { Container = "mp4", VideoCodec = TranscodeVideoCodec.H264 }),
        new(Strings.String_Transcoder_Preset_Compact, new() { Container = "mkv", VideoCodec = TranscodeVideoCodec.Hevc }),
        new(Strings.String_Transcoder_Preset_Smallest, new() { Container = "mkv", VideoCodec = TranscodeVideoCodec.Av1 })
    ];

    private IReadOnlyList<TranscodeChoice<TranscodePreset>> PresetChoices() =>
        Choices(BuiltInPresets().Concat(Preferences.Presets), preset => preset.Name);

    // 自己存的优先：与内置预设设置相同时也能选中并删除它。
    private TranscodePreset? FindPreset(TranscodeTaskSettings settings) =>
        Preferences.Presets.Concat(BuiltInPresets()).FirstOrDefault(preset => preset.Settings == settings);

    private bool CanSavePreset => HasTasks && Common(task => task.Settings) is not null &&
                                  Preferences.Presets.Count < TranscodePreferences.MaximumPresets;

    /// <summary>显示名称输入框。</summary>
    [RelayCommand(CanExecute = nameof(CanSavePreset))]
    private void SavePreset()
    {
        NewPresetName = "";
        IsNamingPreset = true;
    }

    private bool CanConfirmPreset => CanSavePreset && NewPresetName.Trim() is { Length: > 0 and <= TranscodePreferences.MaximumPresetNameLength } name &&
                                     BuiltInPresets().All(preset => preset.Name != name);

    /// <summary>用输入的名称保存当前设置；名称已经存在时替换原来的预设。</summary>
    [RelayCommand(CanExecute = nameof(CanConfirmPreset))]
    private void ConfirmPreset()
    {
        if (Common(task => task.Settings) is not { } settings)
            return;
        var preset = new TranscodePreset(NewPresetName.Trim(), settings);
        Save(Preferences with { Presets = [.. Preferences.Presets.Where(item => item.Name != preset.Name), preset] });
        IsNamingPreset = false;
        Refresh();
    }

    [RelayCommand]
    private void CancelPreset() => IsNamingPreset = false;

    /// <summary>当前设置来自自己存的预设，可以删除它。</summary>
    public bool CanDeletePreset => Preset.Selected is { } selected && Preferences.Presets.Contains(selected.Value);

    [RelayCommand(CanExecute = nameof(CanDeletePreset))]
    private void DeletePreset()
    {
        Save(Preferences with { Presets = Preferences.Presets.Where(preset => preset != Preset.Selected!.Value).ToArray() });
        Refresh();
    }
}
