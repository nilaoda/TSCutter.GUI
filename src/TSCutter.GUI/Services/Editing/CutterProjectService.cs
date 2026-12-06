using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Editing;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Services.Editing;

internal static class CutterProjectService
{
    internal const int MaximumProjectBytes = CutterProjectFile.MaximumProjectBytes;
    internal const int MaximumItems = CutterProjectFile.MaximumItems;
    private const int MaximumCapturedAnchorsPerSource = 32;

    public static void PopulateSources(CutterProject project)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var groups = project.Queue.GroupBy(item => Path.GetFullPath(item.Source.Path), comparer)
            .ToDictionary(group => group.Key, group => group.ToList(), comparer);
        if (project.Source is not null && !groups.ContainsKey(Path.GetFullPath(project.Source.Path)))
            groups.Add(Path.GetFullPath(project.Source.Path), []);

        foreach (var (path, items) in groups)
        {
            var boundaries = items.SelectMany(item => new[] { item.StartPosition, item.EndPosition });
            if (project.Source is not null && comparer.Equals(path, Path.GetFullPath(project.Source.Path)))
                boundaries = boundaries.Concat(project.Clips.SelectMany(clip =>
                    new[] { clip.StartPosition, clip.EndPosition }));
            var anchors = boundaries.Where(offset => offset >= 0).Distinct().Order().ToArray();
            if (anchors.Length > MaximumCapturedAnchorsPerSource)
                anchors = Enumerable.Range(0, MaximumCapturedAnchorsPerSource)
                    .Select(index => anchors[(int)((long)index * (anchors.Length - 1) /
                                                   (MaximumCapturedAnchorsPerSource - 1))]).ToArray();
            var source = Snapshot(path, anchors);
            if (project.Source is not null && comparer.Equals(path, Path.GetFullPath(project.Source.Path)))
                project.Source = source;
            foreach (var item in items)
                item.Source = source;
        }
    }

    public static bool IsSavedExportCurrent(ProjectClip clip, long savedSourceLength,
        long currentSourceLength) =>
        clip.WasExported && (clip.EndPosition >= 0 || currentSourceLength <= savedSourceLength);

    public static ProjectSource Snapshot(string path, IEnumerable<long>? anchors = null) =>
        CutterProjectFile.Snapshot(path, anchors);

    public static string Serialize(CutterProject project) =>
        JsonSerializer.Serialize(project, AppJsonContext.Default.CutterProject);

    public static CutterProject Deserialize(string json)
    {
        var project = JsonSerializer.Deserialize(json, AppJsonContext.Default.CutterProject)
            ?? throw new InvalidDataException("The project file is empty.");
        Validate(project);
        return project;
    }

    public static async Task<CutterProject> LoadAsync(string path, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? sourceLocations = null)
    {
        MediaFileAccess.Current.DemandReadable(path);
        if (new FileInfo(path).Length > MaximumProjectBytes)
            throw new InvalidDataException("The project file is too large.");
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => Prepare(
            JsonSerializer.Deserialize(json, AppJsonContext.Default.CutterProject)
            ?? throw new InvalidDataException("The project file is empty."), sourceLocations),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 校验读入的工程并按 <paramref name="sourceLocations"/> 重定位源文件；源文件缺失或内容不符时抛出
    /// <see cref="FileNotFoundException"/> 或 <see cref="ProjectSourceChangedException"/>。会读取源文件，应在后台线程调用。
    /// </summary>
    public static CutterProject Prepare(CutterProject project,
        IReadOnlyDictionary<string, string>? sourceLocations = null)
    {
        Validate(project, checkSourceFiles: false);
        var fileAccess = MediaFileAccess.Current;
        if (fileAccess.IsRestricted)
        {
            var sources = project.Queue.Select(item => item.Source.Path);
            if (project.Source is not null)
                sources = sources.Prepend(project.Source.Path);
            if (sourceLocations is not null)
                sources = sources.Concat(sourceLocations.Values);
            var outputs = project.Queue.Select(item => item.OutputFilePath)
                .Concat(project.Clips.Select(clip => clip.OutputFilePath).OfType<string>());
            fileAccess.DemandProjectPaths(sources, outputs);
        }
        ResolveSourceLocations(project, sourceLocations);
        Validate(project);
        return project;
    }

    public static async Task SaveAsync(string path, CutterProject project,
        CancellationToken cancellationToken = default, bool overwrite = true)
    {
        var json = await Task.Run(() =>
        {
            Validate(project);
            return Serialize(project);
        }, cancellationToken).ConfigureAwait(false);
        if (Encoding.UTF8.GetByteCount(json) > MaximumProjectBytes)
            throw new InvalidDataException("The project file is too large.");
        var fullPath = Path.GetFullPath(path);
        MediaFileAccess.Current.DemandOutput(fullPath);
        if (!string.Equals(Path.GetExtension(fullPath), ".tscut", StringComparison.OrdinalIgnoreCase) ||
            project.Source is not null && PathsEqual(fullPath, project.Source.Path) ||
            project.Queue.Any(item => PathsEqual(fullPath, item.Source.Path) ||
                                      PathsEqual(fullPath, item.OutputFilePath)))
            throw new InvalidDataException("The project path conflicts with a media file or export target.");
        var directory = Path.GetDirectoryName(fullPath)!;
        var temporaryPath = Path.Combine(directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporaryPath, json, cancellationToken).ConfigureAwait(false);
            MediaFileAccess.Current.PublishOutput(temporaryPath, fullPath, overwrite);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    public static void Validate(CutterProject project) => CutterProjectFile.Validate(project);

    private static void Validate(CutterProject project, bool checkSourceFiles) =>
        CutterProjectFile.Validate(project, checkSourceFiles);

    private static void ResolveSourceLocations(CutterProject project,
        IReadOnlyDictionary<string, string>? sourceLocations) =>
        CutterProjectFile.ResolveSourceLocations(project, sourceLocations);

    internal static string GetSourceFileName(string path) => CutterProjectFile.GetSourceFileName(path);

    internal static void ValidateClip(ProjectClip clip, long sourceLength, bool timeBased, bool checkSourceFiles) =>
        CutterProjectFile.ValidateClip(clip, sourceLength, timeBased, checkSourceFiles);

    internal static void ValidateSourceShape(ProjectSource source, bool checkSourceFiles) =>
        CutterProjectFile.ValidateSourceShape(source, checkSourceFiles);

    private static bool PathsEqual(string left, string right) => MediaFileUtil.PathsEqual(left, right);
}
