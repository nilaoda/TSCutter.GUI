using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FileSystem;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.Core.Discs;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Discs;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.ViewModels.Application;

namespace TSCutter.GUI.ViewModels.Editing.Projects;

/// <summary>工程文件：打开、保存、判断是否有未保存的修改，以及替换当前内容前的确认。</summary>
public sealed partial class ProjectViewModel : ObservableObject
{
    private readonly IProjectWorkspace workspace;
    private readonly IDialogService dialogs;
    private readonly RecentItemsViewModel recentItems;
    // 上次保存或打开时的内容；工程路径存在而内容为 null 表示需要重新保存（例如重新定位过源文件）。
    private string? savedState;
    private string? savedJoinerState;
    private bool joinerSourcesRelocated;

    internal ProjectViewModel(IProjectWorkspace workspace, IDialogService dialogs, IConfigurationService configService,
        RecentItemsViewModel recentItems)
    {
        this.workspace = workspace;
        this.dialogs = dialogs;
        this.recentItems = recentItems;
        Recovery = new ProjectRecovery(this, workspace, configService);
    }

    internal ProjectRecovery Recovery { get; }

    /// <summary>当前工程文件的路径；尚未保存过或已换源时为 null。</summary>
    [ObservableProperty]
    public partial string? FilePath { get; private set; }

    /// <summary>内容从恢复文件载入、尚未保存：即使没有工程路径也视为有未保存的修改。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    public partial bool IsRecovered { get; private set; }

    internal void SetPath(string? path)
    {
        FilePath = path;
        // 换源、打开或保存工程后不再是恢复出来的未保存内容。
        IsRecovered = false;
    }

    public static bool IsProjectFile(string? path) =>
        string.Equals(Path.GetExtension(path), ".tscut", StringComparison.OrdinalIgnoreCase);

    /// <summary>编辑内容有变化。</summary>
    internal void NotifyChanged() => OnPropertyChanged(nameof(HasUnsavedChanges));

    /// <summary>视频、队列或加载状态变化后，更新打开与保存命令。</summary>
    internal void RefreshCommands()
    {
        OpenCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        SaveAsCommand.NotifyCanExecuteChanged();
    }

    private bool HasJoinerEntries => workspace.JoinerEntries.Count > 0;

    /// <summary>有可以写入工程的内容。</summary>
    internal bool HasContent => workspace.IsVideoInitialized || workspace.ExportQueue.Count > 0 || HasJoinerEntries || CanSaveClearedJoiner;

    // 仅含拼接条目的工程在清空条目后仍可保存；新建的空工作区不能保存。
    private bool CanSaveClearedJoiner => !workspace.IsVideoInitialized && workspace.ExportQueue.Count == 0 && !HasJoinerEntries &&
        (IsRecovered || FilePath is not null && savedJoinerState is not null);

    private string? CaptureJoinerState() => workspace.JoinerEntries.Capture() is { } joiner
        ? JsonSerializer.Serialize(joiner, AppJsonContext.Default.ProjectJoiner) : null;

    /// <summary>
    /// 视频、片段或导出队列有未保存的修改。换源时保留拼接条目，不因条目改动提示保存；替换整个工程或退出时才检查队列。
    /// </summary>
    internal bool HasUnsavedVideoChanges
    {
        get
        {
            if (IsRecovered || FilePath is not null && savedState is null)
                return workspace.IsVideoInitialized || workspace.ExportQueue.Count > 0;
            return FilePath is not null &&
                savedState != CutterProjectService.Serialize(workspace.CaptureProject(includeNavigation: false));
        }
    }

    internal bool HasUnsavedJoinerChanges => HasJoinerEntries && joinerSourcesRelocated ||
        (FilePath is not null || HasJoinerEntries) && savedJoinerState != CaptureJoinerState();

    public bool HasUnsavedChanges => IsRecovered || HasUnsavedVideoChanges || HasUnsavedJoinerChanges;

