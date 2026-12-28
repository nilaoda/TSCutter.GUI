using System.Reflection;
using Avalonia.Headless;
using Avalonia.Threading;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels;
using Xunit;

namespace TSCutter.GUI.Tests.Preview;

/// <summary>打开录像后的时长提示：只在时长明显不对时出现，可以关闭，换文件时清除。</summary>
[Collection("Avalonia UI")]
public sealed class DurationNoticeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [NativeMediaFact("frameaccurate")]
    public async Task TheNoticeFollowsTheOpenedFile()
    {
        using var sample = ClockJumpSample.Create(20000);
        var normal = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts");
        await RunAsync(async vm =>
        {
            await OpenAsync(vm, sample.Path);
            Assert.True(vm.DurationNotice.IsVisible);
            Assert.True(vm.DurationNotice.CanRepair);
            Assert.InRange(vm.Preview.Video!.ProgramPcrPid!.Value, 0x20, 0x1FFE);
            Assert.Contains("5:33:", vm.DurationNotice.Text);
            Assert.Contains("0:00:1", vm.DurationNotice.Text);

            vm.DurationNotice.DismissCommand.Execute(null);
            Assert.False(vm.DurationNotice.IsVisible);

            // 重新打开时再次检查，换成正常文件后不再提示。
            await OpenAsync(vm, sample.Path);
            Assert.True(vm.DurationNotice.IsVisible);
            await OpenAsync(vm, normal);
            Assert.False(vm.DurationNotice.IsVisible);

            await OpenAsync(vm, sample.Path);
            Assert.True(vm.DurationNotice.IsVisible);
            await vm.CloseVideoClickCommand.ExecuteAsync(null);
            Assert.False(vm.DurationNotice.IsVisible);
        });
    }

    /// <summary>FLV 的时间戳中途重新开始时提示，没有修复按钮；正常的 FLV 不提示。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task RestartedFlvTimestampsAreReported()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        var directory = Directory.CreateTempSubdirectory("tscutter-duration-notice-");
        try
        {
            var (normal, restarted) = (Path.Combine(directory.FullName, "normal.flv"), Path.Combine(directory.FullName, "restarted.flv"));
            FlvTestFile.Write(source, normal);
            FlvTestFile.Write(source, restarted, [0, 0]);
            await RunAsync(async vm =>
            {
                await OpenAsync(vm, restarted);
                Assert.True(vm.DurationNotice.IsVisible);
                Assert.False(vm.DurationNotice.CanRepair);
                Assert.Contains("0:00:1", vm.DurationNotice.Text);
                // 导出时的说明与提示相同。
                var error = new SourceTimestampException(12);
                Assert.Contains("00:00:12", ExportErrorText.Format(error));
                Assert.Equal(ExportErrorText.Format(error), JoinerText.FormatError(error));
                var change = new SourceConfigurationException(15);
                Assert.Contains("00:00:15", ExportErrorText.Format(change));
                Assert.Equal(ExportErrorText.Format(change), JoinerText.FormatError(change));
                await OpenAsync(vm, normal);
                Assert.False(vm.DurationNotice.IsVisible);
                Assert.Empty(vm.DurationNotice.Text);
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>MP4、MKV 等不是 TS 的文件不启动检查，按实际格式而不是扩展名判断。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task OtherContainersAreNeverChecked()
    {
        var fixtures = NativeTestEnvironment.FixtureDirectory("frameaccurate");
        var directory = Directory.CreateTempSubdirectory("tscutter-duration-notice-");
        try
        {
            var renamed = Path.Combine(directory.FullName, "renamed.ts");
            File.Copy(Path.Combine(fixtures, "h264.mp4"), renamed);
            await RunAsync(async vm =>
            {
                foreach (var path in new[] { Path.Combine(fixtures, "h264.mp4"), Path.Combine(fixtures, "h264.mkv"), renamed })
                {
                    await OpenAsync(vm, path);
                    Assert.Null(vm.Preview.Video!.ProgramPcrPid);
                    Assert.Same(Task.CompletedTask, vm.DurationNotice.IdleTask);
                    Assert.False(vm.DurationNotice.IsVisible);
                }
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task RunAsync(Func<MainWindowViewModel, Task> action)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var vm = new MainWindowViewModel(
                new DialogService(DispatchProxy.Create<IDialogManager, ExportDialogManager>()), new RemoveModeWorkflowTests.MemoryConfiguration());
            try
            {
                await action(vm);
            }
            finally
            {
                vm.Close();
                await vm.Strip.KeyFrames.IdleTask;
                await vm.Strip.Waveform.IdleTask;
                Dispatcher.UIThread.RunJobs();
            }
            return true;
        }, CancellationToken.None);
    }

    private static async Task OpenAsync(MainWindowViewModel vm, string path)
    {
        vm.VideoPath = path;
        Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", Private)!.Invoke(vm, [null])!);
        await vm.DurationNotice.IdleTask;
        Dispatcher.UIThread.RunJobs();
    }
}
