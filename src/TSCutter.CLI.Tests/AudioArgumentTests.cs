using TSCutter.Core.Media;
using TSCutter.FFmpeg.Media;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>多轨合并映射的写法：三个互不相同的 PID，依次为前置、中置与低音、环绕，PID 后加 s 表示左右互换。</summary>
public sealed class AudioArgumentTests
{
    [Theory]
    [InlineData(false, true, 0, false)]
    [InlineData(true, false, 0, false)]
    [InlineData(true, true, 64, false)]
    [InlineData(true, true, 0, true)]
    public void StreamingMp4RecoversOnlyRecognizedAv3aWithMissingConfiguration(bool av3a, bool reliable, int size, bool expected) =>
        Assert.Equal(expected, Av3aConfiguration.NeedsRecovery(av3a, reliable, size));

    [Fact]
    public void MappingKeepsSlotOrderAndSwapFlags()
    {
        Assert.True(CLICommands.TryParseMergeMapping("0x0101,258S,0x103s", out var mapping));
        Assert.Equal(new (int, bool)[] { (0x101, false), (0x102, true), (0x103, true) }, mapping!.Slots);
        Assert.Equal("0x0101,0x0102s,0x0103s", mapping.Text);
        Assert.True(mapping.Matches(new MergeMapping([(0x101, false), (0x102, true), (0x103, true)])));
        Assert.False(mapping.Matches(new MergeMapping([(0x101, false), (0x102, false), (0x103, true)])));
    }

    [Theory]
    [InlineData("0x0101,0x0102")]
    [InlineData("0x0101,0x0102,0x0103,0x0104")]
    [InlineData("0x0101,0x0101s,0x0103")]
    [InlineData("0,0x0102,0x0103")]
    [InlineData("0x0101,0x2000,0x0103")]
    [InlineData("0x0101,,0x0103")]
    [InlineData("0x0101,0x0102 ,0x0103")]
    [InlineData("auto")]
    public void InvalidMappingsAreRejected(string value) =>
        Assert.False(CLICommands.TryParseMergeMapping(value, out _));

    [Fact]
    public void ExplicitTracksAreValidatedWithinTheirOwnSampleRateGroup()
    {
        var tracks = Enumerable.Range(0, 6).Select(index =>
            new ChannelMergeTrackInfo(0x100 + index, index, "", "", index < 3 ? 48000 : 44100)).ToArray();

        Assert.Equal([0x100, 0x101, 0x102], ChannelMergeProbe.SelectTracks(tracks, null).Select(track => track.Pid));
        Assert.Equal([0x103, 0x104, 0x105],
            ChannelMergeProbe.SelectTracks(tracks, [0x105, 0x103, 0x104]).Select(track => track.Pid));
        Assert.Empty(ChannelMergeProbe.SelectTracks(tracks, [0x100, 0x103, 0x104]));
        Assert.Empty(ChannelMergeProbe.SelectTracks(tracks, [0x103, 0x104, 0x106]));
    }

    [Fact]
    public void OutputSpecsTakeOptionalPartsInAnyOrderAfterTheCodec()
    {
        Assert.True(AudioOutputSpec.TryParse("EAC3,eng,STEREO,192", out var spec));
        Assert.Equal(new AudioOutputSpec(AudioOutputCodec.Eac3, AudioOutputLayout.Stereo, 192, "eng"), spec);
        Assert.True(AudioOutputSpec.TryParse("flac", out spec));
        Assert.Equal(new AudioOutputSpec(AudioOutputCodec.Flac, null, null, null), spec);

        Assert.True(DolbyEOutputRequest.TryParse("0x0101:2=aac,mono", out var request));
        Assert.Equal((0x101, (int?)2, AudioOutputCodec.Aac, (AudioOutputLayout?)AudioOutputLayout.Mono),
            (request!.Pid, request.Group, request.Spec.Codec, request.Spec.Layout));
        Assert.True(DolbyEOutputRequest.TryParse("257=ac3", out request));
        Assert.Null(request!.Group);
    }

    [Theory]
    [InlineData("opus")]
    [InlineData("ac3,stereo,mono")]
    [InlineData("ac3,192,256")]
    [InlineData("ac3,eng,fra")]
    [InlineData("ac3,en")]
    [InlineData("ac3,0")]
    [InlineData("ac3,12345")]
    [InlineData("ac3,")]
    [InlineData("ac3,5.1")]
    public void InvalidOutputSpecsAreRejected(string value) =>
        Assert.False(AudioOutputSpec.TryParse(value, out _));

