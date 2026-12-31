using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Discs;
using TSCutter.Core.IO;
using TSCutter.Core.Media;

namespace TSCutter.Core.Editing;

/// <summary>
/// 工程（.tscut）与剪辑点文件（.tscutpoints）的读取、校验与源文件定位，桌面端与命令行共用。
/// 支持工程版本 1–10。按保存的长度和采样指纹校验源文件，允许录制中的文件继续增长。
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
                var nearby = FindNearby(folder, sourcePath, missing is ProjectDiscFolderMissingException);
                if (nearby is null || locations.ContainsKey(sourcePath))
                    throw;
                locations[sourcePath] = nearby;
            }
        }
    }

    /// <summary><paramref name="folder"/> 中与保存的来源同名的文件（或光盘文件夹）；没有或就是原位置时返回 null。</summary>
    public static string? FindNearby(string folder, string sourcePath, bool isDiscFolder)
    {
        // 光驱根目录没有名称，不能把工程所在的文件夹当作光盘。
        if (GetSourceFileName(sourcePath) is not { Length: > 0 } name)
            return null;
        var nearby = Path.Combine(folder, name);
        return (isDiscFolder ? Directory.Exists(nearby) : File.Exists(nearby)) && !MediaFileUtil.PathsEqual(nearby, sourcePath)
            ? nearby : null;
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
        if (file.Source.Disc is not null)
            throw new InvalidDataException("Clip point files do not support disc sources.");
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

    /// <summary>当前素材、导出队列与片段拼接的所有来源，包含重复项。</summary>
    public static IEnumerable<ProjectSource> EnumerateSources(CutterProject project)
    {
        if (project.Source is not null)
            yield return project.Source;
        foreach (var item in project.Queue)
            yield return item.Source;
        if (project.Joiner is { } joiner)
            foreach (var item in joiner.Entries)
                yield return item.Source;
    }

    /// <summary>每个来源最多记录的采样位置数；片段边界更多时均匀抽取。</summary>
    private const int MaximumCapturedAnchorsPerSource = 32;

    /// <summary>
    /// 为工程（或剪辑点文件）中的每个来源生成快照：以该来源的片段与队列项边界作为采样位置，
    /// 当前素材与队列中同一路径的项共用一份快照。光盘来源按路径计算一次指纹，各来源保留自己的标题。
    /// </summary>
    public static void PopulateSources(CutterProject project)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var discs = new Dictionary<(string Path, DiscKind Kind), ProjectSource>();
        foreach (var source in EnumerateSources(project).Where(source => source.Disc is not null))
        {
            var disc = source.Disc!;
            var path = Path.GetFullPath(source.Path);
            if (!discs.TryGetValue((path, disc.Kind), out var snapshot))
                discs[(path, disc.Kind)] = snapshot = SnapshotDisc(path, disc.Kind);
            source.Path = snapshot.Path;
            source.Length = snapshot.Length;
            source.PrefixFingerprint = snapshot.PrefixFingerprint;
            source.AnchorOffsets = [];
            disc.IsFolder = Directory.Exists(path);
        }

        var currentPath = project.Source is null or { Disc: not null } ? null : Path.GetFullPath(project.Source.Path);
        var queue = project.Queue.Where(item => item.Source.Disc is null).ToLookup(item => Path.GetFullPath(item.Source.Path), comparer);
        var joiner = (project.Joiner?.Entries ?? []).ToLookup(item => Path.GetFullPath(item.Source.Path), comparer);
        var paths = queue.Select(group => group.Key).Concat(joiner.Select(group => group.Key));
        if (currentPath is not null)
            paths = paths.Prepend(currentPath);

        foreach (var path in paths.Distinct(comparer))
        {
            var boundaries = queue[path].SelectMany(item => new[] { item.StartPosition, item.EndPosition })
                .Concat(queue[path].SelectMany(item => item.Merge?.Ranges ?? [])
                    .Concat(joiner[path].SelectMany(item => item.Ranges))
                    .SelectMany(range => new[] { range.Start.Position, range.End?.Position ?? -1 }));
            if (comparer.Equals(path, currentPath))
                boundaries = boundaries.Concat(project.Clips.SelectMany(clip =>
                    new[] { clip.StartPosition, clip.EndPosition }));
            var anchors = boundaries.Where(offset => offset >= 0).Distinct().Order().ToArray();
            if (anchors.Length > MaximumCapturedAnchorsPerSource)
                anchors = Enumerable.Range(0, MaximumCapturedAnchorsPerSource)
                    .Select(index => anchors[(int)((long)index * (anchors.Length - 1) /
                                                   (MaximumCapturedAnchorsPerSource - 1))]).ToArray();
            var source = Snapshot(path, anchors);
            if (comparer.Equals(path, currentPath))
                project.Source = source;
            foreach (var item in queue[path])
                item.Source = source;
            foreach (var item in joiner[path])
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

    private static ProjectSource SnapshotDisc(string path, DiscKind kind)
    {
        if (!Directory.Exists(path))
            return Snapshot(path);
        var (length, fingerprint) = DiscFingerprint.Compute(path, kind);
        return new ProjectSource { Path = path, Length = length, PrefixFingerprint = fingerprint };
    }

    /// <summary>工程是否有 DVD 或蓝光来源，须使用版本 9。</summary>
    public static bool HasDiscSources(CutterProject project) =>
        project.Source?.Disc is not null || project.Queue?.Any(item => item?.Source?.Disc is not null) == true;

    /// <summary>导出队列中是否有合并为一个文件的项，须使用版本 10。</summary>
    public static bool HasMergedQueueItems(CutterProject project) => project.Queue?.Any(item => item?.Merge is not null) == true;

    /// <summary>
    /// 工程是否保存了旧版程序不能写出的输出，须使用版本 8：MOV、M4V 或 WebM，以及 MP4、MKV 等来源的 TS。
    /// 队列中的帧精确任务不记录来源格式，写 TS 时不能区分来源，不作判断。
    /// </summary>
    public static bool RequiresContainerVersion(CutterProject project) =>
        RequiresContainerVersion(project.RemuxSettings?.Container) ||
        project.Queue?.Any(item => RequiresContainerVersion(item?.RemuxSettings?.Container) ||
                                   RemuxContainers.NeedsMatchingSource(item?.FrameAccurate?.Container)) == true;

    /// <summary>TP、TRP 来源选择输出 .ts 文件。</summary>
    private static bool UsesTsExtension(CutterProject project) => project.TsExportContainer == "ts" &&
        RemuxContainers.FileExtension("ts", project.Source?.Path) != "ts";

    private static bool RequiresContainerVersion(string? container) =>
        container == "ts" || RemuxContainers.NeedsMatchingSource(container);

    public static void Validate(CutterProject project) => Validate(project, checkSourceFiles: true);

    public static void Validate(CutterProject project, bool checkSourceFiles)
    {
        if (project.PreviewSelection is { } selection &&
            (project.Source is null || selection.StreamIndex < 0))
            throw new InvalidDataException("The saved preview track is invalid.");
        if (project.Version is < 1 or > 10)
            throw new InvalidDataException($"Unsupported project version: {project.Version}.");
        if (project.Version < 9 && HasDiscSources(project))
            throw new InvalidDataException("Disc sources require project version 9.");
        if (project.Version < 10 && HasMergedQueueItems(project))
            throw new InvalidDataException("Merged items in the export queue require project version 10.");
        // 光盘标题按时间剪辑，没有封装设置就无法导出。
        if (project.Source?.Disc is not null && (project.TsExportContainer is not null ||
                project.RemuxSettings is null && project.Clips is { Count: > 0 }))
            throw new InvalidDataException("Invalid media export settings.");
        if (project.Joiner is not null && project.Version < 7)
            throw new InvalidDataException("Joiner entries require project version 7.");
        if (project.Version < 8 && (project.TsExportContainer is not null ||
                project.Queue?.Any(item => item?.TsExportContainer is not null) == true))
            throw new InvalidDataException("Changing the container of a TS source requires project version 8.");
        if (project.Version < 8 && RequiresContainerVersion(project))
            throw new InvalidDataException("MOV, M4V and WebM output, and TS output from other formats, requires project version 8.");
        if (!TsExportContainers.IsValid(project.TsExportContainer) && !UsesTsExtension(project) || !AudioTrackLanguages.IsValid(project.TsAudioLanguages) ||
            project.TsExportContainer is not null && project.RemuxSettings is not null)
            throw new InvalidDataException("Invalid media export settings.");
        if (project.RemuxSettings is { IsValid: false } ||
            project.Queue?.Any(item => item?.FrameAccurate is { IsValid: false }) == true)
            throw new InvalidDataException("Invalid media export settings.");
        if (project.Clips is null || project.Queue is null ||
            project.Clips.Count > MaximumItems || project.Queue.Count > MaximumItems)
            throw new InvalidDataException("The project contains an invalid item list.");
        if (project.Clips.Count > 0 && project.Source is null)
            throw new InvalidDataException("The project has clips without a source file.");
        // 只有片段拼接的工程在清空条目后仍可保存，因此要区分没有条目和未设置片段拼接。
        if (project.Source is null && project.Queue.Count == 0 && project.Joiner is null)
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
            ValidateClip(clip, MaximumPosition(project.Source!), project.RemuxSettings is not null, checkSourceFiles);

        var paths = new HashSet<string>(MediaFileUtil.PathComparer);
        foreach (var item in project.Queue)
        {
            if (item is null || item.Source is null || !ClipLabels.IsValid(item.Name, item.Notes, item.Color) ||
                item.ClipIndex < 1 || item.GeneratedFileName is null || item.GeneratedFileName.Length > 255 ||
                item.ProgramId is < 1 or > 65535 || item.RemuxSettings is { IsValid: false } ||
                item.RemuxSettings is not null && (item.ProgramId is not null || item.TsExportContainer is not null) ||
                item.Source.Disc is not null && (item.TsExportContainer is not null ||
                    item.RemuxSettings is null && item.FrameAccurate is null) ||
                !TsExportContainers.IsValid(item.TsExportContainer) || !AudioTrackLanguages.IsValid(item.AudioLanguages) ||
                !IsValidSignature(item.StartSignature) || !IsValidSignature(item.EndSignature) ||
                item.Merge is not null && !ValidMerge(item))
                throw new InvalidDataException("A queued export is invalid.");
            ValidateSourceOnce(item.Source, validatedSources, checkSourceFiles);
            var maximumPosition = MaximumPosition(item.Source);
            if (!(item.EndPosition == -1 && item.EndTime == -1
                    ? IsFiniteNonnegative(item.StartTime) && item.StartPosition >= 0 &&
                      item.StartPosition <= maximumPosition
                    : ValidRange(item.StartTime, item.EndTime,
                        item.StartPosition, item.EndPosition, maximumPosition,
                        item.RemuxSettings is not null || item.Source.Disc is not null || item.Merge is not null)) ||
                !IsValidProjectPath(item.OutputFilePath, checkSourceFiles) ||
                !paths.Add(MediaFileUtil.CanonicalPath(item.OutputFilePath)))
                throw new InvalidDataException("A queued export has invalid boundaries or output path.");
        }

        if (project.Joiner is { } joiner)
        {
            if (!Enum.IsDefined(joiner.CutMode) || joiner.PreferredContainer is not (null or "MP4" or "MKV") ||
                joiner.Entries is null || joiner.Entries.Count > MaximumItems)
                throw new InvalidDataException("The saved joiner entries are invalid.");
            foreach (var item in joiner.Entries)
            {
                if (item?.Source is null or { Disc: not null } || item.Ranges is not { Count: > 0 and <= MaximumItems } ||
                    !ValidJoinerTracks(item))
                    throw new InvalidDataException("A joiner entry is invalid.");
                ValidateSourceOnce(item.Source, validatedSources, checkSourceFiles);
                foreach (var range in item.Ranges)
                {
                    if (!ValidBoundary(range.Start, item.Source.Length) ||
                        range.End is { } end && (!ValidBoundary(end, item.Source.Length) || end.Time < range.Start.Time))
                        throw new InvalidDataException("A joiner entry has invalid boundaries.");
                }
            }
        }

        if (paths.Count > 0 && EnumerateSources(project).Any(source => paths.Contains(MediaFileUtil.CanonicalPath(source.Path))))
            throw new InvalidDataException("An export target conflicts with a source file.");
    }

    // 光盘片段的位置是标题内的字节位置，播放列表重复引用同一文件时可以超过光盘本身的大小。
    private static long MaximumPosition(ProjectSource source) => source.Disc is null ? source.Length : long.MaxValue;

    // 按时间标记的切点可能没有 PTS（long.MinValue）或包位置（-1）；画面显示顺序也可能与文件中的包顺序不同。
    private static bool ValidBoundary(KeptBoundary boundary, long length) =>
        IsFiniteNonnegative(boundary.Time) && boundary.Time <= TimeSpan.MaxValue.TotalSeconds / 4 &&
        boundary.Position >= -1 && boundary.Position <= length && IsValidSignature(boundary.Signature);

    // TS 关键帧剪辑按字节位置导出，每段都要有位置，并记录接缝处衔接时间戳的轨道；其他剪辑方式按时间或画面定位。
    private static bool ValidMerge(ProjectQueueItem item)
    {
        var merge = item.Merge!;
        var maximumPosition = MaximumPosition(item.Source);
        var byPosition = item.RemuxSettings is null && item.FrameAccurate is null;
        if (merge.Ranges is not { Count: > 0 and <= MaximumItems } ||
            byPosition && (merge.VideoPid is not (> 0 and < 0x1FFF) || merge.AudioPids is null) ||
            merge.AudioPids is { } pids && (pids.Count > MaximumItems || pids.Any(pid => pid is <= 0 or >= 0x1FFF)))
            return false;
        return merge.Ranges.All(range => ValidBoundary(range.Start, maximumPosition) &&
            (range.End is not { } end || ValidBoundary(end, maximumPosition) && end.Time > range.Start.Time) &&
            (!byPosition || range.Start.Position >= 0 && (range.End is not { } last || last.Position > range.Start.Position)));
    }

    private static bool ValidJoinerTracks(ProjectJoinerItem item)
    {
        if (item.ProgramId is < 1 or > 65535 || item.VideoStreamIndex is < 0 || item.VideoPid is <= 0 or >= 0x1FFF ||
            item.PreviewSelection is { StreamIndex: < 0 } or { ProgramId: < 1 or > 65535 })
            return false;
        if (item.StreamIndices is { } indices && (indices.Count > MaximumItems || indices.Any(index => index < 0) ||
            new HashSet<int>(indices).Count != indices.Count))
            return false;
        if (item.ExcludedStreamPids is { } pids && (pids.Count > MaximumItems ||
            pids.Any(pid => pid is <= 0 or >= 0x1FFF || pid == item.VideoPid) || new HashSet<int>(pids).Count != pids.Count))
            return false;
        if (item.TrackPairs is { } pairs && (pairs.Count > MaximumItems || pairs.Any(pair => pair.Output < 0 || pair.Source < 0) ||
            pairs.DistinctBy(pair => pair.Output).Count() != pairs.Count || pairs.DistinctBy(pair => pair.Source).Count() != pairs.Count))
            return false;
        return true;
    }

    /// <summary>
    /// 按 <paramref name="sourceLocations"/> 把工程中的源文件改到新位置，仍以保存的长度和指纹验证；
    /// 不在其他系统保存的导出记录作废，队列目标保留文件名并改到重定位后的源目录。
    /// </summary>
    public static void ResolveSourceLocations(CutterProject project,
        IReadOnlyDictionary<string, string>? sourceLocations)
    {
        var validatedSources = new HashSet<(string Path, long Length, string Fingerprint, string Anchors)>();
        foreach (var source in EnumerateSources(project).Distinct())
        {
            var originalPath = source.Path;
            var replacement = sourceLocations?.FirstOrDefault(item => SavedPathsEqual(item.Key, originalPath)).Value;
            if (replacement is null)
            {
                if (!Path.IsPathFullyQualified(originalPath) || !SourceExists(source, originalPath))
                    throw MissingSource(source, originalPath);
                continue;
            }
            if (!Path.IsPathFullyQualified(replacement))
                throw new InvalidDataException("The replacement source path is invalid.");

            // 只替换位置，仍以工程保存的长度和采样指纹验证；不能用新文件重新生成指纹。
            var candidate = new ProjectSource
            {
                Path = replacement, Length = source.Length,
                AnchorOffsets = source.AnchorOffsets, PrefixFingerprint = source.PrefixFingerprint, Disc = source.Disc
            };
            try
            {
                ValidateSourceOnce(candidate, validatedSources, checkSourceFiles: true);
            }
            catch (FileNotFoundException)
            {
                throw MissingSource(source, originalPath);
            }
            catch (ProjectSourceChangedException)
            {
                throw new ProjectSourceChangedException(originalPath, source.Disc is { IsFolder: true });
            }
            source.Path = Path.GetFullPath(replacement);
        }
        project.AttachDiscs();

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
                item.OutputFilePath = Path.Combine(Path.GetDirectoryName(item.Source.Path) ?? item.Source.Path,
                    GetSourceFileName(item.OutputFilePath));
    }

    /// <summary>来源在 <paramref name="path"/> 是否存在：光盘文件夹查找文件夹，其他来源查找文件。</summary>
    public static bool SourceExists(ProjectSource source, string path) =>
        source.Disc is { IsFolder: true } ? Directory.Exists(path) : File.Exists(path);

    private static FileNotFoundException MissingSource(ProjectSource source, string path) =>
        source.Disc is { IsFolder: true }
            ? new ProjectDiscFolderMissingException(path)
            : new FileNotFoundException("A project source file is missing.", path);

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
            string.IsNullOrWhiteSpace(source.PrefixFingerprint) ||
            source.Disc is { } disc && (!disc.IsValid || source.AnchorOffsets.Count > 0))
            throw new InvalidDataException("A source file entry is invalid.");
    }

    /// <summary>
    /// 源文件须存在、不短于保存的长度，且保存的前缀指纹一致；光盘内容不会增长，长度须相同。不符时抛出相应异常。
    /// </summary>
    public static void ValidateSourceContents(ProjectSource source)
    {
        if (source.Disc is { IsFolder: true } disc)
        {
            ValidateDiscFolder(source, disc.Kind);
            return;
        }
        var file = new FileInfo(source.Path);
        if (!file.Exists)
            throw new FileNotFoundException("A project source file is missing.", source.Path);
        // A recording may still be growing. Its saved prefix must remain intact.
        if (file.Length < source.Length || source.Disc is not null && file.Length != source.Length ||
            !string.Equals(ComputeFingerprint(source.Path, source.Length, source.AnchorOffsets),
                source.PrefixFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ProjectSourceChangedException(source.Path);
    }

    private static void ValidateDiscFolder(ProjectSource source, DiscKind kind)
    {
        if (!Directory.Exists(source.Path))
            throw new ProjectDiscFolderMissingException(source.Path);
        (long Length, string Fingerprint) current;
        try
        {
            current = DiscFingerprint.Compute(source.Path, kind);
        }
        catch (DirectoryNotFoundException)
        {
            throw new ProjectSourceChangedException(source.Path, isDiscFolder: true);
        }
        if (current.Length != source.Length ||
            !string.Equals(current.Fingerprint, source.PrefixFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ProjectSourceChangedException(source.Path, isDiscFolder: true);
    }

    private static string ComputeFingerprint(string path, long prefixLength,
        IReadOnlyList<long> anchors)
    {
        using var stream = MediaFileUtil.OpenRead(path, 8192,
            FileOptions.RandomAccess);
        if (stream.Length < prefixLength)
            throw new InvalidDataException($"A project source file has shrunk: {path}");
        return SourceFingerprint.Compute(stream, prefixLength, anchors);
    }

    private static bool ValidRange(double startTime, double endTime,
        long start, long end, long length, bool timeBased = false) =>
        IsFiniteNonnegative(startTime) && double.IsFinite(endTime) && endTime >= startTime &&
        start >= 0 && start <= length && (end == -1 || end >= 0 && (timeBased || end > start) && end <= length);

    // DVD 智能剪辑的切点可以是关键帧之间的画面，签名后带有偏移。
    private static bool IsValidSignature(string? text) => text is null || DvdFrameAnchor.TryParse(text, out _);

    private static bool IsFiniteNonnegative(double value) => double.IsFinite(value) && value >= 0;
}

/// <summary>工程中的源文件内容与保存的指纹不符（或比保存时短）。</summary>
public sealed class ProjectSourceChangedException(string sourcePath, bool isDiscFolder = false)
    : IOException($"A project source file has changed: {sourcePath}")
{
    public string SourcePath { get; } = sourcePath;
    /// <summary>来源是光盘文件夹，重新定位时须选择文件夹。</summary>
    public bool IsDiscFolder { get; } = isDiscFolder;
}

/// <summary>工程中的光盘文件夹不在原位置；重新定位时须选择文件夹。</summary>
public sealed class ProjectDiscFolderMissingException(string sourcePath)
    : FileNotFoundException("A project source folder is missing.", sourcePath);

/// <summary>工程与剪辑点文件的序列化选项，与桌面端保存时相同：缩进输出，枚举写成字符串。</summary>
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(CutterProject))]
[JsonSerializable(typeof(ClipPointFile))]
internal partial class CutterJsonContext : JsonSerializerContext;
