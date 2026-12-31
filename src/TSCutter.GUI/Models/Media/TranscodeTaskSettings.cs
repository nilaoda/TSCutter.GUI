using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.FFmpeg.Transcoding;

namespace TSCutter.GUI.Models.Media;

/// <summary>转码台中一个任务的设置；预设和上次使用的设置也按它保存。</summary>
public sealed record TranscodeTaskSettings
{
    public const int LowestBitrateKbps = 100;
    public const int HighestBitrateKbps = 200_000;
    public const int DefaultBitrateKbps = 8_000;
    /// <summary>按画质编码时，刚开始限制最大码率所用的值；按平均码率编码时取平均码率的两倍。</summary>
    public const int DefaultMaximumBitrateKbps = 20_000;
    public const int DefaultKeyFrameSeconds = 4;

    public static IReadOnlyList<string> Containers { get; } = ["mp4", "mkv", "ts"];
    public static IReadOnlyList<int> Heights { get; } = [2160, 1440, 1080, 720, 576, 480];
    public static IReadOnlyList<double> FrameRates { get; } = [23.976, 24, 25, 29.97, 30, 50, 59.94, 60];
    public static IReadOnlyList<int> KeyFrameIntervals { get; } = [1, 2, 4, 5, 10];
    public static IReadOnlyList<AudioOutputCodec> AudioCodecs { get; } =
        [AudioOutputCodec.Aac, AudioOutputCodec.Ac3, AudioOutputCodec.Eac3, AudioOutputCodec.Flac];

    public string Container { get; init; } = "mkv";
    public TranscodeVideoCodec VideoCodec { get; init; } = TranscodeVideoCodec.Hevc;
    public TranscodeVideoEncoder Encoder { get; init; } = TranscodeVideoEncoder.Automatic;
    public TranscodeQuality Quality { get; init; } = TranscodeQuality.Balanced;
    /// <summary>直接指定编码器的画质数值；为空时按 <see cref="Quality"/>。</summary>
    public double? ConstantQuality { get; init; }
    /// <summary>平均码率；不为空时优先于画质。</summary>
    public int? BitrateKbps { get; init; }
    /// <summary>码率上限；为空时不限制。</summary>
    public int? MaximumBitrateKbps { get; init; }
    /// <summary>编码两遍，只用于平均码率。</summary>
    public bool TwoPass { get; init; }
    public TranscodeBitDepth BitDepth { get; init; }
    public TranscodeTune Tune { get; init; }
    public int KeyFrameSeconds { get; init; } = DefaultKeyFrameSeconds;
    public TranscodeSpeed Speed { get; init; } = TranscodeSpeed.Balanced;
    public int? MaximumHeight { get; init; }
    /// <summary>输出帧率；为空时与来源相同，去隔行后为两倍。</summary>
    public double? FrameRate { get; init; }
    public bool Deinterlace { get; init; } = true;
    /// <summary>音轨转成的编码；为空时原样复制，格式放不下的音轨转为 AAC。</summary>
    public AudioOutputCodec? AudioCodec { get; init; }
    /// <summary>音轨转码的码率；为空时按编码与声道数取默认值。</summary>
    public int? AudioBitrateKbps { get; init; }
    public AudioOutputLayout AudioLayout { get; init; }

    public VideoTranscodeSettings ToVideoSettings() => new(VideoCodec)
    {
        Encoder = Encoder, Quality = Quality, ConstantQuality = ConstantQuality, BitrateKbps = BitrateKbps, Speed = Speed,
        MaximumHeight = MaximumHeight, Deinterlace = Deinterlace, MaximumBitrateKbps = MaximumBitrateKbps, TwoPass = TwoPass,
        BitDepth = BitDepth, Tune = Tune, KeyFrameSeconds = KeyFrameSeconds, FrameRate = FrameRate
    };

    /// <summary>所选的编码器与码率控制方式支持某个选项；<paramref name="option"/> 在其他选项都取默认值的设置上选用它。</summary>
    public bool Allows(Func<VideoTranscodeSettings, VideoTranscodeSettings> option) =>
        option(new(VideoCodec) { BitrateKbps = BitrateKbps }).IsSupportedBy(Encoder);

    /// <summary>编码器或码率控制方式改变后，去掉不再支持的选项；最大码率不低于平均码率，也不低于显卡的下限。</summary>
    public TranscodeTaskSettings WithoutUnsupportedOptions() => this with
    {
        TwoPass = TwoPass && BitrateKbps is not null && Allows(video => video with { TwoPass = true }),
        MaximumBitrateKbps = MaximumBitrateKbps is { } maximum && Allows(video => video with { MaximumBitrateKbps = HighestBitrateKbps })
            ? Math.Max(maximum, BitrateKbps ?? (Encoder == TranscodeVideoEncoder.Nvidia ? VideoTranscodeSettings.LowestNvidiaMaximumKbps : 0)) : null,
        BitDepth = Allows(video => video with { BitDepth = BitDepth }) ? BitDepth : TranscodeBitDepth.Automatic,
        Tune = Allows(video => video with { Tune = Tune }) ? Tune : TranscodeTune.None
    };

