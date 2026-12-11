using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.Media;

namespace TSCutter.Core.Editing;

/// <summary>
/// 工程（.tscut）与剪辑点文件（.tscutpoints）的读取、校验与源文件定位，桌面端与命令行共用。
/// 支持工程版本 1–6；源文件按保存的长度与采样指纹校验，录制中仍在增长的文件只要已保存的前缀不变即视为同一来源。
/// </summary>
public static class CutterProjectFile
{
    public const int MaximumProjectBytes = 16 * 1024 * 1024;
    public const int MaximumItems = 10_000;
    private const string ClipPointFileTooLarge = "The clip point file is too large.";

    /// <summary>读取工程并按 <paramref name="sourceLocations"/>（原路径 → 新路径）重定位源文件，然后完整校验。</summary>
    public static CutterProject Load(string path, IReadOnlyDictionary<string, string>? sourceLocations = null)
    {
        var project = Deserialize(ReadText(path, "The project file is too large."), out _);
        Validate(project, checkSourceFiles: false);
        ResolveSourceLocations(project, sourceLocations);
        Validate(project);
        return project;
    }

    /// <summary>
    /// 与桌面端打开工程相同的自动重定位：源文件不在原位置时，改用工程所在文件夹中的同名文件，仍须通过保存的指纹校验。
    /// 找不到或内容不符时抛出 <see cref="FileNotFoundException"/> 或 <see cref="ProjectSourceChangedException"/>（不交互）。
    /// </summary>
    public static CutterProject LoadNearSources(string path, out IReadOnlyDictionary<string, string> relocated)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var locations = new Dictionary<string, string>(MediaFileUtil.PathComparer);
        relocated = locations;
        while (true)
        {
            try
            {
                return Load(path, locations);
            }
            catch (FileNotFoundException missing) when (missing.FileName is { } sourcePath &&
                                                       !MediaFileUtil.PathsEqual(sourcePath, path))
            {
                var nearby = Path.Combine(folder, GetSourceFileName(sourcePath));
                if (locations.ContainsKey(sourcePath) || !File.Exists(nearby) || MediaFileUtil.PathsEqual(nearby, sourcePath))
                    throw;
                locations[sourcePath] = nearby;
            }
        }
    }

    /// <summary>读取剪辑点文件并按 <see cref="ValidateClipPoints"/> 校验；不打开源文件。</summary>
    public static ClipPointFile LoadClipPoints(string path) => DeserializeClipPoints(ReadText(path, ClipPointFileTooLarge));

    /// <summary>异步读取并校验剪辑点文件；不打开源文件。</summary>
    public static async Task<ClipPointFile> LoadClipPointsAsync(string path, CancellationToken token = default)
    {
        CheckReadAccessAndSize(path, ClipPointFileTooLarge);
        var json = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
        return DeserializeClipPoints(json);
    }

    /// <summary>校验并序列化剪辑点文件，检查保存为 UTF-8 后的大小。</summary>
    public static string SerializeClipPoints(ClipPointFile file)
    {
        ValidateClipPoints(file);
        var json = JsonSerializer.Serialize(file, CutterJsonContext.Default.ClipPointFile);
        if (Encoding.UTF8.GetByteCount(json) > MaximumProjectBytes)
            throw new InvalidDataException(ClipPointFileTooLarge);
        return json;
    }

    /// <summary>校验并序列化工程（会读取源文件核对快照），检查保存为 UTF-8 后的大小。</summary>
    public static string Serialize(CutterProject project)
    {
        Validate(project);
        var json = JsonSerializer.Serialize(project, CutterJsonContext.Default.CutterProject);
        if (Encoding.UTF8.GetByteCount(json) > MaximumProjectBytes)
            throw new InvalidDataException("The project file is too large.");
        return json;
    }

    private static ClipPointFile DeserializeClipPoints(string json)
    {
        var file = JsonSerializer.Deserialize(json, CutterJsonContext.Default.ClipPointFile)
                   ?? throw new InvalidDataException("The clip point file is empty.");
        ValidateClipPoints(file);
        return file;
    }

    /// <summary>剪辑点文件的格式、版本、时间基准、预览轨道、来源与各片段边界都须有效，与桌面端导入时的规则相同。</summary>
    public static void ValidateClipPoints(ClipPointFile file)
    {
        if (file.Format != "TSCutter.ClipPoints" || file.Version != 1 || file.Source is null ||
            file.Clips is not { Count: > 0 and <= MaximumItems } ||
            !double.IsFinite(file.Duration) || file.Duration <= 0 || file.Duration > TimeSpan.MaxValue.TotalSeconds / 4 ||
            file.TimeBaseNumerator <= 0 || file.TimeBaseDenominator <= 0 ||
            !Enum.IsDefined(file.CutMode) || !Enum.IsDefined(file.ClipMode) ||
            file.PreviewSelection is not { StreamIndex: >= 0 } || file.FirstFramePts == long.MinValue)
            throw new InvalidDataException("Invalid clip point file.");
        ValidateSourceShape(file.Source, checkSourceFiles: false);
        foreach (var clip in file.Clips)
        {
            ValidateClip(clip, file.Source.Length, file.TimeBasedSource, checkSourceFiles: false);
            if (clip.EndFramePosition < -1 || clip.EndFramePosition > file.Source.Length ||
                clip.StartTime > TimeSpan.MaxValue.TotalSeconds / 4 || clip.EndTime > TimeSpan.MaxValue.TotalSeconds / 4 ||
                clip.StartPts == long.MinValue || clip.EndPts == long.MinValue ||
                clip.FrameAccurate && file.CutMode != ClipCutMode.FrameAccurate)
                throw new InvalidDataException("Invalid clip boundaries.");
        }
    }

    public static CutterProject Deserialize(string json, out int version)
    {
        var project = JsonSerializer.Deserialize(json, CutterJsonContext.Default.CutterProject)
                      ?? throw new InvalidDataException("The project file is empty.");
        version = project.Version;
        return project;
    }

    private static string ReadText(string path, string tooLargeMessage)
    {
        CheckReadAccessAndSize(path, tooLargeMessage);
        return File.ReadAllText(path);
    }

    private static void CheckReadAccessAndSize(string path, string tooLargeMessage)
    {
        MediaFileAccessHost.Current.DemandReadable(path);
        if (new FileInfo(path).Length > MaximumProjectBytes)
            throw new InvalidDataException(tooLargeMessage);
    }

    /// <summary>每个来源最多记录的采样位置数；片段边界更多时均匀抽取。</summary>
    private const int MaximumCapturedAnchorsPerSource = 32;

    /// <summary>
    /// 为工程（或剪辑点文件）中的每个来源生成快照：以该来源的片段与队列项边界作为采样位置，
    /// 当前素材与队列中同一路径的项共用一份快照。
    /// </summary>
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

    /// <summary>以当前内容生成源文件快照：长度、按需选取的采样位置与前缀指纹。</summary>
    public static ProjectSource Snapshot(string path, IEnumerable<long>? anchors = null)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            throw new FileNotFoundException("Source file is missing.", path);
        var selectedAnchors = (anchors ?? [])
            .Where(offset => offset >= 0 && offset <= file.Length)
            .Distinct()
            .Order()
            .Take(2048)
            .ToList();
        return new ProjectSource
        {
            Path = file.FullName,
            Length = file.Length,
            AnchorOffsets = selectedAnchors,
            PrefixFingerprint = ComputeFingerprint(file.FullName, file.Length, selectedAnchors)
        };
    }

    public static void Validate(CutterProject project) => Validate(project, checkSourceFiles: true);

    public static void Validate(CutterProject project, bool checkSourceFiles)
    {
        if (project.PreviewSelection is { } selection &&
            (project.Source is null || selection.StreamIndex < 0))
            throw new InvalidDataException("The saved preview track is invalid.");
        if (project.Version is not (1 or 2 or 3 or 4 or 5 or 6))
            throw new InvalidDataException($"Unsupported project version: {project.Version}.");
        if (project.RemuxSettings is { IsValid: false } ||
            project.Queue?.Any(item => item?.FrameAccurate is { IsValid: false }) == true)
            throw new InvalidDataException("Invalid media export settings.");
        if (project.Clips is null || project.Queue is null ||
            project.Clips.Count > MaximumItems || project.Queue.Count > MaximumItems)
            throw new InvalidDataException("The project contains an invalid item list.");
        if (project.Clips.Count > 0 && project.Source is null)
            throw new InvalidDataException("The project has clips without a source file.");
        if (project.Source is null && project.Queue.Count == 0)
            throw new InvalidDataException("The project is empty.");
        if (project.SelectedClipIndex < -1 || project.SelectedClipIndex >= project.Clips.Count)
            throw new InvalidDataException("The selected clip index is invalid.");
        if (!IsFiniteNonnegative(project.CurrentTime) ||
            !IsFiniteNonnegative(project.TimelineZoomLevel) || project.TimelineZoomLevel > 1 ||
            !IsFiniteNonnegative(project.TimelineViewStart))
            throw new InvalidDataException("The saved timeline state is invalid.");

        var validatedSources = new HashSet<(string Path, long Length, string Fingerprint, string Anchors)>();
        if (project.Source is not null)
        {
            ValidateSourceOnce(project.Source, validatedSources, checkSourceFiles);
        }

        foreach (var clip in project.Clips)
            ValidateClip(clip, project.Source!.Length, project.RemuxSettings is not null, checkSourceFiles);

        var paths = new HashSet<string>(MediaFileUtil.PathComparer);
        foreach (var item in project.Queue)
        {
            if (item is null || item.Source is null || !ClipLabels.IsValid(item.Name, item.Notes, item.Color) ||
                item.ClipIndex < 1 || item.GeneratedFileName is null || item.GeneratedFileName.Length > 255 ||
                item.ProgramId is < 1 or > 65535 || item.RemuxSettings is { IsValid: false } ||
                item.RemuxSettings is not null && item.ProgramId is not null ||
                !IsValidSignature(item.StartSignature) || !IsValidSignature(item.EndSignature))
                throw new InvalidDataException("A queued export is invalid.");
            ValidateSourceOnce(item.Source, validatedSources, checkSourceFiles);
            if (!(item.EndPosition == -1 && item.EndTime == -1
                    ? IsFiniteNonnegative(item.StartTime) && item.StartPosition >= 0 &&
                      item.StartPosition <= item.Source.Length
                    : ValidRange(item.StartTime, item.EndTime,
                        item.StartPosition, item.EndPosition, item.Source.Length, item.RemuxSettings is not null)) ||
                !IsValidProjectPath(item.OutputFilePath, checkSourceFiles) ||
                MediaFileUtil.PathsEqual(item.OutputFilePath, item.Source.Path) ||
                project.Source is not null && MediaFileUtil.PathsEqual(item.OutputFilePath, project.Source.Path) ||
                !paths.Add(MediaFileUtil.CanonicalPath(item.OutputFilePath)))
                throw new InvalidDataException("A queued export has invalid boundaries or output path.");
        }
        foreach (var item in project.Queue)
            if (paths.Contains(MediaFileUtil.CanonicalPath(item.Source.Path)))
                throw new InvalidDataException("An export target conflicts with a source file.");
    }

    /// <summary>
    /// 按 <paramref name="sourceLocations"/> 把工程中的源文件改到新位置，仍以保存的长度和指纹验证；
    /// 不在其他系统保存的导出记录作废，队列目标保留文件名并改到重定位后的源目录。
    /// </summary>
    public static void ResolveSourceLocations(CutterProject project,
        IReadOnlyDictionary<string, string>? sourceLocations)
    {
        var sources = project.Queue.Select(item => item.Source);
        if (project.Source is not null)
            sources = sources.Prepend(project.Source);
        foreach (var source in sources.Distinct())
        {
            var originalPath = source.Path;
            var replacement = sourceLocations?.FirstOrDefault(item => SavedPathsEqual(item.Key, originalPath)).Value;
            if (replacement is null)
            {
                if (!Path.IsPathFullyQualified(originalPath) || !File.Exists(originalPath))
                    throw new FileNotFoundException("A project source file is missing.", originalPath);
                continue;
            }
            if (!Path.IsPathFullyQualified(replacement))
                throw new InvalidDataException("The replacement source path is invalid.");

            // 只替换位置，仍以工程保存的长度和采样指纹验证；不能用新文件重新生成指纹。
            var candidate = new ProjectSource
            {
                Path = replacement, Length = source.Length,
                AnchorOffsets = source.AnchorOffsets, PrefixFingerprint = source.PrefixFingerprint
            };
            try
            {
                ValidateSourceContents(candidate);
            }
            catch (FileNotFoundException)
            {
                throw new FileNotFoundException("A project source file is missing.", originalPath);
            }
            catch (ProjectSourceChangedException)
            {
                throw new ProjectSourceChangedException(originalPath);
            }
            source.Path = Path.GetFullPath(replacement);
        }

        // 其他系统的导出记录不能当作本机已导出结果，队列则保留文件名，改到重定位后的源目录。
        foreach (var clip in project.Clips)
            if (clip.OutputFilePath is not null && !Path.IsPathFullyQualified(clip.OutputFilePath))
            {
                clip.OutputFilePath = null;
                clip.MergedOutput = null;
                clip.WasExported = false;
            }
        foreach (var item in project.Queue)
            if (!Path.IsPathFullyQualified(item.OutputFilePath))
                item.OutputFilePath = Path.Combine(Path.GetDirectoryName(item.Source.Path)!,
                    GetSourceFileName(item.OutputFilePath));
    }

    /// <summary>保存的路径（可能来自其他系统）中的文件名。</summary>
    public static string GetSourceFileName(string path) =>
        Path.GetFileName(IsWindowsPath(path) ? path.Replace('\\', '/') : path);

    private static bool SavedPathsEqual(string left, string right) =>
        IsWindowsPath(left) && IsWindowsPath(right)
            ? string.Equals(left.Replace('\\', '/'), right.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
            : MediaFileUtil.PathComparer.Equals(left, right);

    private static bool IsWindowsPath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/' ||
        path.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool IsValidProjectPath(string path, bool checkSourceFiles) =>
        Path.IsPathFullyQualified(path) || !checkSourceFiles &&
        (path.StartsWith("/", StringComparison.Ordinal) || IsWindowsPath(path));

    private static void ValidateSourceOnce(ProjectSource source,
        HashSet<(string Path, long Length, string Fingerprint, string Anchors)> validatedSources, bool checkSourceFiles)
    {
        ValidateSourceShape(source, checkSourceFiles);
        var key = (source.Path, source.Length, source.PrefixFingerprint,
            string.Join(',', source.AnchorOffsets));
        if (validatedSources.Add(key) && checkSourceFiles)
            ValidateSourceContents(source);
    }

    public static void ValidateClip(ProjectClip clip, long sourceLength, bool timeBased, bool checkSourceFiles)
    {
        if (clip is null || !ClipLabels.IsValid(clip.Name, clip.Notes, clip.Color) || !ValidRange(clip.StartTime, clip.EndTime,
                clip.StartPosition, clip.EndPosition, sourceLength, timeBased))
            throw new InvalidDataException("A saved clip has invalid labels or boundaries.");
        if (!IsValidSignature(clip.StartSignature) || !IsValidSignature(clip.EndSignature))
            throw new InvalidDataException("A saved clip has invalid labels or boundaries.");
        // 合并导出至少两个片段；删除模式导出可以只删除一个范围。
        if (clip.MergedOutput is { } merged && (merged.ClipCount < (merged.Removed ? 1 : 2) || merged.ClipCount > MaximumItems ||
            !Guid.TryParseExact(merged.GroupId, "N", out _) || clip.OutputFilePath is null))
            throw new InvalidDataException("Invalid merged export result.");
        if (clip.StartThumbnailJpeg?.Length > 512 * 1024 ||
            clip.EndThumbnailJpeg?.Length > 512 * 1024)
            throw new InvalidDataException("A saved clip thumbnail is too large.");
        if (clip.OutputFilePath is not null && !IsValidProjectPath(clip.OutputFilePath, checkSourceFiles))
            throw new InvalidDataException("A saved output path is invalid.");
    }

    public static void ValidateSourceShape(ProjectSource source, bool checkSourceFiles)
    {
        if (string.IsNullOrWhiteSpace(source.Path) || !IsValidProjectPath(source.Path, checkSourceFiles) ||
            source.Length < 0 || source.AnchorOffsets is null ||
            source.AnchorOffsets.Count > 2048 ||
            source.AnchorOffsets.Any(offset => offset < 0 || offset > source.Length) ||
            string.IsNullOrWhiteSpace(source.PrefixFingerprint))
            throw new InvalidDataException("A source file entry is invalid.");
    }

    /// <summary>源文件须存在、不短于保存的长度，且保存的前缀指纹一致；否则抛出相应异常。</summary>
    public static void ValidateSourceContents(ProjectSource source)
    {
        var file = new FileInfo(source.Path);
        if (!file.Exists)
            throw new FileNotFoundException("A project source file is missing.", source.Path);
        // A recording may still be growing. Its saved prefix must remain intact.
        if (file.Length < source.Length ||
            !string.Equals(ComputeFingerprint(source.Path, source.Length, source.AnchorOffsets),
                source.PrefixFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ProjectSourceChangedException(source.Path);
    }

    private static string ComputeFingerprint(string path, long prefixLength,
        IReadOnlyList<long> anchors)
    {
        using var stream = MediaFileUtil.OpenRead(path, 8192,
            FileOptions.RandomAccess, allowConcurrentWrite: true);
        if (stream.Length < prefixLength)
            throw new InvalidDataException($"A project source file has shrunk: {path}");
        return SourceFingerprint.Compute(stream, prefixLength, anchors);
    }

    private static bool ValidRange(double startTime, double endTime,
        long start, long end, long length, bool timeBased = false) =>
        IsFiniteNonnegative(startTime) && double.IsFinite(endTime) && endTime >= startTime &&
        start >= 0 && start <= length && (end == -1 || end >= 0 && (timeBased || end > start) && end <= length);

    private static bool IsValidSignature(string? text) => text is null || PacketEndSignature.TryParse(text, out _);

    private static bool IsFiniteNonnegative(double value) => double.IsFinite(value) && value >= 0;
}

/// <summary>工程中的源文件内容与保存的指纹不符（或比保存时短）。</summary>
public sealed class ProjectSourceChangedException(string sourcePath)
    : IOException($"A project source file has changed: {sourcePath}")
{
    public string SourcePath { get; } = sourcePath;
}

/// <summary>工程与剪辑点文件的序列化选项，与桌面端保存时相同：缩进输出，枚举写成字符串。</summary>
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(CutterProject))]
[JsonSerializable(typeof(ClipPointFile))]
internal partial class CutterJsonContext : JsonSerializerContext;
