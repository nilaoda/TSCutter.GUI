using System.Text.Json;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Media;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.Transcoding;

public sealed class TranscodePlanTests
{
    private static readonly MediaMuxVideoFormat Hd = new(1920, 1080, false, 8, false, null, false);
    private static readonly MediaMuxVideoFormat Interlaced = Hd with { IsInterlaced = true };
    private static readonly MediaMuxVideoFormat Hdr = new(3840, 2160, false, 10, true, null, false);
    private static readonly HardwareEncoderSupport NvidiaHevc = new(TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.Hevc, false);

    internal static MediaMuxStream Stream(int index, AVMediaType type, AVCodecID codec, params string[] containers) =>
        new(index, type, codec, codec.ToString()["AV_CODEC_ID_".Length..].ToLowerInvariant(), "", "", "", 0, containers);

    internal static MediaMuxSource Source(string path, params MediaMuxStream[] streams) =>
        new(path, 1000, DateTime.UnixEpoch, "mpegts", 60, streams);

    [Fact]
    public void ProblemsAreFoundBeforeStarting()
    {
        var h264 = new TranscodeTaskSettings { VideoCodec = TranscodeVideoCodec.H264 };
        var hevc = new TranscodeTaskSettings();
        var nvidia = hevc with { Encoder = TranscodeVideoEncoder.Nvidia };
        var profile5 = Hdr with { DolbyVisionProfile = 5, NeedsDolbyVision = true };

        Assert.Equal(TranscodeProblem.None, TranscodePlan.FindProblem(Hd, h264, []));
        Assert.Equal(TranscodeProblem.HdrWithH264, TranscodePlan.FindProblem(Hdr, h264, []));
        Assert.Equal(TranscodeProblem.None, TranscodePlan.FindProblem(profile5, hevc, []));
        Assert.Equal(TranscodeProblem.DolbyVisionNeedsSoftwareHevc, TranscodePlan.FindProblem(profile5, nvidia, [NvidiaHevc with { TenBit = true }]));
        Assert.Equal(TranscodeProblem.DolbyVisionNeedsSoftwareHevc,
            TranscodePlan.FindProblem(profile5, hevc with { VideoCodec = TranscodeVideoCodec.Av1 }, []));
        // 显卡支持 8 位不代表支持 10 位；检测完成前不判断。
        Assert.Equal(TranscodeProblem.None, TranscodePlan.FindProblem(Hd, nvidia, [NvidiaHevc]));
        Assert.Equal(TranscodeProblem.EncoderUnavailable, TranscodePlan.FindProblem(Hdr, nvidia, [NvidiaHevc]));
        Assert.Equal(TranscodeProblem.None, TranscodePlan.FindProblem(Hdr, nvidia, null));
    }

    [Fact]
    public void InterlacedH264NeedsSoftwareOnlyWhenTheFieldsAreKept()
    {
        var settings = new TranscodeTaskSettings { VideoCodec = TranscodeVideoCodec.H264, Encoder = TranscodeVideoEncoder.Nvidia, Deinterlace = false };
        HardwareEncoderSupport[] supports = [new(TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.H264, false)];
        Assert.Equal(TranscodeProblem.InterlacedNeedsSoftware, TranscodePlan.FindProblem(Interlaced, settings, supports));
        Assert.Equal(TranscodeProblem.None, TranscodePlan.FindProblem(Interlaced, settings with { Deinterlace = true }, supports));
        Assert.Equal(TranscodeProblem.None, TranscodePlan.FindProblem(Interlaced, settings with { MaximumHeight = 720 }, supports));
        Assert.Equal(TranscodeVideoEncoder.Software, TranscodePlan.AutomaticEncoder(Interlaced, settings, supports));
        Assert.Equal(TranscodeVideoEncoder.Nvidia, TranscodePlan.AutomaticEncoder(Interlaced, settings with { Deinterlace = true }, supports));
    }

    [Fact]
    public void TheAutomaticEncoderSkipsExperimentalOnesAndKeepsDolbyVision()
    {
        var settings = new TranscodeTaskSettings();
        HardwareEncoderSupport[] amd = [new(TranscodeVideoEncoder.Amd, TranscodeVideoCodec.Hevc, false)];
        Assert.Equal(TranscodeVideoEncoder.Software, TranscodePlan.AutomaticEncoder(Hd, settings, amd));
        Assert.Equal(TranscodeVideoEncoder.Nvidia, TranscodePlan.AutomaticEncoder(Hd, settings, [.. amd, NvidiaHevc]));
        Assert.Equal(TranscodeVideoEncoder.Software, TranscodePlan.AutomaticEncoder(Hdr with { DolbyVisionProfile = 8 }, settings,
            [NvidiaHevc with { TenBit = true }]));
    }

