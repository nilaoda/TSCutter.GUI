using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Classic.Avalonia.Theme;
using TSCutter.GUI.Themes;
using Avalonia.Threading;
using Splat;
using TSCutter.GUI.Models.TransportStream.Repair;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.TransportStream.Repair;
using TSCutter.GUI.ViewModels.TransportStream.Repair;
using TSCutter.GUI.Views.TransportStream.Repair;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class TsMultiSourceRepairWindowTests
{
    [Fact]
    public async Task CleanReferenceCanBeExtendedAndChangingScopeInvalidatesThePlan()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ts-coverage-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var reference = Path.Combine(directory, "reference.ts");
            var donor = Path.Combine(directory, "donor.ts");
            await TsMultiSourceGapRepairTests.WriteCoverageStreamAsync(reference, 20, 80);
            await TsMultiSourceGapRepairTests.WriteCoverageStreamAsync(donor, 0, 100);
            using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                var locale = new LocalizationService();
                locale.SwitchLanguage("zh-CN");
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
                var app = Avalonia.Application.Current!;
                app.Styles.Insert(1, new StyleInclude(new Uri("avares://TSCutterGUI/"))
                {
                    Source = new Uri("avares://Classic.Avalonia.Theme.DataGrid/Classic.axaml")
                });
                app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://TSCutterGUI/"))
                {
                    Source = new Uri("avares://TSCutterGUI/Themes/StatusColors.axaml")
                });
                var vm = new TsMultiSourceRepairWindowViewModel(null!)
                {
                    OutputScopeIndex = 1
                };
                vm.Sources.Add(new TsRepairSourceItem(reference));
                vm.Sources.Add(new TsRepairSourceItem(donor));
                vm.SelectedReference = vm.Sources[0];
                var window = new TsMultiSourceRepairWindow { DataContext = vm };
                try
                {
                    await vm.AnalyzeCommand.ExecuteAsync(null);
                    window.Show();
                    Assert.True(vm.HasAnalysis, vm.StatusText);
                    Assert.Equal(0, vm.AnalysisIssueCount);
                    Assert.True(vm.CanOutput);
                    Assert.Equal(3, vm.CoverageSpans.Count);
                    window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                    Assert.True(window.IsVisible);
                    Assert.Empty(window.OwnedWindows);
                    Assert.True(vm.HasAnalysis);
                    Action[] closeRequests =
                    [
                        () => WindowCommands.Close.Execute(window),
                        () => window.Close()
                    ];
                    vm.IsBusy = true;
                    foreach (var request in closeRequests)
                    {
                        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                        Assert.Empty(window.OwnedWindows);
                        request();
                        var prompt = Assert.Single(window.OwnedWindows);
                        window.Close();
                        Assert.Same(prompt, Assert.Single(window.OwnedWindows));
                        Assert.True(vm.HasAnalysis);
                        Assert.Equal(2, vm.Sources.Count);
                        prompt.Close();
                        Dispatcher.UIThread.RunJobs();
                        Assert.True(window.IsVisible);
                        Assert.True(vm.HasAnalysis);
                        Assert.Equal(3, vm.CoverageSpans.Count);
                    }
                    vm.IsBusy = false;
                    Assert.True(vm.CanOutput);
                    foreach (var language in new[] { "zh-CN", "en-US" })
                    foreach (var theme in new[] { ClassicTheme.Standard, CustomTheme.MacOS, CustomTheme.MacOSDark })
                    foreach (var width in new[] { 900, 720 })
                    {
                        locale.SwitchLanguage(language);
                        app.RequestedThemeVariant = theme;
                        window.Width = width;
                        await Task.Delay(20);
                        Dispatcher.UIThread.RunJobs();
                        window.UpdateLayout();
                        var options = window.FindControl<WrapPanel>("RepairOptions")!;
                        foreach (var option in options.Children)
                        {
                            var position = option.TranslatePoint(default, options)!.Value;
                            Assert.True(position.X >= 0 && position.X + option.Bounds.Width <= options.Bounds.Width + 1);
                        }
                        var tracks = window.FindControl<DataGrid>("TrackGrid")!;
                        Assert.True(tracks.Bounds.Height > 120);
                        Assert.NotEmpty(tracks.GetVisualDescendants().OfType<DataGridRow>());
                        var keep = window.FindControl<CheckBox>("KeepServiceInformation")!;
                        var keepPosition = keep.TranslatePoint(default, window)!.Value;
                        foreach (var tab in window.FindControl<TabControl>("RepairTabs")!.GetVisualDescendants()
                                     .OfType<TabItem>().Where(item => item.IsEffectivelyVisible))
                        {
                            var position = tab.TranslatePoint(default, window)!.Value;
                            Assert.True(position.X + tab.Bounds.Width <= keepPosition.X,
                                $"{language}, {theme.Key}, {width}: tab overlaps output option");
                            Assert.InRange(Math.Abs(position.Y - keepPosition.Y), 0, 8);
                        }
                    }
                    Assert.NotEmpty(vm.CoverageSummaryText);
                    vm.OutputScopeIndex = 0;
                    Assert.False(vm.HasAnalysis);
                    Assert.False(vm.CanOutput);
                    Assert.Empty(vm.CoverageSpans);
                    Assert.Empty(vm.CoverageSummaryText);
                }
                finally
                {
                    window.Close();
                    vm.OnClosed();
                }
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