    [Theory]
    [InlineData("ac3")]
    [InlineData("0x0101=")]
    [InlineData("0x0101:0=ac3")]
    [InlineData("0x0101:9=ac3")]
    [InlineData("0=ac3")]
    [InlineData("0x0101:x=ac3")]
    public void InvalidDolbyEOutputsAreRejected(string value) =>
        Assert.False(DolbyEOutputRequest.TryParse(value, out _));

    [Theory]
    // 5.1 来源：默认码率取输出声道数的默认值，语言省略时取来源音轨。
    [InlineData("ac3", 6, null, AudioOutputLayout.Original, 448, "jpn")]
    [InlineData("aac,stereo", 6, null, AudioOutputLayout.Stereo, 192, "jpn")]
    [InlineData("eac3,mono,128,eng", 6, null, AudioOutputLayout.Mono, 128, "eng")]
    [InlineData("flac", 8, null, AudioOutputLayout.Original, 0, "jpn")]
    // 立体声来源不能下混为立体声；PCM 没有单声道；无损编码不接受码率；码率须在可选范围内。
    [InlineData("ac3,stereo", 2, "LayoutUnavailable", AudioOutputLayout.Stereo, 192, "jpn")]
    [InlineData("pcm,mono", 6, "LayoutUnavailable", AudioOutputLayout.Mono, 0, "jpn")]
    [InlineData("pcm,1536", 2, "LosslessBitrate", AudioOutputLayout.Original, 1536, "jpn")]
    [InlineData("ac3,640", 2, "BitrateUnavailable", AudioOutputLayout.Original, 640, "jpn")]
    public void OutputsFollowTheDesktopRulesForTheSourceChannels(string value, int channels, string? expected,
        AudioOutputLayout layout, int bitrate, string language)
    {
        Assert.True(AudioOutputSpec.TryParse(value, out var spec));
        var problem = spec!.Resolve(channels, "JPN", out var output);
        Assert.Equal(expected, problem?.ToString());
        Assert.Equal((layout, bitrate, language), (output.Layout, output.BitrateKbps, output.Language));
        if (problem is not null)
            return;
        // 摘要中的写法可以原样再用作参数，得到相同的输出。
        Assert.True(AudioOutputSpec.TryParse(AudioOutputSpec.Format(output), out var written));
        Assert.Null(written!.Resolve(channels, null, out var again));
        Assert.Equal(output.Signature, again.Signature);
    }

    [Theory]
    [InlineData("--merge-output needs --merge-stereo", "--merge-output", "ac3")]
    [InlineData("--merge-keep needs --merge-stereo", "--merge-keep")]
    [InlineData("--dolby-e-keep 0x0101 needs that track to be transcoded", "--dolby-e", "0x0102", "--dolby-e-keep", "0x0101")]
    [InlineData("Invalid --merge-output 'ac3,surround'", "--merge-stereo", "auto", "--merge-output", "ac3,surround")]
    [InlineData("Invalid --dolby-e-output '0x0101=ac3,12345'", "--dolby-e-output", "0x0101=ac3,12345")]
    public void AudioOutputOptionsAreCheckedBeforeReadingTheInput(string diagnostic, params string[] options)
    {
        var commands = new CLICommands(CLIText.For(CLILanguage.English));
        var errors = commands.Validate(commands.Root.Parse(["cut", "in.ts", "-o", "out.ts", "--range", "1:2", .. options]));
        Assert.Contains(errors, error => error.Contains(diagnostic));
    }

    [Fact]
    public void DolbyEOutputsAndKeepImplyTranscoding()
    {
        var commands = new CLICommands(CLIText.For(CLILanguage.English));
        Assert.Empty(commands.Validate(commands.Root.Parse(["cut", "in.ts", "-o", "out.ts", "--range", "1:2",
            "--dolby-e-output", "0x0101:1=eac3", "--dolby-e-keep", "0x0101", "--merge-stereo", "auto",
            "--merge-output", "aac,stereo", "--merge-keep"])));
    }

    [Theory]
    [InlineData("cut", "in.ts", "-o", "out.ts", "--range", "1:2", "--merge-stereo", "auto", "--merge-unverified")]
    [InlineData("cut", "in.ts", "-o", "out.ts", "--range", "1:2", "--merge-unverified")]
    public void ForcedMergeNeedsAnExplicitMapping(params string[] args)
    {
        var commands = new CLICommands(CLIText.For(CLILanguage.English));
        var errors = commands.Validate(commands.Root.Parse(args));
        Assert.Contains(errors, error => error.Contains("--merge-unverified needs --merge-stereo with three PIDs"));
    }
}
