using Avalonia.Headless;
using Splat;
using TSCutter.CLI;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.ViewModels.Media;
using Xunit;

namespace TSCutter.GUI.Tests.Media;

/// <summary>桌面端杜比 E 与多轨合并的输出表格，和命令行 --dolby-e-output、--merge-output 对同一来源接受相同的输出。</summary>
[Collection("Avalonia UI")]
public sealed class AudioOutputRulesTests
{
    [Fact]
    public async Task DesktopRowsAndCLIAcceptTheSameOutputs()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            foreach (var channels in new[] { 1, 2, 6, 8 })
                Check(channels);
        }, CancellationToken.None);
    }

    private static void Check(int channels)
    {
        var list = new AudioOutputList([new AudioOutputSource(1, "1", channels, "x")], false, "", "", "");
        foreach (var codec in Enum.GetValues<AudioOutputCodec>())
        {
            list.Replace([(new AudioOutput { Codec = codec }, 1)]);
            var layouts = list.Rows[0].Layouts.Select(choice => choice.Value).ToArray();
            Assert.Equal(AudioOutputCodecInfo.Layouts(codec, channels), layouts);
            foreach (var layout in Enum.GetValues<AudioOutputLayout>())
            {
                var accepted = new AudioOutputSpec(codec, layout, null, null).Resolve(channels, null, out var output) is null;
                Assert.Equal(layouts.Contains(layout), accepted);
                if (!accepted)
                    continue;
                // 命令行省略码率时得到的输出，桌面端原样接受；可选码率也相同。
                list.Replace([(output, 1)]);
                var row = list.Rows[0];
                Assert.Equal(output.Signature, row.ToOutput().Signature);
                Assert.Equal(AudioOutputCodecInfo.Bitrates(codec, row.OutputChannels), row.Bitrates.Select(choice => choice.Value));
                foreach (var bitrate in new[] { 64, 192, 448, 640, 768 })
                {
                    var cli = new AudioOutputSpec(codec, layout, AudioOutputCodecInfo.IsLossless(codec) ? null : bitrate, null)
                        .Resolve(channels, null, out _) is null;
                    Assert.Equal(AudioOutputCodecInfo.IsLossless(codec) || row.Bitrates.Any(choice => choice.Value == bitrate), cli);
                }
            }
        }
    }
}
