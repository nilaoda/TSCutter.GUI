using FFmpeg.AutoGen.Abstractions;
using TSCutter.CLI;
using TSCutter.GUI.ViewModels.Media;
using Xunit;

namespace TSCutter.GUI.Tests.Media;

/// <summary>桌面端混流窗口与命令行 remux 对逐轨设置使用同一套规则（<see cref="MediaMuxTrackSettings"/>）。</summary>
public sealed class MediaMuxTrackSettingsTests
{
    private static readonly MediaMuxStream Audio = Stream(1, AVMediaType.AVMEDIA_TYPE_AUDIO);
    private static readonly MediaMuxStream Attachment = Stream(2, AVMediaType.AVMEDIA_TYPE_ATTACHMENT);

    [Theory]
    [InlineData("eng", "eng")]
    [InlineData(" ENG ", "eng")]
    [InlineData("", "")]
    [InlineData("en", null)]
    [InlineData("english", null)]
    [InlineData("e1g", null)]
    public void DesktopAndCLIAcceptTheSameLanguages(string written, string? expected)
    {
        Assert.Equal(expected, MediaMuxTrackSettings.NormalizeLanguage(written));
        Assert.Equal(expected is not null, CLICommands.TryParseTrackSetting($"0:1={written}", TrackProperty.Language, out _, out var cli));
        var row = new MediaMuxTrackItem(Source(), Audio) { Language = written };
        if (expected is not null)
        {
            Assert.Equal(expected, cli);
            Assert.Equal(expected, row.Snapshot().Language);
        }
    }

    [Fact]
    public void TitlesOffsetsAndDefaultsFollowTheSharedRules()
    {
        var row = new MediaMuxTrackItem(Source(), Audio) { Title = "  Commentary  " };
        Assert.Equal("Commentary", row.Snapshot().Title);
        Assert.Equal(MediaMuxTrackSettings.NormalizeTitle("  Commentary  "), row.Snapshot().Title);

        Assert.True(MediaMuxTrackSettings.CanOffset(Audio, MediaMuxTrackSettings.MaximumOffsetMilliseconds));
        Assert.False(MediaMuxTrackSettings.CanOffset(Audio, MediaMuxTrackSettings.MaximumOffsetMilliseconds + 0.001m));
        Assert.True(MediaMuxTrackSettings.CanOffset(Attachment, 0));
        Assert.False(MediaMuxTrackSettings.CanOffset(Attachment, 1));
        // 命令行接受的最大延迟就是共用的上限。
        Assert.True(CLICommands.TryParseTrackSetting("0:1=-86400000", TrackProperty.Delay, out _, out _));
        Assert.False(CLICommands.TryParseTrackSetting("0:1=86400000.001", TrackProperty.Delay, out _, out _));

        Assert.True(MediaMuxTrackSettings.SharesDefault(Audio, Stream(3, AVMediaType.AVMEDIA_TYPE_AUDIO)));
        Assert.False(MediaMuxTrackSettings.SharesDefault(Audio, Stream(0, AVMediaType.AVMEDIA_TYPE_VIDEO)));
    }

    private static MediaMuxStream Stream(int index, AVMediaType type) =>
        new(index, type, AVCodecID.AV_CODEC_ID_AAC, "aac", "", "", "", 0, ["mkv"]);

    private static MediaMuxSource Source() =>
        new("source.mkv", 0, DateTime.UnixEpoch, "Matroska", 1, [Audio, Attachment]);
}