    /// <summary>当前内容与工程文件一致，以后的修改与此时比较。</summary>
    internal void MarkSaved()
    {
        savedState = CutterProjectService.Serialize(workspace.CaptureProject(includeNavigation: false));
        savedJoinerState = CaptureJoinerState();
        NotifyChanged();
    }

    /// <summary>采集要写入工程的全部内容，含拼接条目，不含缩略图。</summary>
    internal CutterProject Capture(bool includeNavigation)
    {
        var project = workspace.CaptureProject(includeNavigation);
        project.Joiner = workspace.JoinerEntries.Capture();
        if (project.Joiner is null && CanSaveClearedJoiner)
            project.Joiner = new ProjectJoiner();
        if (project.Joiner is not null)
            project.Version = Math.Max(project.Version, 7);
        if (CutterProjectFile.RequiresContainerVersion(project))
            project.Version = Math.Max(project.Version, 8);
        if (CutterProjectFile.HasDiscSources(project))
            project.Version = Math.Max(project.Version, 9);
        if (CutterProjectFile.HasMergedQueueItems(project))
            project.Version = Math.Max(project.Version, 10);
        return project;
    }

    private bool CanOpen => !workspace.IsLoadingVideo && !workspace.IsTransferringClipPoints;

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private async Task OpenAsync()
    {
        var settings = new OpenFileDialogSettings
        {
            Title = LocalizationManager.Instance.String_Project_Open,
            Filters = [new(LocalizationManager.Instance.String_Project_Files, ["tscut"])]
        };
        var selected = await dialogs.ShowOpenFilesAtImportFolderAsync(workspace, settings);
        if (!selected.Any())
            return;

        await OpenPathAsync(selected[0].LocalPath);
    }

    internal Task OpenPathAsync(string projectPath) => OpenCoreAsync(projectPath, recoveryPath: null);

