using Avalonia.Headless;
using Avalonia.Threading;
using Splat;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils;
using TSCutter.GUI.ViewModels.TransportStream.Repair;
using TSCutter.GUI.Views.TransportStream.Repair;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class TsTimelineRepairWindowTests
{
    /// <summary>没有修正的向前跳变在分析后和修复后都写在状态中，切换语言时跟着更新。</summary>
    [Fact]
    public async Task StatusExplainsForwardJumpsThatAreNotCorrected()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("en-US");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var directory = Directory.CreateTempSubdirectory("timeline-ui-");
            var vm = new TsTimelineRepairWindowViewModel(null!);
            var window = new TsTimelineRepairWindow { DataContext = vm };
            try
            {
                var source = Path.Combine(directory.FullName, "source.ts");
                WriteClock(source);
                vm.Initialize(source);
                window.Show();
                await vm.AnalyzeCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                const string gap = "1 forward jump(s) were not corrected (first at 00:00:30.000, longest 00:00:20.000)";
                Assert.Single(vm.Issues);
                Assert.True(vm.IsWarningStatus);
                Assert.Contains(gap, vm.StatusText);

                await vm.RepairCommand.ExecuteAsync(null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(vm.IsWarningStatus);
                Assert.Contains(gap, vm.StatusText);
                locale.SwitchLanguage("zh-CN");
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("另有 1 处向前跳变没有修正（最早在 00:00:30.000，最长 00:00:20.000）", vm.StatusText);
                return true;
            }
            finally
            {
                window.Close();
                vm.OnClosed();
                directory.Delete(recursive: true);
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(4.5, "00:00:04.500")]
    [InlineData(86_399.999, "23:59:59.999")]
    [InlineData(87_246.9, "24:14:06.900")]
    [InlineData(400_000, "111:06:40.000")]
    public void DurationsOverOneDayKeepTheirFullHours(double seconds, string expected)
    {
        Assert.Equal(expected, CommonUtil.FormatSeconds(seconds));
        Assert.True(CommonUtil.TryParseFormattedTime(expected, out var parsed));
        Assert.Equal(seconds, parsed, 3);
    }

    /// <summary>第 100 个采样处丢包并向前跳 20 秒，之后没有回来；第 150 个采样处 PCR 倒退 5 秒。</summary>
    private static void WriteClock(string path)
    {
        using var stream = File.Create(path);
        for (var index = 0; index < 300; index++)
        {
            var pcr = 9_000_000 + index * 9_000L + (index >= 100 ? 1_800_000 : 0) - (index >= 150 ? 450_000 : 0);
            var packet = Enumerable.Repeat((byte)0x55, 188).ToArray();
            packet[0] = 0x47;
            packet[1] = 0x01;
            packet[2] = 0x01;
            packet[3] = (byte)(0x30 | ((index + (index >= 100 ? 5 : 0)) & 0x0F));
            packet[4] = 7;
            packet[5] = 0x10;
            packet[6] = (byte)(pcr >> 25);
            packet[7] = (byte)(pcr >> 17);
            packet[8] = (byte)(pcr >> 9);
            packet[9] = (byte)(pcr >> 1);
            packet[10] = (byte)(((pcr & 1) << 7) | 0x7E);
            packet[11] = 0;
            stream.Write(packet);
        }
    }
}
