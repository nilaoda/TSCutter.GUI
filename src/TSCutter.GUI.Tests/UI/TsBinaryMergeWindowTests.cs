using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Splat;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.ViewModels.TransportStream.Processing;
using TSCutter.GUI.Views.TransportStream.Processing;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class TsBinaryMergeWindowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectModeDefaultsToRawAndTheCheckboxChoiceReachesCore(bool joinCc)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            var directory = Directory.CreateTempSubdirectory("concat-ui-direct-");
            var vm = new TsBinaryMergeWindowViewModel(null!);
            var window = new TsBinaryMergeWindow { DataContext = vm };
            try
            {
                Add(vm, directory.FullName, "live.ts", 3, 5);
                Add(vm, directory.FullName, "replay.ts", 12, 5);
                vm.OutputPath = Path.Combine(directory.FullName, "out.ts");
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var check = window.FindControl<CheckBox>("JoinCcCheckBox")!;
                Assert.False(vm.JoinContinuityCounters);
                Assert.False(check.IsChecked);
                check.IsChecked = joinCc;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(joinCc, vm.CreateMergeRequest().JoinContinuityCounters);
                Assert.Null(vm.CreateMergeRequest().Analysis);
                await vm.MergeCommand.ExecuteAsync(null);
                Assert.False(vm.HasAnalysis);
                Assert.Equal(10 * 188, new FileInfo(vm.OutputPath).Length);
                Assert.Equal(joinCc ? 8 : 12, File.ReadAllBytes(vm.OutputPath)[5 * 188 + 3] & 15);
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
    [InlineData("default")]
    [InlineData("preserve")]
    [InlineData("join")]
    public async Task ContentUnmatchedDefaultAndManualChoiceSurviveAnalysisRefreshAndModeChanges(string choice)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var directory = Directory.CreateTempSubdirectory("concat-ui-content-");
            var vm = new TsBinaryMergeWindowViewModel(null!);
            var window = new TsBinaryMergeWindow { DataContext = vm };
            try
            {
                Add(vm, directory.FullName, "first.ts", 0, 80);
                Add(vm, directory.FullName, "second.ts", 200, 80);
                Add(vm, directory.FullName, "third.ts", 240, 80, ccShift: 5);
                vm.OutputPath = Path.Combine(directory.FullName, "out.ts");
                vm.IsContentOverlapMode = true;
                vm.AppendUnmatchedSources = true;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var check = window.FindControl<CheckBox>("JoinCcCheckBox")!;
                Assert.True(vm.JoinContinuityCounters);
                Assert.True(check.IsChecked);
                if (choice != "default")
                    check.IsChecked = choice == "join";
                var expectedJoin = choice != "preserve";
                foreach (var language in new[] { "en-US", "zh-CN", "zh-TW" })
                {
                    locale.SwitchLanguage(language);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(expectedJoin, vm.JoinContinuityCounters);
                    Assert.Equal(expectedJoin, check.IsChecked);
                }
                vm.IsExactOverlapMode = true;
                Assert.False(vm.JoinContinuityCounters);
                vm.JoinContinuityCounters = true;
                vm.IsDirectMode = true;
                Assert.False(vm.JoinContinuityCounters);
                vm.IsContentOverlapMode = true;
                Assert.Equal(expectedJoin, vm.JoinContinuityCounters);
                await vm.AnalyzeCommand.ExecuteAsync(null);
                Assert.True(vm.HasAnalysis);
                Assert.True(vm.HasUnmatchedJoins);
                Assert.Equal(expectedJoin, vm.CreateMergeRequest().JoinContinuityCounters);
                await vm.MergeCommand.ExecuteAsync(null);
                var output = File.ReadAllBytes(vm.OutputPath);
                Assert.Equal(200 * 188, output.Length);
                Assert.Equal(expectedJoin ? 0 : 8, output[80 * 188 + 3] & 15);
                Assert.Equal(expectedJoin ? 0 : 8, output[160 * 188 + 3] & 15);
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

    private static void Add(TsBinaryMergeWindowViewModel vm, string directory, string name, int start, int count, int ccShift = 0)
    {
        var data = new byte[count * 188];
        for (var index = 0; index < count; index++)
        {
            var value = start + index;
            var packet = data.AsSpan(index * 188, 188);
            packet[0] = 0x47;
            packet[1] = 0x41;
            packet[2] = 0;
            packet[3] = (byte)(0x10 | ((value + ccShift) & 15));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(packet[4..], value);
            for (var offset = 8; offset < 188; offset++)
                packet[offset] = (byte)(value * 31 + offset * 17);
        }
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, data);
        vm.Files.Add(new TsBinaryMergeFileItem(path, data.Length));
    }
}
