using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;
using Xunit;

namespace TSCutter.CLI.Tests;

public sealed class RemuxDefaultsTests
{
    [Fact]
    public void WholeFileKeepsEveryTrackAndTheFirstDefaultOfEachType()
    {
        MediaMuxStream Stream(int index, AVMediaType type, string language, int disposition) =>
            new(index, type, AVCodecID.AV_CODEC_ID_AAC, "aac", "", language, $" title {index} ", disposition, ["mkv"]);
        var source = new MediaMuxSource("input.ts", 0, DateTime.MinValue, "MPEG-TS", 1,
        [
            Stream(0, AVMediaType.AVMEDIA_TYPE_VIDEO, "", 1),
            Stream(1, AVMediaType.AVMEDIA_TYPE_AUDIO, "ENG", 1),
            Stream(2, AVMediaType.AVMEDIA_TYPE_AUDIO, "jpn", 1 | 64),
            Stream(3, AVMediaType.AVMEDIA_TYPE_SUBTITLE, "chinese", 0)
        ]);

        var tracks = MediaMuxDefaults.WholeFile(source);

        Assert.Equal([0, 1, 2, 3], tracks.Select(track => track.Stream.Index));
        Assert.Equal([true, true, false, false], tracks.Select(track => track.Default));
        Assert.Equal([false, false, true, false], tracks.Select(track => track.Forced));
        Assert.Equal(["", "eng", "jpn", ""], tracks.Select(track => track.Language));
        Assert.All(tracks, track => Assert.Equal(0, track.OffsetMilliseconds));
        Assert.Equal("title 1", tracks[1].Title);
    }

    [Fact]
    public void ExplicitSelectionUsesOriginalIndicesAndRejectsUnavailableStreams()
    {
        var audio = new MediaMuxStream(12, AVMediaType.AVMEDIA_TYPE_AUDIO, AVCodecID.AV_CODEC_ID_AAC,
            "aac", "", "eng", "", 0, ["mp4"]);
        var video = audio with { Index = 7, Type = AVMediaType.AVMEDIA_TYPE_VIDEO };
        var data = audio with { Index = 4, Type = AVMediaType.AVMEDIA_TYPE_DATA };
        var source = new MediaMuxSource("source.mkv", 0, DateTime.MinValue, "Matroska", 1, [video, audio])
        {
            AllStreams = [video, data, audio]
        };
        Assert.Equal([12, 7], MediaMuxDefaults.Select(source, [12, 7]).Select(track => track.Stream.Index));
        Assert.Equal([7, 12], MediaMuxDefaults.WholeFile(source).Select(track => track.Stream.Index));
        foreach (var index in new[] { -1, 0, 4, 99 })
            Assert.Equal(MediaMuxSelectionError.UnavailableIndex,
                Assert.Throws<MediaMuxSelectionException>(() => MediaMuxDefaults.Select(source, [index])).Code);
        Assert.Equal(MediaMuxSelectionError.DuplicateIndex,
            Assert.Throws<MediaMuxSelectionException>(() => MediaMuxDefaults.Select(source, [12, 12])).Code);
    }

    // 命令行与本测试项目都以 InvariantGlobalization 运行，两字母代码须按固定映射换算。
    [Theory]
    [InlineData(" EnG ", "eng")]
    [InlineData("und", "und")]
    [InlineData("ja", "jpn")]
    [InlineData("JA", "jpn")]
    [InlineData("zh", "zho")]
    [InlineData("de", "deu")]
    [InlineData("ger", "ger")]
    [InlineData("ja-JP", "jpn")]
    [InlineData("zh_Hant", "zho")]
    [InlineData("iw", "heb")]
    [InlineData("xx", "")]
    [InlineData("e1g", "")]
    [InlineData("", "")]
    public void LanguagesAreThreeLowercaseLetters(string language, string expected) =>
        Assert.Equal(expected, MediaMuxDefaults.NormalizeLanguage(language));

    [Fact]
    public void EveryTwoLetterCodeMapsToThreeLowercaseLetters()
    {
        var mapped = 0;
        for (var first = 'a'; first <= 'z'; first++)
        for (var second = 'a'; second <= 'z'; second++)
        {
            if (!LanguageCodes.TryGetThreeLetter($"{first}{second}", out var code))
                continue;
            Assert.Matches("^[a-z]{3}$", code);
            mapped++;
        }
        Assert.Equal(189, mapped);
    }
}
