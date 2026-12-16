using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Editing;

namespace TSCutter.CLI;

/// <summary>export 写出时间线片段的方式。</summary>
internal enum TimelineExportMode
{
    /// <summary>片段合并为一个文件。</summary>
    Merge,

    /// <summary>每个片段各写一个文件。</summary>
    Separate,

    /// <summary>名称相同的片段合并为一个文件，没有名称的片段各写一个文件。</summary>
    ByName
}

/// <summary>
/// export 从时间线中选择的片段与写出方式。<see cref="Clips"/> 是从 1 起的序号或序号范围（如 "1,3-5"），
/// <see cref="Names"/> 是片段名称，选中两者之一匹配的片段。两者都为空时，合并为一个文件使用工程中选中的片段，
/// 写成多个文件使用全部片段，与桌面端的合并导出和分别导出相同。
/// </summary>
internal sealed record ExportClipSelection(IReadOnlyList<string> Clips, IReadOnlyList<string> Names, TimelineExportMode Mode)
{
    public static ExportClipSelection Default { get; } = new([], [], TimelineExportMode.Merge);
}

internal static partial class Commands
{
    /// <summary>解析片段序号：逗号分隔的序号或 "起-止" 范围，序号从 1 起，范围的终点不小于起点。</summary>
    internal static bool TryParseClipNumbers(string value, out List<(int First, int Last)> ranges)
    {
        ranges = [];
        foreach (var part in value.Split(','))
        {
            var item = part.Trim();
            var dash = item.IndexOf('-');
            var first = dash < 0 ? item : item[..dash].TrimEnd();
            var last = dash < 0 ? item : item[(dash + 1)..].TrimStart();
            if (!int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var from) ||
                !int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var to) || from < 1 || to < from)
                return false;
            ranges.Add((from, to));
        }
        return true;
    }

    /// <summary>片段名称去掉首尾空白，按名称选择和分组时使用。</summary>
    private static string ClipName(ProjectClip clip) => clip.Name?.Trim() ?? "";

    /// <summary>
    /// 按序号与名称选出时间线上的片段，保持工程中的顺序；都未指定时，合并导出使用工程中选中的片段，写成多个文件使用全部片段。
    /// 名称去掉首尾空白后逐字比较，一个名称选中所有同名的片段。
    /// </summary>
    private static ProjectClip[] SelectTimelineClips(CLIText text, CutterProject project, ExportClipSelection? selection)
    {
        if (project.Source is null)
            throw new ClipPlanException(text.String_Export_NoTimeline, ExitCodes.InvalidArguments);
        if (selection is null || selection.Clips.Count == 0 && selection.Names.Count == 0)
        {
            if (selection?.Mode is TimelineExportMode.Separate or TimelineExportMode.ByName)
                return project.Clips.Count > 0
                    ? [.. project.Clips]
                    : throw new ClipPlanException(text.String_Export_NoClips, ExitCodes.InvalidInput);
            var selected = project.Clips.Where(clip => clip.IsSelected).ToArray();
            return selected.Length > 0
                ? selected
                : throw new ClipPlanException(text.String_Export_NoSelection, ExitCodes.InvalidInput);
        }

        var chosen = new bool[project.Clips.Count];
        foreach (var value in selection.Clips)
        {
            if (!TryParseClipNumbers(value, out var ranges))
                throw new ClipPlanException(text.String_Export_InvalidClip(value), ExitCodes.InvalidArguments);
            foreach (var (first, last) in ranges)
            {
                if (last > chosen.Length)
                    throw new ClipPlanException(text.String_Export_ClipNotFound(last, chosen.Length), ExitCodes.InvalidArguments);
                for (var number = first; number <= last; number++)
                    chosen[number - 1] = true;
            }
        }
        foreach (var value in selection.Names)
        {
            var name = value.Trim();
            var found = false;
            for (var index = 0; index < chosen.Length; index++)
            {
                if (ClipName(project.Clips[index]) != name)
                    continue;
                chosen[index] = true;
                found = true;
            }
            if (found)
                continue;
            var names = project.Clips.Select(ClipName).Where(clipName => clipName.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            throw new ClipPlanException(names.Length > 0
                ? text.String_Export_ClipNameNotFound(name, string.Join(", ", names))
                : text.String_Export_ClipNameNotFoundNoNames(name), ExitCodes.InvalidArguments);
        }
        return project.Clips.Where((_, index) => chosen[index]).ToArray();
    }

    /// <summary>
    /// 按名称分组：同名的片段为一组，没有名称的片段各自成组；组内保持工程中的顺序，各组按第一个片段在素材中的位置排列。
    /// </summary>
    internal static List<ProjectClip[]> GroupClipsByName(IReadOnlyList<ProjectClip> clips)
    {
        var groups = new List<List<ProjectClip>>();
        var named = new Dictionary<string, List<ProjectClip>>(StringComparer.Ordinal);
        foreach (var clip in clips)
        {
            var name = ClipName(clip);
            if (name.Length == 0)
            {
                groups.Add([clip]);
                continue;
            }
            if (!named.TryGetValue(name, out var group))
            {
                named[name] = group = [];
                groups.Add(group);
            }
            group.Add(clip);
        }
        return groups.Select(group => group.ToArray()).OrderBy(group => group.Min(clip => clip.StartTime)).ToList();
    }

    /// <summary>
    /// 写出多个文件时使用的格式，与桌面端分别导出相同：封装导出的工程按保存的容器，TS 来源按来源的包格式，其他来源为 MKV。
    /// </summary>
    private static string TimelineContainer(CutterProject project, CancellationToken token)
    {
        if (project.RemuxSettings is { Container: var saved } &&
            (project.CutMode != ClipCutMode.FrameAccurate || saved is "mkv" or "mp4"))
            return saved;
        var layout = TsPacketLayout.Detect(project.Source!.Path, token);
        return layout.GetSupport() == TsPacketLayoutSupport.Supported ? layout.Extension : "mkv";
    }

    /// <summary>
    /// 每个片段（<see cref="TimelineExportMode.Separate"/>）或每个名称（<see cref="TimelineExportMode.ByName"/>）各写一个文件到
    /// <paramref name="outputDirectory"/>，只用于保留模式。按名称写出的文件以名称命名，其他文件按桌面端的默认规则
    /// （来源文件名加起止时间）命名；文件名重复时加序号，目标已存在时与其他导出一样须给 --overwrite。
    /// </summary>
    private static async Task<int> ExportTimelineFilesAsync(CLIText text, string projectPath, CutterProject project,
        string outputDirectory, ExportClipSelection selection, TsOutputProcessing processing, string? ffmpegRoot,
        JsonObject? json, CancellationToken token, bool overwrite, MissingTablesMode missingTables)
    {
        var clips = SelectTimelineClips(text, project, selection);
        if (project.ClipMode == ClipListMode.Remove)
            throw new ClipPlanException(text.String_Export_FilesNeedKeepMode, ExitCodes.InvalidArguments);
        outputDirectory = Path.GetFullPath(outputDirectory);
        if (!Directory.Exists(outputDirectory))
            throw new OutputDirectoryNotFoundException(outputDirectory);

        var inputPath = project.Source!.Path;
        var extension = TimelineContainer(project, token);
        var groups = selection.Mode == TimelineExportMode.ByName
            ? GroupClipsByName(clips)
            : clips.Select(clip => new[] { clip }).ToList();
        var reserved = new HashSet<string>(MediaFileUtil.PathComparer);
        var outputs = new List<TimelineOutput>();
        for (var index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            var first = group[0];
            var fileName = selection.Mode == TimelineExportMode.ByName && ClipName(first).Length > 0
                ? ClipOutputNaming.Generate("{name}", inputPath, ClipName(first), index + 1,
                    group.Min(clip => clip.StartTime), group.Max(clip => clip.EndTime), extension)
                : ClipOutputNaming.Generate(ClipOutputNaming.DefaultTemplate, inputPath, ClipName(first),
                    project.Clips.IndexOf(first) + 1, first.StartTime, first.EndTime, extension);
            outputs.Add(new TimelineOutput(ClipOutputNaming.UniquePath(outputDirectory, fileName, reserved, avoidExisting: false),
                group));
        }
        return await ExportTimelineAsync(text, projectPath, project, outputs, batch: true, processing, ffmpegRoot, json,
            token, overwrite, missingTables);
    }
}