    [Fact]
    public void TracksThatDoNotFitAreConvertedOrLeftOut()
    {
        var video = Stream(0, AVMediaType.AVMEDIA_TYPE_VIDEO, AVCodecID.AV_CODEC_ID_H264, "mp4", "mkv", "ts") with { Video = Hd };
        var copied = Stream(1, AVMediaType.AVMEDIA_TYPE_AUDIO, AVCodecID.AV_CODEC_ID_AC3, "mp4", "mkv", "ts");
        var unsupported = Stream(2, AVMediaType.AVMEDIA_TYPE_AUDIO, AVCodecID.AV_CODEC_ID_PCM_BLURAY, "mkv");
        var bitmap = Stream(3, AVMediaType.AVMEDIA_TYPE_SUBTITLE, AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE, "mkv");
        var text = Stream(4, AVMediaType.AVMEDIA_TYPE_SUBTITLE, AVCodecID.AV_CODEC_ID_SUBRIP, "mp4", "mkv") with
        {
            SubtitleConversions = new Dictionary<string, AVCodecID> { ["mp4"] = AVCodecID.AV_CODEC_ID_MOV_TEXT }
        };
        var mp4 = new TranscodeTaskSettings { Container = "mp4" };

        Assert.Equal(TranscodeTrackAction.Encode, TranscodePlan.Plan(video, mp4).Action);
        Assert.Equal(new(TranscodeTrackAction.Copy), TranscodePlan.Plan(copied, mp4));
        Assert.Equal(new(TranscodeTrackAction.Encode, new AudioTranscodeSettings(AudioOutputCodec.Aac), true), TranscodePlan.Plan(unsupported, mp4));
        Assert.Equal(new(TranscodeTrackAction.Encode, new AudioTranscodeSettings(AudioOutputCodec.Flac)),
            TranscodePlan.Plan(copied, mp4 with { Container = "mkv", AudioCodec = AudioOutputCodec.Flac }));
        // FLAC 不能写入 TS。
        Assert.True(TranscodePlan.Plan(copied, mp4 with { Container = "ts", AudioCodec = AudioOutputCodec.Flac }).IsFallback);
        Assert.Equal(TranscodeTrackAction.Exclude, TranscodePlan.Plan(bitmap, mp4).Action);
        Assert.Equal(TranscodeTrackAction.ConvertSubtitle, TranscodePlan.Plan(text, mp4).Action);

        var request = TranscodePlan.CreateRequest(Source("a.ts", video, copied, unsupported, bitmap, text), [0, 2, 3, 4], mp4, "a.mp4");
        Assert.Equal(new[] { 0, 2, 4 }, request.Tracks.Select(track => track.Stream.Index));
        Assert.IsType<VideoTranscodeSettings>(request.Tracks[0].Transcode);
        Assert.IsType<AudioTranscodeSettings>(request.Tracks[1].Transcode);
        Assert.Null(request.Tracks[2].Transcode);
    }

    [Fact]
    public void OnlyTheFirstVideosProgramIsIncludedByDefault()
    {
        var streams = new[]
        {
            Stream(0, AVMediaType.AVMEDIA_TYPE_VIDEO, AVCodecID.AV_CODEC_ID_H264, "ts") with { Video = Hd, Programs = [1] },
            Stream(1, AVMediaType.AVMEDIA_TYPE_AUDIO, AVCodecID.AV_CODEC_ID_AAC, "ts") with { Programs = [1] },
            Stream(2, AVMediaType.AVMEDIA_TYPE_VIDEO, AVCodecID.AV_CODEC_ID_H264, "ts") with { Video = Hd, Programs = [2] },
            Stream(3, AVMediaType.AVMEDIA_TYPE_AUDIO, AVCodecID.AV_CODEC_ID_AAC, "ts") with { Programs = [2] },
            Stream(4, AVMediaType.AVMEDIA_TYPE_SUBTITLE, AVCodecID.AV_CODEC_ID_DVB_SUBTITLE, "ts") with { Programs = [1, 2] }
        };
        var source = Source("a.ts", streams);
        Assert.Equal(new[] { 0, 1, 4 }, streams.Where(stream => TranscodePlan.IsIncludedByDefault(source, stream)).Select(stream => stream.Index));

        var plain = Source("a.mkv", streams.Select(stream => stream with { Programs = [] }).ToArray());
        Assert.Equal(new[] { 0, 1, 3, 4 }, plain.Streams.Where(stream => TranscodePlan.IsIncludedByDefault(plain, stream)).Select(stream => stream.Index));
    }

