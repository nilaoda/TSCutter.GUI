using System.Reflection;
using Avalonia.Headless;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.ViewModels;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// tscutter mcp 写出的剪辑点与桌面端在同一画面上标记、导出的剪辑点一致：时间、PTS、字节位置与来源快照都相同，
/// 桌面端导入时按原边界直接恢复，片段保持“起止尚未核对”。
/// </summary>
[Collection("Avalonia UI")]
public sealed class McpClipPointParityTests
{
    /// <summary>TS 按字节剪辑，MP4、MKV 按时间重封装；两种来源的边界都与桌面端相同。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts")]
    [InlineData("h264.mp4")]
    [InlineData("h264.mkv")]
    public async Task KeyFramePointsMatchTheDesktopMarks(string name) => await CompareAsync(name, frameAccurate: false, 30, 90);

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts")]
    [InlineData("h264.mp4")]
    [InlineData("h264.mkv")]
    public async Task FrameAccuratePointsMatchTheDesktopMarks(string name) => await CompareAsync(name, frameAccurate: true, 47, 91);

    private static async Task CompareAsync(string name, bool frameAccurate, int startFrame, int endFrame)
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-mcp-points-");
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        try
        {
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                var locale = new LocalizationService();
                locale.SwitchLanguage("en-US");
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
                var config = new RemoveModeWorkflowTests.MemoryConfiguration();
                Locator.CurrentMutable.RegisterConstant<IConfigurationService>(config);
                var manager = DispatchProxy.Create<IDialogManager, ClipPointTransferTests.TransferDialogs>();
                var dialogs = (ClipPointTransferTests.TransferDialogs)(object)manager;
                var vm = new MainWindowViewModel(new DialogService(manager, viewModelFactory: type => Activator.CreateInstance(type)!), config);
                var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
                var frames = FrameAccurateExportTests.DecodeFrames(source);
                try
                {
                    vm.VideoPath = source;
                    Assert.True(await LoadVideo(vm));
                    vm.ExportSettings.CutMode.IsFrameAccurateMode = frameAccurate;
                    vm.IsRemoveMode = false;
                    await vm.Preview.SeekToKeyFrameAndDrawFrameAsync(frames[startFrame]);
                    await vm.MarkClipStartShortcutCommand.ExecuteAsync(null);
                    await vm.Preview.SeekToKeyFrameAndDrawFrameAsync(frames[endFrame]);
                    await vm.MarkClipEndShortcutCommand.ExecuteAsync(null);
                    dialogs.Path = Path.Combine(directory.FullName, "desktop.tscutpoints");
                    await vm.ExportClipPointsCommand.ExecuteAsync(null);
                    var desktop = await ClipPointService.LoadAsync(dialogs.Path);
                    var marked = Assert.Single(desktop.Clips);

                    // 终点参数与桌面端的出点相同，是保留的最后一帧（关键帧剪辑时为关键帧）。
                    using var index = MediaClipIndex.Open(source);
                    var end = marked.EndTime;
                    var (generated, results) = await McpTools.BuildClipPointsAsync(source,
                        [new ClipPointRequest(marked.StartTime, end, "Episode", "Checked")], frameAccurate,
                        CancellationToken.None);
                    var clip = Assert.Single(generated.Clips);
                    Assert.Equal(Header(desktop), Header(generated));
                    Assert.Equal(Boundaries(marked), Boundaries(clip));
                    Assert.Equal(index.Seconds(marked.StartPts), Assert.Single(results).Start);
                    Assert.Equal((marked.EndPts, index.Seconds(marked.EndPts)), (results[0].EndPts, results[0].End));
                    Assert.True(clip.NeedsBoundaryReview);
                    Assert.NotNull(clip.StartThumbnailJpeg);
                    Assert.NotNull(clip.EndThumbnailJpeg);

                    // 写出后在桌面端导入：来源一致，按保存的边界直接恢复，并保持待核对标记。
                    dialogs.Path = Path.Combine(directory.FullName, "mcp.tscutpoints");
                    await McpTools.WriteClipPointsAsync(generated, dialogs.Path, overwrite: false, CancellationToken.None);
                    await vm.ImportClipPointsCommand.ExecuteAsync(null);
                    var imported = Assert.Single(vm.Clips);
                    Assert.Equal((marked.StartPts, marked.EndPts, marked.StartPosition, marked.EndPosition, marked.EndFramePosition),
                        (imported.StartPts, imported.EndPts, imported.StartPosition, imported.EndPosition, imported.EndFramePosition));
                    Assert.True(imported.NeedsBoundaryReview);
                    Assert.Equal("Episode", imported.Name);
                    Assert.Equal("Checked", imported.Notes);
                    Assert.Equal(frameAccurate, vm.ExportSettings.CutMode.IsFrameAccurateMode);
                    Assert.NotNull(imported.StartThumbnail);

                    // 桌面端把这些片段另存为工程，与按同样剪辑点写出的工程相同；写出的工程在桌面端打开时同样按原边界恢复。
                    dialogs.Path = Path.Combine(directory.FullName, "desktop.tscut");
                    await vm.Project.SaveAsCommand.ExecuteAsync(null);
                    var saved = await CutterProjectService.LoadAsync(dialogs.Path);
                    var project = McpTools.ProjectOf(generated);
                    Assert.Equal(ProjectHeader(saved), ProjectHeader(project));
                    var savedClip = Assert.Single(saved.Clips);
                    var projectClip = Assert.Single(project.Clips);
                    Assert.Equal(Boundaries(savedClip), Boundaries(projectClip));
                    Assert.Equal((savedClip.Name, savedClip.Notes, savedClip.NeedsBoundaryReview),
                        (projectClip.Name, projectClip.Notes, projectClip.NeedsBoundaryReview));
                    var written = Path.Combine(directory.FullName, "mcp.tscut");
                    // 保存的音频延迟恢复到数值框与勾选框；没有启用时数值仍保留，只是不生效。
                    // 无头环境中不能确认替换当前内容，因此在另一个空的主窗口中打开。
                    await McpTools.WriteProjectAsync(generated, written, overwrite: false, CancellationToken.None, 120, frameAccurate);
                    var second = new MainWindowViewModel(new DialogService(manager, viewModelFactory: type => Activator.CreateInstance(type)!), config);
                    try
                    {
                        Assert.True(await second.Project.OpenCoreAsync(written, null));
                        Assert.Equal((120, frameAccurate, frameAccurate ? 120 : 0), (second.ExportSettings.AudioDelay.Milliseconds,
                            second.ExportSettings.AudioDelay.IsEnabled, second.ExportSettings.AudioDelay.EffectiveMs));
                        var opened = Assert.Single(second.Clips);
                        Assert.Equal((marked.StartPts, marked.EndPts, marked.StartPosition, marked.EndPosition, marked.EndFramePosition),
                            (opened.StartPts, opened.EndPts, opened.StartPosition, opened.EndPosition, opened.EndFramePosition));
                        Assert.True(opened.NeedsBoundaryReview);
                        Assert.Equal(("Episode", "Checked"), (opened.Name, opened.Notes));
                        Assert.Equal(frameAccurate, second.ExportSettings.CutMode.IsFrameAccurateMode);
                        Assert.NotNull(opened.StartThumbnail);
                    }
                    finally
                    {
                        second.Close();
                        await second.Strip.KeyFrames.IdleTask;
                        await second.Preview.DisposalTask;
                    }
                }
                finally
                {
                    vm.Close();
                    await vm.Strip.KeyFrames.IdleTask;
                    await vm.Preview.DisposalTask;
                }
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static object Header(ClipPointFile file) => (file.Source.Path, file.Source.Length,
        string.Join(',', file.Source.AnchorOffsets), file.Source.PrefixFingerprint, file.PreviewSelection, file.Duration,
        file.FirstFramePts, file.TimeBaseNumerator, file.TimeBaseDenominator, file.TimeBasedSource, file.CutMode, file.ClipMode);

    private static object ProjectHeader(CutterProject project) => (project.Version, project.Source!.Path, project.Source.Length,
        string.Join(',', project.Source.AnchorOffsets), project.Source.PrefixFingerprint, project.PreviewSelection,
        project.ExportCurrentProgramOnly, project.CutMode, project.ClipMode, project.Queue.Count);

    private static object Boundaries(ProjectClip clip) => (clip.StartTime, clip.EndTime, clip.StartPts, clip.EndPts,
        clip.StartPosition, clip.EndPosition, clip.EndFramePosition, clip.StartSignature, clip.EndSignature, clip.FrameAccurate,
        clip.IsSelected);

    private static Task<bool> LoadVideo(MainWindowViewModel vm) => (Task<bool>)typeof(MainWindowViewModel)
        .GetMethod("LoadVideoAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [null])!;
}
