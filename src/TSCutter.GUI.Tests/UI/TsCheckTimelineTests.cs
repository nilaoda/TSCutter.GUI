using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classic.Avalonia.Theme;
using Splat;
using TSCutter.GUI.Controls;
using TSCutter.GUI.Models.TransportStream.Analysis;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Themes;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.TransportStream.Analysis;
using TSCutter.GUI.Views.TransportStream.Analysis;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class TsCheckTimelineTests
{
    [Fact]
    public async Task TimelineSelectsAvPayloadWhenAvailableAndFallsBackToTotalTs()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());

            var viewModel = new TsCheckWindowViewModel(null!) { IsTimelineView = true };
            viewModel.Initialize(CreateResult(184));
            var window = new TsCheckWindow { DataContext = viewModel };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var chart = Assert.Single(window.GetVisualDescendants().OfType<TsCheckTimeline>());
                Assert.Equal(TsCheckTimelineStreamView.AvPayloadSeries, chart.SelectedPid);
                Assert.Contains(viewModel.TimelineStreams, series => series.Pid == TsCheckTimelineStreamView.TotalTsSeries);

                viewModel.Initialize(CreateResult(0));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(TsCheckTimelineStreamView.TotalTsSeries, chart.SelectedPid);
                Assert.Single(viewModel.TimelineStreams);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TimelineClockNoticeDoesNotChangeVerdictOrOfferSourceRepair()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            var result = CreateResult(184);
            result.TimelineUsesEstimatedClock = true;
            result.TimelineUsesMediaClock = true;
            var viewModel = new TsCheckWindowViewModel(null!);

            viewModel.Initialize(result);

            Assert.True(viewModel.ShowTimelineNotice);
            Assert.False(viewModel.CanRepairTimeline);
            var mediaNotice = viewModel.TimelineNoticeText;
            Assert.Equal(TsCheckVerdict.Pass, viewModel.Verdict);

            result.TimelineClockUnreliable = true;
            viewModel.Initialize(result);
            Assert.True(viewModel.ShowTimelineNotice);
            Assert.NotEqual(mediaNotice, viewModel.TimelineNoticeText);
            Assert.False(viewModel.CanRepairTimeline);
            Assert.Equal(TsCheckVerdict.Pass, viewModel.Verdict);

            viewModel.Initialize(CreateResult(184));
            Assert.False(viewModel.ShowTimelineNotice);
        }, CancellationToken.None);
    }

    /// <summary>有修复候选时先说明可以分析修复，再另起一行说明图表精度；没有候选时只说明图表精度。</summary>
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    [InlineData("en-US")]
    public async Task RepairCandidateIsMentionedBeforeChartAccuracy(string language)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var localization = new LocalizationService();
            localization.SwitchLanguage(language);
            var strings = LocalizationManager.Instance;
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(localization);
            var repair = strings.String_TsCheck_Timeline_RepairCandidateNotice;
            // 提示里引用的按钮名称与界面一致。
            Assert.Contains(strings.String_TsCheck_Timeline_Repair, repair);
            var viewModel = new TsCheckWindowViewModel(null!);

            Check(result => { }, repair);
            Check(result => result.TimelineUsesEstimatedClock = true,
                $"{repair}\n{strings.String_TsCheck_Timeline_EstimatedNotice}");
            Check(result => result.TimelineUsesEstimatedClock = result.TimelineUsesMediaClock = true,
                $"{repair}\n{strings.String_TsCheck_Timeline_MediaClockNotice}");
            Check(result => result.TimelineClockUnreliable = result.TimelineUsesMediaClock = true,
                $"{repair}\n{strings.String_TsCheck_Timeline_UnreliableNotice}");
            Check(result =>
            {
                result.TimelineHasRepairCandidate = false;
                result.TimelineClockUnreliable = true;
            }, strings.String_TsCheck_Timeline_UnreliableNotice);

            void Check(Action<TsCheckResult> configure, string expected)
            {
                var result = CreateResult(184);
                result.TimelineHasRepairCandidate = true;
                configure(result);
                viewModel.Initialize(result);
                Assert.True(viewModel.ShowTimelineNotice);
                Assert.Equal(result.TimelineHasRepairCandidate, viewModel.CanRepairTimeline);
                Assert.Equal(expected, viewModel.TimelineNoticeText);
            }
        }, CancellationToken.None);
    }

    /// <summary>详情列表在默认窗口宽度下，不横向滚动就能看到说明里的跳变时长。</summary>
    [Fact]
    public async Task DetailsShowTheDescriptionWithoutScrolling()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var localization = new LocalizationService();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(localization);
            var result = CreateResult(184);
            result.Events.Add(new TsCheckEvent
            {
                Severity = TsCheckSeverity.Error, Type = TsCheckEventType.PcrJump, Pid = 0x100, StartPacket = 1, FileOffset = 188, TimeSeconds = 60,
                MessageCode = TsCheckMessageCode.PcrJump, MessageArguments = [194.891]
            });
            var viewModel = new TsCheckWindowViewModel(null!) { IsDetailsView = true };
            viewModel.Initialize(result);
            var window = new TsCheckWindow { DataContext = viewModel };
            try
            {
                window.Show();
                foreach (var language in new[] { "zh-CN", "zh-TW", "en-US" })
                foreach (var theme in new[] { ClassicTheme.Standard, CustomTheme.LunaBlue, CustomTheme.Aero,
                             CustomTheme.Windows10, CustomTheme.Windows11Dark, CustomTheme.MacOS })
                {
                    localization.SwitchLanguage(language);
                    Avalonia.Application.Current!.RequestedThemeVariant = theme;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var grid = window.GetVisualDescendants().OfType<DataGrid>().Single(item => item.Name == "DetailsGrid");
                    var text = grid.GetVisualDescendants().OfType<TextBlock>().Single(item => item.Text?.Contains("194.891") == true);
                    var left = text.TranslatePoint(default, grid)!.Value.X;
                    Assert.InRange(left + text.TextLayout.Width, 1, grid.Bounds.Width);
                }
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    private static TsCheckResult CreateResult(double avPayloadBytes)
    {
        var result = new TsCheckResult { FilePath = "sample.ts", FileSize = 376 };
        result.Timeline.Add(new TsCheckTimelineBucket
        {
            StartSeconds = 0,
            DurationSeconds = 1,
            TotalPacketCount = 2,
            AvPayloadBytes = avPayloadBytes,
            Segment = 0
        });
        return result;
    }
}