    [Fact]
    public void ChangingTheEncoderResetsTheQualityValueAndAnImpossibleFormat()
    {
        var settings = new TranscodeTaskSettings { Container = "ts", ConstantQuality = 18 };
        Assert.Equal(18, settings.WithEncoder(TranscodeVideoCodec.Hevc, TranscodeVideoEncoder.Automatic).ConstantQuality);
        var av1 = settings.WithEncoder(TranscodeVideoCodec.Av1, TranscodeVideoEncoder.Amd);
        Assert.Equal("mkv", av1.Container);
        Assert.Equal(110, av1.ConstantQuality);
        Assert.Null((settings with { ConstantQuality = null }).WithEncoder(TranscodeVideoCodec.Av1, TranscodeVideoEncoder.Software).ConstantQuality);
        // Apple 芯片的数值越大画质越高，不能沿用其他编码器的数值。
        var apple = settings.WithEncoder(TranscodeVideoCodec.Hevc, TranscodeVideoEncoder.Apple);
        Assert.Equal(71, apple.ConstantQuality);
        Assert.Equal(90, (apple with { ConstantQuality = 90 }).Normalize().ConstantQuality);
        Assert.Equal(22, apple.WithEncoder(TranscodeVideoCodec.Hevc, TranscodeVideoEncoder.Software).ConstantQuality);
    }

    [Fact]
    public void OptionsTheEncoderCannotHonorAreRemoved()
    {
        var settings = new TranscodeTaskSettings { BitrateKbps = 8000, MaximumBitrateKbps = 5000, TwoPass = true, Tune = TranscodeTune.Grain };
        // 最大码率不低于平均码率，其余保留。
        Assert.Equal(settings with { MaximumBitrateKbps = 8000 }, settings.WithoutUnsupportedOptions());
        var intel = (settings with { Encoder = TranscodeVideoEncoder.Intel }).WithoutUnsupportedOptions();
        Assert.Equal((false, TranscodeTune.None, 8000), (intel.TwoPass, intel.Tune, intel.MaximumBitrateKbps));
        Assert.Null((intel with { BitrateKbps = null }).WithoutUnsupportedOptions().MaximumBitrateKbps);
        Assert.False((settings with { BitrateKbps = null }).WithoutUnsupportedOptions().TwoPass);

        var tenBit = new TranscodeTaskSettings { VideoCodec = TranscodeVideoCodec.H264, BitDepth = TranscodeBitDepth.Ten };
        Assert.Equal(tenBit, tenBit.WithoutUnsupportedOptions());
        Assert.Equal(TranscodeBitDepth.Automatic, (tenBit with { Encoder = TranscodeVideoEncoder.Nvidia }).WithoutUnsupportedOptions().BitDepth);
    }

    [Fact]
    public void TheAutomaticEncoderFollowsTheChosenOptions()
    {
        HardwareEncoderSupport[] supports = [NvidiaHevc, NvidiaHevc with { Codec = TranscodeVideoCodec.H264 }, NvidiaHevc with { Encoder = TranscodeVideoEncoder.Intel }];
        var settings = new TranscodeTaskSettings { BitrateKbps = 5000 };
        Assert.Equal(TranscodeVideoEncoder.Nvidia, TranscodePlan.AutomaticEncoder(Hd, settings with { TwoPass = true }, supports));
        Assert.Equal(TranscodeVideoEncoder.Intel, TranscodePlan.AutomaticEncoder(Hd, settings, supports[2..]));
        Assert.Equal(TranscodeVideoEncoder.Software, TranscodePlan.AutomaticEncoder(Hd, settings with { TwoPass = true }, supports[2..]));
        Assert.Equal(TranscodeVideoEncoder.Software, TranscodePlan.AutomaticEncoder(Hd, settings with { Tune = TranscodeTune.Animation }, supports));
        // 本机的显卡只支持 8 位。
        Assert.Equal(TranscodeVideoEncoder.Software, TranscodePlan.AutomaticEncoder(Hd, settings with { BitDepth = TranscodeBitDepth.Ten }, supports));
        Assert.Equal(TranscodeProblem.EncoderUnavailable, TranscodePlan.FindProblem(Hd,
            settings with { BitDepth = TranscodeBitDepth.Ten, Encoder = TranscodeVideoEncoder.Nvidia }, supports));

        Assert.False(TranscodePlan.IsTenBit(Hd with { BitDepth = 10 }, settings with { BitDepth = TranscodeBitDepth.Eight }));
        Assert.True(TranscodePlan.IsTenBit(Hdr, settings with { BitDepth = TranscodeBitDepth.Eight }));
        Assert.False(TranscodePlan.CanKeepDolbyVision(Hd with { DolbyVisionProfile = 8 }, settings with { BitDepth = TranscodeBitDepth.Eight }));
    }