    /// <summary>
    /// 打开工程文件；<paramref name="recoveryPath"/> 不为 null 时改从恢复文件载入，
    /// 此时 <paramref name="projectPath"/> 是它对应的工程文件（可能为 null），载入后标记为未保存。返回是否已载入。
    /// </summary>
    internal async Task<bool> OpenCoreAsync(string? projectPath, string? recoveryPath)
    {
        if (workspace.IsTransferringClipPoints)
            return false;
        if (workspace.IsLoadingVideo) return false;
        CutterProject? project;
        var sourceLocations = new Dictionary<string, string>(MediaFileUtil.PathComparer);
        var openFailed = recoveryPath is null
            ? LocalizationManager.Instance.String_Project_OpenFailed
            : LocalizationManager.Instance.String_Recovery_Failed;
        try
        {
            project = await LoadAsync(projectPath, recoveryPath, sourceLocations);
            if (project is null)
                return false;
        }
        catch (Exception exception)
        {
            await MainWindowMessages.ShowAsync(string.Format(openFailed, FormatError(exception)),
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return false;
        }

        if (workspace.IsLoadingVideo || workspace.IsJoinerBusy) return false;
        var revision = workspace.JoinerEntries.Revision;
        if (workspace.IsEditingJoinerEntry || HasUnsavedChanges)
        {
            if (!await ConfirmReplacementAsync()) return false;
        }
        else if ((workspace.IsVideoInitialized || workspace.Clips.Count > 0 || workspace.ExportQueue.Count > 0 || HasJoinerEntries) &&
                 !await MainWindowMessages.ConfirmAsync(LocalizationManager.Instance.String_Project_ReplaceConfirm))
            return false;

        // 确认期间仍可在拼接窗口修改队列。若队列未变，则锁定队列直至工程加载完成。
        if (workspace.IsLoadingVideo || workspace.JoinerEntries.Revision != revision || workspace.JoinerEntries.IsEditing ||
            workspace.IsJoinerBusy)
            return false;
        workspace.JoinerEntries.IsEditing = true;
        try
        {
            if (!await workspace.InstallProjectAsync(project, openFailed))
                return false;
        }
        finally
        {
            workspace.JoinerEntries.IsEditing = false;
        }
        SetPath(projectPath);
        // 单独记录源文件的重新定位，保留用于比较的队列快照，才能在删掉最后一项时识别出改动。
        joinerSourcesRelocated = sourceLocations.Count > 0 && project.Joiner is { } joiner &&
            joiner.Entries.Any(item => sourceLocations.Values.Contains(item.Source.Path, MediaFileUtil.PathComparer));
        if (recoveryPath is not null)
        {
            // 从恢复文件载入的内容尚未保存。换源后，拼接条目仍须按未保存的内容处理。
            savedState = null;
            savedJoinerState = null;
            IsRecovered = true;
            if (projectPath is null && project.Source is not null)
                recentItems.Record(project.Source.Disc is { } disc
                    ? new RecentItem
                    {
                        Kind = RecentItemKind.Disc, Path = project.Source.Path, DiscKind = disc.Kind,
                        DiscInputPath = project.Source.Path, DiscTitle = disc.Title
                    }
                    : new RecentItem { Kind = RecentItemKind.Video, Path = project.Source.Path });
            return true;
        }
        MarkSaved();
        Recovery.Discard();
        recentItems.RecordProject(projectPath!, project.Clips.Count);
        DialogFolderMemory.Shared.RememberImport(projectPath);
        if (sourceLocations.Count > 0)
        {
            savedState = null;
            NotifyChanged();
        }
        return true;
    }

    private async Task<CutterProject?> LoadAsync(string? projectPath, string? recoveryPath,
        Dictionary<string, string> sourceLocations)
    {
        var projectFolder = projectPath is null ? null : Path.GetDirectoryName(Path.GetFullPath(projectPath));
        var attempt = await TryLoadAsync();
        while (attempt.SourcePath is { } sourcePath)
        {
            var nearby = projectFolder is null ? null
                : CutterProjectFile.FindNearby(projectFolder, sourcePath, attempt.IsDiscFolder);
            string location;
            if (nearby is not null && !attempt.ContentsChanged && !sourceLocations.ContainsKey(sourcePath))
            {
                location = nearby;
            }
            else
            {
                var prompt = string.Format(attempt.ContentsChanged
                    ? LocalizationManager.Instance.String_Project_SourceLocateMismatch
                    : LocalizationManager.Instance.String_Project_SourceLocateConfirm, sourcePath);
                if (!await MainWindowMessages.ConfirmAsync(prompt, LocalizationManager.Instance.String_Project_SourceLocate))
                    return null;
                // 没有工程文件时（从视频开始的恢复内容）从原源文件所在的文件夹开始，文件夹也不在时由系统决定。
                var startFolder = projectFolder ?? ExistingFolderOf(sourcePath);
                if (await PickSourceAsync(startFolder, attempt.IsDiscFolder) is not { } picked)
                    return null;
                location = picked;
                DialogFolderMemory.Shared.RememberImport(location);
            }
            sourceLocations[sourcePath] = location;
            attempt = await TryLoadAsync();
        }
        return attempt.Project;

        async Task<string?> PickSourceAsync(string? startFolder, bool isDiscFolder)
        {
            var start = startFolder is null ? null : new DesktopDialogStorageFolder(startFolder);
            if (isDiscFolder)
            {
                var folder = await dialogs.ShowOpenFolderDialogAsync(workspace, new OpenFolderDialogSettings
                {
                    Title = LocalizationManager.Instance.String_Project_SourceLocate, SuggestedStartLocation = start
                });
                // 与打开光盘文件夹相同，选中 VIDEO_TS 或 BDMV 时使用上一级文件夹。
                return folder?.Path is null ? null : DiscScanService.GetDirectoryRoot(folder.Path.LocalPath) ?? folder.Path.LocalPath;
            }
            var files = await dialogs.ShowOpenFilesDialogAsync(workspace, new OpenFileDialogSettings
            {
                Title = LocalizationManager.Instance.String_Project_SourceLocate, SuggestedStartLocation = start,
                Filters = VideoFileFilters.Open
            });
            return files.Count == 0 ? null : files[0].LocalPath;
        }

        async Task<(CutterProject? Project, string? SourcePath, bool ContentsChanged, bool IsDiscFolder)> TryLoadAsync()
        {
            try
            {
                var project = recoveryPath is null
                    ? await CutterProjectService.LoadAsync(projectPath!, sourceLocations: sourceLocations)
                    : await Task.Run(() => CutterProjectService.Prepare(
                        ProjectRecoveryStore.Read(recoveryPath).Project, sourceLocations));
                return (project, null, false, false);
            }
            catch (FileNotFoundException missing) when (missing.FileName is not null &&
                                                       !MediaFileUtil.PathsEqual(missing.FileName, recoveryPath ?? projectPath!))
            {
                return (null, missing.FileName, false, missing is ProjectDiscFolderMissingException);
            }
            catch (ProjectSourceChangedException changed)
            {
                return (null, changed.SourcePath, true, changed.IsDiscFolder);
            }
        }

        static string? ExistingFolderOf(string path)
        {
            try
            {
                var folder = Path.GetDirectoryName(path);
                return Path.IsPathFullyQualified(path) && Directory.Exists(folder) ? folder : null;
            }
            catch (Exception exception) when (exception is ArgumentException or PathTooLongException)
            {
                return null;
            }
        }
    }

    private bool CanSave => !workspace.IsLoadingVideo && !workspace.JoinerEntries.IsEditing && !workspace.IsEditingJoinerEntry &&
        HasContent;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync() => await SaveCoreAsync(saveAs: false);

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsAsync() => await SaveCoreAsync(saveAs: true);

    private async Task<bool> SaveCoreAsync(bool saveAs)
    {
        if (workspace.IsEditingJoinerEntry)
            return false;
        var path = saveAs ? null : FilePath;
        if (path is not null && !MediaFileAccess.Current.AllowsOutput(path))
            path = null;
        var overwrite = path is not null || !MediaFileAccess.Current.IsRestricted;
        if (path is null)
        {
            var settings = new SaveFileDialogSettings
            {
                Title = LocalizationManager.Instance.String_Project_Save,
                SuggestedFileName = GetSuggestedName(),
                Filters = [new(LocalizationManager.Instance.String_Project_Files, ["tscut"])],
                DefaultExtension = "tscut"
            };
            // 已保存过的工程另存为时仍从工程所在目录开始，新工程按导出目录定位。
            IDialogStorageFile? result;
            if (FilePath is not null)
            {
                settings.SuggestedStartLocation = new DesktopDialogStorageFolder(Path.GetDirectoryName(FilePath)!);
                result = await dialogs.ShowSaveFileInFolderAsync(workspace, settings);
            }
            else
            {
                result = await dialogs.ShowSaveFileAtExportFolderAsync(workspace, settings,
                    Path.GetDirectoryName(workspace.VideoPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            }
            if (result?.Path is null)
                return false;
            path = result.Path.LocalPath;
            if (workspace.IsEditingJoinerEntry)
                return false;
        }

        try
        {
            var project = Capture(includeNavigation: true);
            var state = CutterProjectService.Serialize(workspace.CaptureProject(includeNavigation: false));
            var joinerState = CaptureJoinerState();
            var thumbnails = new Bitmap?[project.Clips.Count * 2];
            try
            {
                for (var index = 0; index < workspace.Clips.Count; index++)
                {
                    var clip = workspace.Clips[index];
                    thumbnails[index * 2] = ProjectThumbnail.Copy(clip.StartThumbnail);
                    thumbnails[index * 2 + 1] = ProjectThumbnail.Copy(clip.EndThumbnail);
                }
                await Task.Run(() =>
                {
                    for (var index = 0; index < project.Clips.Count; index++)
                    {
                        project.Clips[index].StartThumbnailJpeg = ProjectThumbnail.Encode(thumbnails[index * 2]);
                        project.Clips[index].EndThumbnailJpeg = ProjectThumbnail.Encode(thumbnails[index * 2 + 1]);
                    }
                    CutterProjectService.PopulateSources(project);
                });
                await CutterProjectService.SaveAsync(path, project, overwrite: overwrite);
            }
            finally
            {
                foreach (var thumbnail in thumbnails) thumbnail?.Dispose();
            }
            SetPath(path);
            savedState = state;
            savedJoinerState = joinerState;
            joinerSourcesRelocated = false;
            RefreshCommands();
            NotifyChanged();
            if (!HasUnsavedChanges)
                Recovery.Discard();
            recentItems.RecordProject(path, project.Clips.Count);
            return true;
        }
        catch (Exception exception)
        {
            await MainWindowMessages.ShowAsync(string.Format(
                    LocalizationManager.Instance.String_Project_SaveFailed,
                    FormatError(exception)),
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return false;
        }
    }

    private string GetSuggestedName()
    {
        var name = FilePath is not null
            ? Path.GetFileNameWithoutExtension(FilePath)
            : string.IsNullOrEmpty(workspace.VideoPath) ? "TSCutter"
            : Directory.Exists(workspace.VideoPath) ? Path.GetFileName(workspace.VideoPath) // 光盘文件夹名称中的点不是扩展名。
            : Path.GetFileNameWithoutExtension(workspace.VideoPath);
        while (name.EndsWith(".tscut", StringComparison.OrdinalIgnoreCase))
            name = name[..^".tscut".Length];
        return string.IsNullOrWhiteSpace(name) ? "TSCutter" : name;
    }

    /// <summary>替换当前内容前确认未保存的修改；<paramref name="keepJoiner"/> 表示拼接条目会保留，不必检查。</summary>
    public async Task<bool> ConfirmReplacementAsync(bool keepJoiner = false)
    {
        if (workspace.IsEditingJoinerEntry && !await workspace.DiscardJoinerEditAsync())
            return false;
        var willLoseChanges = keepJoiner ? HasUnsavedVideoChanges : HasUnsavedChanges;
        if (!willLoseChanges) return true;
        var revision = workspace.JoinerEntries.Revision;
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktopApp)
            return false;
        var result = await MainWindowMessages.ShowForAsync(desktopApp.MainWindow!,
            LocalizationManager.Instance.String_Project_UnsavedChanges,
            LocalizationManager.Instance.String_Project_Save,
            MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (result == MessageBoxResult.Yes)
        {
            if (!await SaveCoreAsync(saveAs: false))
                return false;
        }
        else if (result != MessageBoxResult.No)
            return false;

        // 确认只适用于提示时的队列。若替换工程会丢失确认期间新增的修改，则中止操作。
        return keepJoiner || revision == workspace.JoinerEntries.Revision;
    }

    internal static string FormatError(Exception exception) => exception switch
    {
        ProjectSourceChangedException changed => string.Format(
            LocalizationManager.Instance.String_Project_SourceChanged, changed.SourcePath),
        FileNotFoundException missing when missing.FileName is not null => string.Format(
            LocalizationManager.Instance.String_Project_SourceMissing, missing.FileName),
        DiscScanException => DiscScanService.DescribeFailure(exception),
        DiscOpenException open => string.Format(LocalizationManager.Instance.String_Disc_OpenFailed, open.Message),
        InvalidDataException or System.Text.Json.JsonException =>
            LocalizationManager.Instance.String_Project_Invalid,
        _ => exception.Message
    };
}
