using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Linq;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Transcoding;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private static readonly Dictionary<string, TranscodeVideoCodec> VideoCodecNames = new()
    {
        ["h264"] = TranscodeVideoCodec.H264, ["hevc"] = TranscodeVideoCodec.Hevc, ["av1"] = TranscodeVideoCodec.Av1
    };

    private static readonly Dictionary<string, TranscodeVideoEncoder> VideoEncoderNames = new()
    {
        ["auto"] = TranscodeVideoEncoder.Automatic, ["software"] = TranscodeVideoEncoder.Software,
        ["nvidia"] = TranscodeVideoEncoder.Nvidia, ["intel"] = TranscodeVideoEncoder.Intel,
        ["amd"] = TranscodeVideoEncoder.Amd, ["apple"] = TranscodeVideoEncoder.Apple
    };

    private static readonly Dictionary<string, TranscodeQuality> QualityNames = new()
    {
        ["highest"] = TranscodeQuality.Highest, ["higher"] = TranscodeQuality.Higher, ["balanced"] = TranscodeQuality.Balanced,
        ["smaller"] = TranscodeQuality.Smaller, ["smallest"] = TranscodeQuality.Smallest
    };

    private static readonly Dictionary<string, TranscodeSpeed> SpeedNames = new()
    {
        ["slowest"] = TranscodeSpeed.Slowest, ["slow"] = TranscodeSpeed.Slow, ["balanced"] = TranscodeSpeed.Balanced,
        ["fast"] = TranscodeSpeed.Fast, ["fastest"] = TranscodeSpeed.Fastest
    };

    private static readonly Dictionary<string, TranscodeBitDepth> BitDepthNames = new()
    {
        ["8"] = TranscodeBitDepth.Eight, ["10"] = TranscodeBitDepth.Ten
    };

    private static readonly Dictionary<string, TranscodeTune> TuneNames = new()
    {
        ["film"] = TranscodeTune.Film, ["animation"] = TranscodeTune.Animation, ["grain"] = TranscodeTune.Grain
    };

    private static readonly Dictionary<string, int> HeightNames = Numbers(TranscodeTaskSettings.Heights);
    private static readonly Dictionary<string, double> FrameRateNames = Numbers(TranscodeTaskSettings.FrameRates);
    private static readonly Dictionary<string, int> KeyFrameIntervalNames = Numbers(TranscodeTaskSettings.KeyFrameIntervals);

    /// <summary>编码与编码器在命令行上的写法，也用于 JSON 输出。</summary>
    internal static string NameOf(TranscodeVideoCodec codec) => VideoCodecNames.First(entry => entry.Value == codec).Key;

    internal static string NameOf(TranscodeVideoEncoder encoder) => VideoEncoderNames.First(entry => entry.Value == encoder).Key;

    private static Dictionary<string, T> Numbers<T>(IEnumerable<T> values) where T : IFormattable =>
        values.ToDictionary(value => value.ToString(null, CultureInfo.InvariantCulture));

    private Command AddTranscodeCommand(CLIText text)
    {
        var transcode = AddCommand("transcode", text.String_Transcode_Description);
        var input = AddArgument(transcode, "input", text.String_Transcode_Input);
        var output = AddOutput(transcode, text.String_Transcode_OutputOption);
        var overwrite = AddOverwrite(transcode);
        var ranges = AddRepeatable("--range", text.String_Transcode_RangeOption, "start:end",
            value => TryParseCutRange(value, out _) ? null : text.String_Cut_InvalidRange(value));
        var remove = AddSwitch("--remove", text.String_Cut_RemoveOption);
        var points = AddValueOption(transcode, "--points", text.String_Transcode_PointsOption, "file", _ => null);

        var codec = AddChoice("--codec", text.String_Transcode_CodecOption, VideoCodecNames);
        var encoder = AddChoice("--encoder", text.String_Transcode_EncoderOption, VideoEncoderNames);
        var quality = AddValueOption(transcode, "--quality", text.String_Transcode_QualityOption, string.Join('|', QualityNames.Keys) + "|N",
            value => QualityNames.ContainsKey(value) || TryParseNumber(value, out _) ? null
                : text.String_Arguments_InvalidValue(value, "--quality", string.Join(", ", QualityNames.Keys) + ", N"));
        var bitrate = AddBitrate("--bitrate", text.String_Transcode_BitrateOption);
        var maximumBitrate = AddBitrate("--max-bitrate", text.String_Transcode_MaxBitrateOption);
        var twoPass = AddSwitch("--two-pass", text.String_Transcode_TwoPassOption);
        var speed = AddChoice("--speed", text.String_Transcode_SpeedOption, SpeedNames);
        var bitDepth = AddChoice("--bit-depth", text.String_Transcode_BitDepthOption, BitDepthNames);
        var tune = AddChoice("--tune", text.String_Transcode_TuneOption, TuneNames);
        var height = AddChoice("--height", text.String_Transcode_HeightOption, HeightNames);
        var frameRate = AddChoice("--frame-rate", text.String_Transcode_FrameRateOption, FrameRateNames);
        var keyFrameInterval = AddChoice("--keyframe-interval", text.String_Transcode_KeyFrameIntervalOption, KeyFrameIntervalNames);
        var keepInterlaced = AddSwitch("--keep-interlaced", text.String_Transcode_KeepInterlacedOption);

        var audio = AddValueOption(transcode, "--audio", text.String_Transcode_AudioOption, "copy|codec[,layout][,kbps]",
            value => TryParseAudio(value, out _) ? null : text.String_Transcode_InvalidAudio(value));
        var audioDelay = AddValueOption(transcode, "--audio-delay-ms", text.String_Transcode_AudioDelayOption, "ms",
            value => TryParseAudioDelay(value, out _) ? null
                : text.String_Merge_InvalidAudioDelay(value, -MaximumAudioDelayMs, MaximumAudioDelayMs));
        var tracks = AddRepeatable("--track", text.String_Transcode_TrackOption, "N",
            value => TryParseStreamIndex(value, out _) ? null : text.String_Transcode_InvalidTrack(value));
        var languages = AddRepeatable("--track-language", text.String_Transcode_TrackLanguageOption, "N=code",
            value => TryParseStreamLanguage(value, out _) ? null
                : text.String_Remux_InvalidSetting("--track-language", value, SettingFormat(text, TrackProperty.Language)));
        var ffmpegRoot = AddValueOption(transcode, "--ffmpeg-root", text.String_Remux_FFmpegRootOption, "dir", _ => null);

        _sectionedHelp.Add(transcode);
        GroupOptions(OptionGroup.Output, output, overwrite);
        GroupOptions(OptionGroup.Range, ranges, remove, points);
        GroupOptions(OptionGroup.Video, codec, encoder, quality, bitrate, maximumBitrate, twoPass, speed, bitDepth, tune, height, frameRate,
            keyFrameInterval, keepInterlaced);
        GroupOptions(OptionGroup.Audio, audio, audioDelay);
        GroupOptions(OptionGroup.Tracks, tracks, languages);
        GroupOptions(OptionGroup.General, ffmpegRoot);

        _commandChecks.Add(transcode, result =>
        {
            if (OutputRequiredFor(result, output, [overwrite, ranges, remove, points, codec, encoder, quality, bitrate, maximumBitrate,
                    twoPass, speed, bitDepth, tune, height, frameRate, keyFrameInterval, keepInterlaced, audio, audioDelay, tracks,
                    languages]) is { } missing)
                return missing;
            if (Given(result, ranges) && Given(result, points))
                return text.String_Cut_RangeSource;
            if (result.GetValue(remove) && !Given(result, ranges))
                return text.String_Cut_RemoveNeedsRange;
            if (ReadLanguages(result).GroupBy(entry => entry.Index).FirstOrDefault(track => track.Distinct().Count() > 1) is { } repeated)
                return text.String_Cut_TrackLanguageRepeated(languages.Name, string.Join(", ", repeated.Distinct().Select(entry => entry.Code)));
            return FindVideoConflict(result);
        });
        transcode.SetAction((result, token) => Given(result, output)
            ? Commands.TranscodeAsync(text, result.GetValue(input)!, result.GetValue(output)!, new TranscodeOptions(ReadSettings(result))
            {
                Ranges = (result.GetValue(ranges) ?? []).Select(value => TryParseCutRange(value, out var range) ? range : default).ToArray(),
                Remove = result.GetValue(remove), PointsPath = result.GetValue(points),
                Tracks = Given(result, tracks)
                    ? (result.GetValue(tracks) ?? []).Select(value => TryParseStreamIndex(value, out var index) ? index : -1).ToArray() : null,
                Languages = ReadLanguages(result).Distinct().ToDictionary(entry => entry.Index, entry => entry.Code),
                AudioDelayMs = result.GetValue(audioDelay) is { } delay && TryParseAudioDelay(delay, out var milliseconds) ? milliseconds : 0
            }, result.GetValue(ffmpegRoot), JsonResult, token, result.GetValue(overwrite))
            : Commands.DescribeInputAsync(text, result.GetValue(input)!, InputView.Tracks, result.GetValue(ffmpegRoot), JsonResult, token));
        return transcode;

        Option<string[]> AddRepeatable(string name, string description, string helpName, Func<string, string?> check)
        {
            var option = new Option<string[]>(name) { Description = description, HelpName = helpName, Arity = ArgumentArity.ZeroOrMore };
            transcode.Options.Add(option);
            _checks.Add(option, (check, false, true));
            return option;
        }

        Option<bool> AddSwitch(string name, string description)
        {
            var option = new Option<bool>(name) { Description = description, Arity = ArgumentArity.Zero };
            transcode.Options.Add(option);
            return option;
        }

        Option<string> AddChoice<T>(string name, string description, Dictionary<string, T> choices) =>
            AddValueOption(transcode, name, description, string.Join('|', choices.Keys), value => choices.ContainsKey(value) ? null
                : text.String_Arguments_InvalidValue(value, name, string.Join(", ", choices.Keys)));

        Option<string> AddBitrate(string name, string description) => AddValueOption(transcode, name, description, "kbps",
            value => TryParseBitrate(value, out _) ? null : text.String_Transcode_InvalidBitrate(name, value,
                TranscodeTaskSettings.LowestBitrateKbps, TranscodeTaskSettings.HighestBitrateKbps));

        (int Index, string Code)[] ReadLanguages(ParseResult result) => (result.GetValue(languages) ?? [])
            .Select(value => TryParseStreamLanguage(value, out var entry) ? entry : default).ToArray();

        static T Choice<T>(ParseResult result, Option<string> option, Dictionary<string, T> choices, T fallback) =>
            result.GetValue(option) is { } value && choices.TryGetValue(value, out var chosen) ? chosen : fallback;

        int? Bitrate(ParseResult result, Option<string> option) =>
            result.GetValue(option) is { } value && TryParseBitrate(value, out var kbps) ? kbps : null;

        TranscodeTaskSettings ReadSettings(ParseResult result)
        {
            var defaults = new TranscodeTaskSettings();
            var spec = result.GetValue(audio) is { } value && TryParseAudio(value, out var parsed) ? parsed : null;
            return defaults with
            {
                VideoCodec = Choice(result, codec, VideoCodecNames, defaults.VideoCodec),
                Encoder = Choice(result, encoder, VideoEncoderNames, defaults.Encoder),
                Quality = Choice(result, quality, QualityNames, defaults.Quality),
                ConstantQuality = result.GetValue(quality) is { } number && TryParseNumber(number, out var constant) ? constant : null,
                BitrateKbps = Bitrate(result, bitrate), MaximumBitrateKbps = Bitrate(result, maximumBitrate),
                TwoPass = result.GetValue(twoPass), Speed = Choice(result, speed, SpeedNames, defaults.Speed),
                BitDepth = Choice(result, bitDepth, BitDepthNames, defaults.BitDepth), Tune = Choice(result, tune, TuneNames, defaults.Tune),
                MaximumHeight = result.GetValue(height) is { } rows ? HeightNames[rows] : null,
                FrameRate = result.GetValue(frameRate) is { } rate ? FrameRateNames[rate] : null,
                KeyFrameSeconds = Choice(result, keyFrameInterval, KeyFrameIntervalNames, defaults.KeyFrameSeconds),
                Deinterlace = !result.GetValue(keepInterlaced),
                AudioCodec = spec?.Codec, AudioLayout = spec?.Layout ?? AudioOutputLayout.Original, AudioBitrateKbps = spec?.BitrateKbps
            };
        }

        // 桌面端把不能同时使用的选项隐藏起来，命令行逐个检查并指明是哪一个。
        string? FindVideoConflict(ParseResult result)
        {
            if (Given(result, quality) && Given(result, bitrate))
                return text.String_Transcode_QualityOrBitrate;
            var settings = ReadSettings(result);
            if (settings is { TwoPass: true, BitrateKbps: null })
                return text.String_Transcode_TwoPassNeedsBitrate;
            if (!settings.Allows(video => video))
                return Conflict(codec);
            if (settings.ConstantQuality is { } value && TranscodeTaskSettings.ConstantQualityRange(settings.VideoCodec, settings.Encoder)
                    is var (lowest, highest) && (value < lowest || value > highest))
                return text.String_Transcode_InvalidQuality(result.GetValue(quality)!, lowest, highest);
            if (settings.TwoPass && !settings.Allows(video => video with { TwoPass = true }))
                return Conflict(twoPass);
            if (!settings.Allows(video => video with { BitDepth = settings.BitDepth }))
                return Conflict(bitDepth);
            if (!settings.Allows(video => video with { Tune = settings.Tune }))
                return Conflict(tune);
            if (settings.MaximumBitrateKbps is not { } maximum)
                return null;
            if (!settings.Allows(video => video with { MaximumBitrateKbps = TranscodeTaskSettings.HighestBitrateKbps }))
                return Conflict(maximumBitrate);
            var minimum = settings.BitrateKbps ??
                          (settings.Encoder == TranscodeVideoEncoder.Nvidia ? VideoTranscodeSettings.LowestNvidiaMaximumKbps : 0);
            return maximum < minimum ? text.String_Transcode_MaxBitrateTooLow(minimum) : null;

            string Conflict(Option option) =>
                text.String_Transcode_UnsupportedOption(option.Name, NameOf(settings.VideoCodec), NameOf(settings.Encoder));
        }
    }

    private static bool TryParseNumber(string value, out double number) =>
        double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

    private static bool TryParseBitrate(string value, out int kbps) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out kbps) &&
        kbps is >= TranscodeTaskSettings.LowestBitrateKbps and <= TranscodeTaskSettings.HighestBitrateKbps;

    private static bool TryParseStreamIndex(string value, out int index) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out index);

    /// <summary>为一条轨道指定的语言，写作 流索引=代码，代码留空表示不写语言。</summary>
    private static bool TryParseStreamLanguage(string value, out (int Index, string Code) entry)
    {
        var parsed = TryParseTrackSetting(value, TrackProperty.Language, out var track, out var code) && track.Source is null;
        entry = (track.Index, code);
        return parsed;
    }

    /// <summary>
    /// 音轨的处理方式：copy 或 编码[,布局][,码率]，写法与 cut 的音频输出相同，但不能指定语言，也不能转为 PCM。
    /// copy 时 <paramref name="spec"/> 为 null。无损编码不接受码率。
    /// </summary>
    internal static bool TryParseAudio(string value, out AudioOutputSpec? spec)
    {
        spec = null;
        if (value == "copy")
            return true;
        return AudioOutputSpec.TryParse(value, out spec) && spec!.Language is null &&
               TranscodeTaskSettings.AudioCodecs.Contains(spec.Codec) &&
               (spec.BitrateKbps is null || !AudioOutputCodecInfo.IsLossless(spec.Codec) && spec.BitrateKbps is >= 32 and <= 1024);
    }
}