    [Fact]
    public void AudioSettingsFollowTheChannelsOfEachTrack()
    {
        var settings = new TranscodeTaskSettings { AudioCodec = AudioOutputCodec.Aac, AudioBitrateKbps = 320, AudioLayout = AudioOutputLayout.Stereo };
        MediaMuxStream Audio(int channels) =>
            Stream(1, AVMediaType.AVMEDIA_TYPE_AUDIO, AVCodecID.AV_CODEC_ID_AC3, "mp4", "mkv", "ts") with { Channels = channels };
        AudioTranscodeSettings Plan(int channels, TranscodeTaskSettings value) => TranscodePlan.Plan(Audio(channels), value).Audio!;

        Assert.Equal(new(AudioOutputCodec.Aac) { BitrateKbps = 320, Layout = AudioOutputLayout.Stereo }, Plan(6, settings));
        Assert.Equal(new(AudioOutputCodec.Aac) { BitrateKbps = 320 }, Plan(2, settings));
        // 单声道没有 320 kb/s，改用默认码率，也不会变成立体声。
        Assert.Equal(new(AudioOutputCodec.Aac) { BitrateKbps = 96 }, Plan(1, settings));
        Assert.Equal(new(AudioOutputCodec.Flac) { Layout = AudioOutputLayout.Stereo }, Plan(6, settings with { AudioCodec = AudioOutputCodec.Flac }));
        // TS 放不下 FLAC，改为 AAC 时保留声道的选择，码率取默认值。
        Assert.Equal(new(AudioOutputCodec.Aac) { Layout = AudioOutputLayout.Stereo },
            Plan(6, settings with { AudioCodec = AudioOutputCodec.Flac, Container = "ts" }));
        // 原样复制时不受声道和码率的影响。
        Assert.Equal(TranscodeTrackAction.Copy, TranscodePlan.Plan(Audio(6), settings with { AudioCodec = null }).Action);
    }

    [Fact]
    public void SavedPreferencesAreCheckedWhenLoaded()
    {
        var preferences = new TranscodePreferences
        {
            LastSettings = new() { Container = "avi", VideoCodec = (TranscodeVideoCodec)99, BitrateKbps = -5, ConstantQuality = double.NaN, MaximumHeight = 7,
                MaximumBitrateKbps = 0, TwoPass = true, BitDepth = (TranscodeBitDepth)9, Tune = (TranscodeTune)9, KeyFrameSeconds = 0, FrameRate = 1000,
                AudioBitrateKbps = 1, AudioLayout = (AudioOutputLayout)9 },
            Presets = [new("a", new() { Container = "mp4", AudioCodec = AudioOutputCodec.Ac3 }), new("a", new()), new(" ", new()), new("b", null!), null!],
            OutputFolder = " "
        }.Normalize();
        Assert.Equal(new TranscodeTaskSettings(), preferences.LastSettings);
        Assert.Equal(new TranscodeTaskSettings { Container = "mp4", AudioCodec = AudioOutputCodec.Ac3 }, Assert.Single(preferences.Presets).Settings);
        Assert.Null(preferences.OutputFolder);

        var config = new AppConfig { Transcode = preferences with { LastSettings = new() { BitrateKbps = 5000, Deinterlace = false, TwoPass = true, MaximumBitrateKbps = 9000,
            BitDepth = TranscodeBitDepth.Ten, Tune = TranscodeTune.Grain, KeyFrameSeconds = 2, FrameRate = 23.976, AudioCodec = AudioOutputCodec.Aac, AudioBitrateKbps = 192 }, OutputFolder = "private-folder" } };
        var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(config, AppJsonContext.Default.AppConfig), AppJsonContext.Default.AppConfig)!.Transcode;
        Assert.Equal(config.Transcode.Presets, restored.Presets);
        Assert.Equal(config.Transcode.LastSettings, restored.LastSettings);
        Assert.Equal(config.Transcode.OutputFolder, restored.OutputFolder);
        // 网页端沿用设置和预设，不带本机的文件夹。
        var snapshot = WebUiPreferences.CreateSnapshot(config);
        Assert.DoesNotContain("private-folder", snapshot);
        Assert.Contains("5000", snapshot);
        Assert.Equal(new TranscodeTaskSettings(), (new TranscodePreferences { LastSettings = null!, Presets = null! }).Normalize().LastSettings);
    }
}
