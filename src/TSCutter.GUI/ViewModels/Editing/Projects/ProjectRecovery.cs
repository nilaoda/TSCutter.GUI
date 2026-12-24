using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Classic.CommonControls.Dialogs;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Media;

namespace TSCutter.GUI.ViewModels.Editing.Projects;

/// <summary>
/// 自动保存与崩溃恢复：按设定间隔把未保存的剪辑状态写入本实例的恢复文件，
/// 正常关闭、保存工程或放弃修改时删除；启动时对已不在运行的实例留下的恢复文件提示恢复。
/// 光盘来源不写入恢复文件。打开光盘时，若导出队列为空，可单独保存有改动的合并队列。
/// </summary>
internal sealed class ProjectRecovery(ProjectViewModel session, IProjectWorkspace workspace, IConfigurationService configService)
{
    // 每次删除递增；排队中、尚未落盘的写入发现代数变化后放弃，避免删除后又写回旧内容。
    private int generation;
    private bool isWriting;
    // 上次成功写入时的工程内容（不含缩略图与浏览位置）和工程路径；状态为 null 表示本实例当前没有恢复文件。
    private string? lastState;
    private string? lastPath;
    // 启动时提示恢复期间暂停自动保存，避免删掉刚认领的恢复文件。
    private bool isPaused;
    private bool isStarted;
    private DispatcherTimer? timer;
    // 缩略图按位图实例缓存编码结果，每次只编码新截取的缩略图；位图被替换释放后缓存项随之回收。
    private readonly ConditionalWeakTable<Bitmap, byte[]> encodedThumbnails = new();

    /// <summary>写入与删除都排在同一条后台任务链上依次执行，删除总在之前的写入完成之后进行。</summary>
    internal Task PendingWork { get; private set; } = Task.CompletedTask;

    internal ProjectRecoveryStore Store { get; set; } = ProjectRecoveryStore.Default;

    /// <summary>启动后开始定时自动保存；设置关闭时不启动。</summary>
    internal void Start()
    {
        isStarted = true;
        ApplySettings();
    }

    internal void ApplySettings()
    {
        if (!isStarted)
            return;
        var config = configService.CurrentConfig;
        if (!config.AutoSaveRecovery)
        {
            timer?.Stop();
            Discard();
            return;
        }
        if (timer is null)
        {
            timer = new DispatcherTimer(DispatcherPriority.Background);
            timer.Tick += (_, _) => _ = SaveAsync();
        }
        var interval = TimeSpan.FromSeconds(AppConfig.NormalizeAutoSaveInterval(config.AutoSaveIntervalSeconds));
        if (timer.Interval != interval || !timer.IsEnabled)
        {
            timer.Stop();
            timer.Interval = interval;
            timer.Start();
        }
    }