    /// <summary>画质数值越大画质越高；其他编码器都是越小越高。</summary>
    public static bool HigherConstantQualityIsBetter(TranscodeVideoEncoder encoder) => encoder == TranscodeVideoEncoder.Apple;

    /// <summary>编码器的画质数值范围；自动选择时取各编码器都接受的范围。</summary>
    public static (int Minimum, int Maximum) ConstantQualityRange(TranscodeVideoCodec codec, TranscodeVideoEncoder encoder) =>
        encoder == TranscodeVideoEncoder.Apple ? (1, 100) : codec != TranscodeVideoCodec.Av1 ? (1, 51) : encoder switch
        {
            TranscodeVideoEncoder.Software => (1, 63),
            TranscodeVideoEncoder.Amd => (1, 255),
            _ => (1, 51)
        };

    /// <summary>改为直接指定数值时的初始值，与“均衡”档相近；Apple 芯片取 24/25 帧时的值。</summary>
    public static int DefaultConstantQuality(TranscodeVideoCodec codec, TranscodeVideoEncoder encoder) =>
        encoder == TranscodeVideoEncoder.Apple ? 71 : codec != TranscodeVideoCodec.Av1 ? 22 : encoder == TranscodeVideoEncoder.Amd ? 110 : 30;

    /// <summary>换成另一种编码或编码器：画质数值的含义随之改变，重新取初始值；AV1 不能写入 TS，改为 MKV。</summary>
    public TranscodeTaskSettings WithEncoder(TranscodeVideoCodec codec, TranscodeVideoEncoder encoder) => this with
    {
        VideoCodec = codec, Encoder = encoder,
        Container = codec == TranscodeVideoCodec.Av1 && Container == "ts" ? "mkv" : Container,
        ConstantQuality = ConstantQuality is null || codec == VideoCodec && encoder == Encoder
            ? ConstantQuality : DefaultConstantQuality(codec, encoder)
    };

    /// <summary>配置文件中超出范围的值改为默认值。</summary>
    public TranscodeTaskSettings Normalize()
    {
        var fallback = new TranscodeTaskSettings();
        var codec = Enum.IsDefined(VideoCodec) ? VideoCodec : fallback.VideoCodec;
        var encoder = Enum.IsDefined(Encoder) ? Encoder : fallback.Encoder;
        var (minimum, maximum) = ConstantQualityRange(codec, encoder);
        return (this with
        {
            VideoCodec = codec, Encoder = encoder,
            Container = !Containers.Contains(Container) || codec == TranscodeVideoCodec.Av1 && Container == "ts" ? fallback.Container : Container,
            Quality = Enum.IsDefined(Quality) ? Quality : fallback.Quality,
            Speed = Enum.IsDefined(Speed) ? Speed : fallback.Speed,
            ConstantQuality = ConstantQuality is { } quality && quality >= minimum && quality <= maximum ? quality : null,
            BitrateKbps = BitrateKbps is >= LowestBitrateKbps and <= HighestBitrateKbps ? BitrateKbps : null,
            MaximumBitrateKbps = MaximumBitrateKbps is >= LowestBitrateKbps and <= HighestBitrateKbps ? MaximumBitrateKbps : null,
            BitDepth = Enum.IsDefined(BitDepth) ? BitDepth : fallback.BitDepth,
            Tune = Enum.IsDefined(Tune) ? Tune : fallback.Tune,
            KeyFrameSeconds = KeyFrameIntervals.Contains(KeyFrameSeconds) ? KeyFrameSeconds : fallback.KeyFrameSeconds,
            MaximumHeight = MaximumHeight is { } height && Heights.Contains(height) ? height : null,
            FrameRate = FrameRate is { } rate && FrameRates.Contains(rate) ? rate : null,
            AudioCodec = AudioCodec is { } audio && AudioCodecs.Contains(audio) ? audio : null,
            AudioBitrateKbps = AudioBitrateKbps is >= 32 and <= 1024 ? AudioBitrateKbps : null,
            AudioLayout = Enum.IsDefined(AudioLayout) ? AudioLayout : fallback.AudioLayout
        }).WithoutUnsupportedOptions();
    }
}

/// <summary>用户保存的预设。</summary>
public sealed record TranscodePreset(string Name, TranscodeTaskSettings Settings);

/// <summary>转码台记住的内容：上次使用的设置、自己存的预设和输出文件夹。</summary>
public sealed record TranscodePreferences
{
    public const int MaximumPresets = 50;
    public const int MaximumPresetNameLength = 60;

    public TranscodeTaskSettings LastSettings { get; init; } = new();
    public IReadOnlyList<TranscodePreset> Presets { get; init; } = [];
    /// <summary>输出文件夹；为空时与来源文件相同。</summary>
    public string? OutputFolder { get; init; }

    public TranscodePreferences Normalize() => this with
    {
        LastSettings = (LastSettings ?? new()).Normalize(),
        Presets = (Presets ?? []).Where(preset => preset?.Settings is not null && !string.IsNullOrWhiteSpace(preset.Name))
            .DistinctBy(preset => preset.Name).Take(MaximumPresets)
            .Select(preset => preset with { Settings = preset.Settings.Normalize() }).ToArray(),
        OutputFolder = string.IsNullOrWhiteSpace(OutputFolder) ? null : OutputFolder
    };
}