    /// <summary>
    /// 有变化时写入恢复文件，没有需要恢复的内容时删除。
    /// 已打开的工程只在有未保存修改时写入；视频或导出队列只要有片段或任务就写入。
    /// 界面线程只抓取状态并复制新截取的缩略图，编码、读取源文件指纹与写入在后台进行。
    /// </summary>
    internal async Task SaveAsync()
    {
        if (isPaused || isWriting || workspace.IsLoadingVideo || workspace.JoinerEntries.IsEditing && !workspace.IsEditingJoinerEntry)
            return;
        CutterProject project;
        string state;
        byte[]?[] thumbnails;
        var pending = new List<(int Index, Bitmap Original, Bitmap? Copy)>();
        try
        {
            var clips = workspace.ProjectClips;
            if (session.HasDiscSources)
            {
                // 光盘标题和任务不能写入工程。导出队列非空时，不用仅含合并队列的快照覆盖原恢复文件。
                if (workspace.ExportQueue.Count > 0 || !session.HasUnsavedJoinerChanges || workspace.JoinerEntries.Count == 0)
                    return;
                project = new CutterProject { Version = 7, Joiner = workspace.JoinerEntries.Capture() };
                clips = [];
            }
            else
            {
                // 换源会解除工程路径关联，但未改动的已保存合并队列仍不需要自动保存。
                var hasLooseEdits = session.FilePath is null && (clips.Count > 0 || workspace.ExportQueue.Count > 0);
                if (!session.HasContent || !hasLooseEdits && !session.HasUnsavedChanges)
                {
                    if (lastState is not null)
                        Discard();
                    return;
                }
                project = session.Capture(includeNavigation: true);
            }
            // 比较用的内容不含浏览位置，与已保存工程的比较口径一致；只拖动时间轴不会触发写入。
            var navigation = (project.CurrentTime, project.TimelineZoomLevel, project.TimelineViewStart);
            (project.CurrentTime, project.TimelineZoomLevel, project.TimelineViewStart) = (0, 0, 0);
            state = CutterProjectService.Serialize(project);
            (project.CurrentTime, project.TimelineZoomLevel, project.TimelineViewStart) = navigation;
            if (state == lastState && session.FilePath == lastPath)
                return;

            thumbnails = new byte[]?[clips.Count * 2];
            for (var index = 0; index < clips.Count; index++)
            {
                Collect(index * 2, clips[index].StartThumbnail);
                Collect(index * 2 + 1, clips[index].EndThumbnail);
            }
        }
        catch (Exception exception)
        {
            foreach (var item in pending)
                item.Copy?.Dispose();
            Console.WriteLine($"Failed to capture recovery state: {exception.Message}");
            return;
        }

        var startedAt = generation;
        var projectPath = session.FilePath;
        var store = Store;
        isWriting = true;
        var write = PendingWork.ContinueWith(_ => Write(store, startedAt, projectPath, project,
                thumbnails, pending), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        PendingWork = write;
        try
        {
            if (await write && startedAt == generation)
                (lastState, lastPath) = (state, projectPath);
        }
        finally
        {
            isWriting = false;
        }

        void Collect(int index, Bitmap? bitmap)
        {
            if (bitmap is null)
                return;
            if (encodedThumbnails.TryGetValue(bitmap, out var jpeg))
                thumbnails[index] = jpeg;
            else
                pending.Add((index, bitmap, ProjectThumbnail.Copy(bitmap)));
        }
    }

    private bool Write(ProjectRecoveryStore store, int startedAt, string? projectPath, CutterProject project,
        byte[]?[] thumbnails, List<(int Index, Bitmap Original, Bitmap? Copy)> pending)
    {
        try
        {
            if (Volatile.Read(ref generation) != startedAt)
                return false;
            foreach (var (index, original, copy) in pending)
            {
                var jpeg = ProjectThumbnail.Encode(copy);
                if (jpeg is not null)
                    encodedThumbnails.AddOrUpdate(original, jpeg);
                thumbnails[index] = jpeg;
            }
            for (var index = 0; index < project.Clips.Count; index++)
            {
                project.Clips[index].StartThumbnailJpeg = thumbnails[index * 2];
                project.Clips[index].EndThumbnailJpeg = thumbnails[index * 2 + 1];
            }
            CutterProjectService.PopulateSources(project);
            var file = new ProjectRecoveryFile { SavedUtc = DateTime.UtcNow, ProjectPath = projectPath, Project = project };
            var content = ProjectRecoveryStore.Serialize(file);
            // 片段很多时去掉缩略图，保证恢复文件仍能按工程大小上限读回。
            if (content.Length > CutterProjectService.MaximumProjectBytes)
            {
                foreach (var clip in project.Clips)
                {
                    clip.StartThumbnailJpeg = null;
                    clip.EndThumbnailJpeg = null;
                }
                content = ProjectRecoveryStore.Serialize(file);
            }
            if (Volatile.Read(ref generation) != startedAt)
                return false;
            store.Write(content);
            return true;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Failed to write recovery file: {exception.Message}");
            return false;
        }
        finally
        {
            foreach (var item in pending)
                item.Copy?.Dispose();
        }
    }

    /// <summary>删除本实例的恢复文件，并作废尚未落盘的写入。</summary>
    internal void Discard()
    {
        Interlocked.Increment(ref generation);
        (lastState, lastPath) = (null, null);
        var store = Store;
        PendingWork = PendingWork.ContinueWith(_ => store.DeleteOwn(), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>正常退出：停止自动保存并等待恢复文件删除完成。</summary>
    public void DiscardOnExit()
    {
        timer?.Stop();
        isStarted = false;
        Discard();
        try
        {
            PendingWork.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException exception)
        {
            Console.WriteLine($"Failed to remove recovery file: {exception.InnerException?.Message}");
        }
    }

    /// <summary>
    /// 启动时逐个提示恢复上次未正常退出时留下的工作；恢复其中一份后不再提示其余的，留到下次启动。
    /// 返回是否已恢复。
    /// </summary>
    internal async Task<bool> OfferAsync()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
            { MainWindow: { } owner })
            return false;
        var store = Store;
        isPaused = true;
        try
        {
            var entries = await Task.Run(() => store.FindOrphans()
                .Select(entry => (Entry: entry, SourceExists: entry.SourcePath is not { } path || File.Exists(path)))
                .ToList());
            for (var index = 0; index < entries.Count; index++)
            {
                var (entry, sourceExists) = entries[index];
                var message = Describe(entry, sourceExists);
                var title = LocalizationManager.Instance.String_Recovery_Title +
                            (entries.Count > 1 ? $" ({index + 1}/{entries.Count})" : string.Empty);
                var result = await MessageBox.ShowDialog(owner, message, title,
                    MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (result == MessageBoxResult.No)
                {
                    ProjectRecoveryStore.Discard(entry);
                    continue;
                }
                if (result != MessageBoxResult.Yes || !store.Claim(entry))
                    continue;
                var restored = false;
                try
                {
                    restored = await session.OpenCoreAsync(entry.ProjectPath, store.OwnFilePath);
                }
                finally
                {
                    // 没有恢复成功（例如取消了重新定位源文件或载入出错）时放回原处，下次启动仍会提示。
                    if (!restored)
                        store.Release(entry);
                }
                return restored;
            }
            return false;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Failed to offer project recovery: {exception.Message}");
            return false;
        }
        finally
        {
            isPaused = false;
        }
    }

    // 恢复提示的正文：源文件、工程、片段与任务数量、保存时间。
    private static string Describe(ProjectRecoveryEntry entry, bool sourceExists)
    {
        var strings = LocalizationManager.Instance;
        var sourceText = entry.SourcePath is not { } source ? strings.String_Recovery_NoSource
            : sourceExists ? source
            : string.Format(strings.String_Recovery_SourceMissing, source);
        var projectText = entry.ProjectPath ?? strings.String_Recovery_NotSaved;
        var time = entry.SavedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        return string.Format(strings.String_Recovery_Prompt, sourceText, projectText,
            entry.ClipCount, entry.QueueCount, time, entry.JoinerCount);
    }
}
