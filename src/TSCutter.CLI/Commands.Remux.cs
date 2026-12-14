using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.IO;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    /// <summary>
    /// 从一个或多个来源（-i 的顺序即来源编号）按映射混流，或在没有输出时查看来源与映射，不写任何文件。
    /// 映射与逐轨设置在查看和写出时完全相同：没有 --track 时单来源沿用默认选轨，多来源只列出可选轨道、写出前须明确映射。
    /// 写出使用桌面端混流引擎，复制所选轨道，并可转换目标容器要求转码的文字字幕；结果先写到输出目录中的临时文件，
    /// 完成后发布为输出。输出不能与任一输入相同；<paramref name="overwrite"/> 为 true 时替换已有文件，否则目标已存在即失败。
    /// FFmpeg 只在这里按需加载：<paramref name="ffmpegRoot"/> 非空时只使用该目录。
    /// </summary>
    internal static async Task<int> RemuxAsync(CLIText text, IReadOnlyList<string> inputs, string? outputPath, string? ffmpegRoot,
        bool convertSubtitles, RemuxSelection selection, JsonObject? json, CancellationToken token, bool overwrite = false)
    {
        var status = new ProgressLine(text);
        var paths = inputs.Select(Path.GetFullPath).ToArray();
        for (var index = 1; index < paths.Length; index++)
        {
            if (paths.Take(index).Any(previous => MediaFileUtil.PathsEqual(previous, paths[index])))
            {
                CLIConsole.Error(text.String_Remux_DuplicateInput(paths[index]));
                return ExitCodes.InvalidArguments;
            }
        }
        string? extension = null;
        if (outputPath is not null)
        {
            outputPath = Path.GetFullPath(outputPath);
            extension = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
            if (!MediaMuxService.Containers.Contains(extension))
            {
                CLIConsole.Error(text.String_Remux_UnsupportedContainer(Path.GetExtension(outputPath),
                    string.Join(", ", MediaMuxService.Containers)));
                return ExitCodes.InvalidArguments;
            }
            // 所有输入都纳入输出冲突检查，包括没有选中轨道的来源：先检查与输入相同，再检查输出是否已存在，
            // 这样输出与任一输入同名时都报告“须是不同的文件”。
            if (RejectOutput(text, outputPath, paths, overwrite) is { } rejected)
                return rejected;
        }
        // 输入不存在或不可读时与其他命令给出相同的文件错误。
        foreach (var path in paths)
            await OpenSource(path).DisposeAsync();

        if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
            return unavailable;

        // 每个来源只探测一次，查看、映射与写出都使用这份结果。
        var service = new MediaMuxService(OutputAccess(overwrite));
        var sources = new List<MediaMuxSource>(paths.Length);
        foreach (var path in paths)
        {
            try
            {
                sources.Add(await service.ProbeAsync(path, token));
            }
            catch (FFmpegException exception) when (!token.IsCancellationRequested)
            {
                CLIConsole.Error(text.String_Remux_InvalidSourceMedia(sources.Count, path, exception.Message));
                return ExitCodes.InvalidInput;
            }
            catch (MediaReadTimeoutException)
            {
                CLIConsole.Error(text.String_Remux_InvalidSourceMedia(sources.Count, path, text.String_Remux_ProbeTimeout));
                return ExitCodes.InvalidInput;
            }
        }

        IReadOnlyList<MediaMuxTrack>? tracks;
        if (selection.Tracks is { } ids)
        {
            try
            {
                tracks = MediaMuxDefaults.Select(ids.Select(id => (sources[id.Source], id.Index)).ToArray());
            }
            catch (MediaMuxSelectionException failure)
            {
                CLIConsole.Error(failure.Code == MediaMuxSelectionError.DuplicateIndex
                    ? text.String_Remux_DuplicateTrack(ids[failure.Position].Text)
                    : text.String_Remux_UnavailableTrack(ids[failure.Position].Text));
                return ExitCodes.InvalidArguments;
            }
        }
        else
            tracks = sources.Count == 1 ? MediaMuxDefaults.WholeFile(sources[0]) : null;
        if (selection.Settings.Count > 0)
        {
            if (ApplyTrackSettings(text, sources, tracks!, selection.Settings, out var error) is not { } adjusted)
            {
                CLIConsole.Error(error!);
                return ExitCodes.InvalidArguments;
            }
            tracks = adjusted;
        }

        // 没有输出：列出来源与轨道；给了 --track 或逐轨设置时另列映射。不判断目标容器的兼容性。
        if (outputPath is null)
        {
            WriteRemuxSources(text, sources, json);
            if (selection.Tracks is not null || selection.Settings.Count > 0)
                WriteRemuxMapping(text, sources, tracks!, json);
            return ExitCodes.Success;
        }
        if (tracks is null)
        {
            CLIConsole.Error(text.String_Remux_MappingRequired);
            return ExitCodes.InvalidArguments;
        }
        if (!tracks.Any(track => track.Stream.IsTimed))
        {
            CLIConsole.Error(text.String_Remux_NoTracks);
            return ExitCodes.InvalidInput;
        }
        var request = new MediaMuxRequest(outputPath, extension!, tracks, CopyOnly: !convertSubtitles);
        // 只检查选中的轨道：不支持的组合（如图形字幕）在写出前拒绝。
        var unsupported = tracks.Where(track => !track.Stream.CanMuxTo(request.Container, request.CopyOnly))
            .Select(track => TrackLabel(sources, track)).ToArray();
        if (unsupported.Length > 0)
        {
            CLIConsole.Error(text.String_Remux_UnsupportedTracks(extension!, string.Join(", ", unsupported)));
            return ExitCodes.InvalidInput;
        }

        IProgress<MediaMuxProgress>? progress = status.Enabled
            ? new ImmediateProgress<MediaMuxProgress>(value => status.Report("remux", text.String_Remux_Progress, value.Percent))
            : null;
        MediaMuxResult result;
        try
        {
            result = await service.ExportAsync(request, progress, token);
        }
        catch (Exception exception) when (DescribeRemuxFailure(text, extension!, exception) is { } failure)
        {
            status.End();
            CLIConsole.Error(failure.Message);
            return failure.ExitCode;
        }
        catch
        {
            status.End();
            throw;
        }
        status.End();

        if (json is not null)
        {
            json["source_count"] = sources.Count;
            json["input_format"] = JsonRows(sources, source => source.Format);
            json["container"] = extension;
            json["tracks"] = tracks.Count;
            json["output_bytes"] = new FileInfo(outputPath).Length;
            json["av3a_configuration_recovered"] = result.Av3aConfigurationRecovered;
            json["output"] = outputPath;
            return ExitCodes.Success;
        }

        WriteTextField(text.String_Remux_Sources, Invariant(sources.Count));
        WriteTextField(text.String_Remux_InputFormat, string.Join(' ', sources.Select(source => source.Format)));
        WriteTextField(text.String_Remux_Container, extension!);
        WriteTextField(text.String_Remux_Tracks, Invariant(tracks.Count));
        WriteTextField(text.String_Merge_OutputBytes, Invariant(new FileInfo(outputPath).Length));
        // 只在确实补全了 AV3A 配置时说明；JSON 始终带这个字段。
        if (result.Av3aConfigurationRecovered)
            WriteTextField(text.String_Remux_Av3aRecovered, YesNo(text, true));
        WriteTextField(text.String_Merge_Output, outputPath);
        return ExitCodes.Success;
    }

    /// <summary>轨道在命令行上的标识（来源编号:流索引）与编码，用于诊断。</summary>
    private static string TrackLabel(IReadOnlyList<MediaMuxSource> sources, MediaMuxTrack track) =>
        $"{new TrackId(IndexOf(sources, track.Source), track.Stream.Index).Text} {track.Stream.Codec}";

    private static int IndexOf(IReadOnlyList<MediaMuxSource> sources, MediaMuxSource source)
    {
        for (var index = 0; index < sources.Count; index++)
        {
            if (ReferenceEquals(sources[index], source))
                return index;
        }
        return -1;
    }

    /// <summary>
    /// 把逐轨设置套到映射上，使用与桌面端混流窗口共用的 <see cref="MediaMuxTrackSettings"/>：语言已在解析时规范化，
    /// 标题去掉首尾空白，时间偏移只用于有时间的轨道（附件和封面不能偏移）；把某条轨道设为默认时，同类型的其他轨道不再默认，
    /// 同类型只能有一条轨道明确设为默认。设置须针对映射中的轨道；来源中不存在或不能选择的轨道按不可用报告。
    /// </summary>
    private static IReadOnlyList<MediaMuxTrack>? ApplyTrackSettings(CLIText text, IReadOnlyList<MediaMuxSource> sources,
        IReadOnlyList<MediaMuxTrack>? tracks, IReadOnlyList<TrackSetting> settings, out string? error)
    {
        error = null;
        var result = (tracks ?? []).ToList();
        var explicitDefaults = new List<(MediaMuxStream Stream, TrackSetting Setting)>();
        foreach (var setting in settings)
        {
            var position = result.FindIndex(track => IndexOf(sources, track.Source) == setting.Track.Source &&
                                                     track.Stream.Index == setting.Track.Index);
            if (position < 0)
            {
                var exists = setting.Track.Source < sources.Count && sources[setting.Track.Source].AllStreams
                    .Any(stream => stream.Index == setting.Track.Index && stream.IsSelectable);
                error = exists ? text.String_Remux_SettingUnselected(setting.Option, setting.Track.Text)
                    : text.String_Remux_UnavailableTrack(setting.Track.Text);
                return null;
            }
            var track = result[position];
            switch (setting.Property)
            {
                case TrackProperty.Language:
                    result[position] = track with { Language = setting.Value };
                    break;
                case TrackProperty.Title:
                    result[position] = track with { Title = MediaMuxTrackSettings.NormalizeTitle(setting.Value) };
                    break;
                case TrackProperty.Delay:
                    var delay = decimal.Parse(setting.Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture);
                    if (!MediaMuxTrackSettings.CanOffset(track.Stream, delay))
                    {
                        error = text.String_Remux_DelayNotTimed(setting.Option, setting.Track.Text);
                        return null;
                    }
                    result[position] = track with { OffsetMilliseconds = delay };
                    break;
                case TrackProperty.Forced:
                    result[position] = track with { Forced = setting.Value == "yes" };
                    break;
                default:
                    if (setting.Value == "yes")
                    {
                        if (explicitDefaults.FirstOrDefault(item => MediaMuxTrackSettings.SharesDefault(item.Stream, track.Stream))
                            is { Setting: { } earlier })
                        {
                            error = text.String_Remux_DefaultConflict(earlier.Track.Text, setting.Track.Text);
                            return null;
                        }
                        explicitDefaults.Add((track.Stream, setting));
                    }
                    result[position] = track with { Default = setting.Value == "yes" };
                    break;
            }
        }
        // 明确设为默认的轨道之外，同类型的轨道不再默认。
        foreach (var (stream, chosen) in explicitDefaults)
        {
            for (var position = 0; position < result.Count; position++)
            {
                var track = result[position];
                if (MediaMuxTrackSettings.SharesDefault(track.Stream, stream) && track.Default &&
                    !(IndexOf(sources, track.Source) == chosen.Track.Source && track.Stream.Index == chosen.Track.Index))
                    result[position] = track with { Default = false };
            }
        }
        return result;
    }

    /// <summary>
    /// 列出来源与每个来源的全部轨道：轨道标识（来源编号:流索引，可直接用于 --track）、原始 FFmpeg 流索引、TS PID、
    /// 类型、编码、语言、标题、默认与强制标记，以及能否选择。
    /// </summary>
    private static void WriteRemuxSources(CLIText text, IReadOnlyList<MediaMuxSource> sources, JsonObject? json)
    {
        if (json is not null)
        {
            json["sources"] = JsonRows(sources.Select((source, index) => (source, index)), entry => new JsonObject
            {
                ["source"] = entry.index,
                ["path"] = entry.source.Path,
                ["input_format"] = entry.source.Format,
                ["tracks"] = JsonRows(entry.source.AllStreams, stream => JsonStream(text, stream, entry.index))
            });
            return;
        }

        WriteTextField(text.String_Remux_Sources, Invariant(sources.Count));
        for (var number = 0; number < sources.Count; number++)
        {
            var source = sources[number];
            CLIConsole.Heading(text.String_Remux_SourceHeading(number));
            WriteTextField("  " + text.String_Remux_Path, source.Path);
            WriteTextField("  " + text.String_Remux_InputFormat, source.Format);
            WriteTextField("  " + text.String_Remux_Tracks, Invariant(source.AllStreams.Count));
            foreach (var stream in source.AllStreams)
            {
                var id = new TrackId(number, stream.Index).Text;
                CLIConsole.Heading(text.String_Remux_TrackHeading(id));
                WriteTextField("  " + text.String_Remux_StreamIndex, Invariant(stream.Index));
                if (stream.Pid is { } pid)
                    WriteTextField("  " + text.String_Probe_Pid, Pid(pid));
                var (_, label) = StreamType(text, stream.Type);
                WriteTextField("  " + text.String_Probe_StreamType, label);
                WriteTextField("  " + text.String_Probe_Codec, stream.Codec);
                if (stream.Language.Length > 0)
                    WriteTextField("  " + text.String_Probe_Language, stream.Language.ReplaceLineEndings(" "));
                if (stream.Title.Length > 0)
                    WriteTextField("  " + text.String_Probe_Title, stream.Title.ReplaceLineEndings(" "));
                WriteTextField("  " + text.String_Probe_Default, YesNo(text, (stream.Disposition & 1) != 0));
                WriteTextField("  " + text.String_Remux_Forced, YesNo(text, (stream.Disposition & 64) != 0));
                WriteTextField("  " + text.String_Probe_Selectable, YesNo(text, stream.IsSelectable));
            }
        }
    }

    /// <summary>列出映射：按输出顺序的轨道及生效的语言、标题、时间偏移、默认与强制标记。</summary>
    private static void WriteRemuxMapping(CLIText text, IReadOnlyList<MediaMuxSource> sources, IReadOnlyList<MediaMuxTrack> tracks,
        JsonObject? json)
    {
        if (json is not null)
        {
            json["mapping"] = JsonRows(tracks.Select((track, index) => (track, index)), entry => new JsonObject
            {
                ["output_track"] = entry.index,
                ["track"] = new JsonObject
                {
                    ["source"] = IndexOf(sources, entry.track.Source),
                    ["stream_index"] = entry.track.Stream.Index
                },
                ["type"] = StreamType(text, entry.track.Stream.Type).Item1,
                ["codec"] = entry.track.Stream.Codec,
                ["language"] = JsonString(entry.track.Language),
                ["title"] = JsonString(entry.track.Title),
                ["delay_seconds"] = entry.track.OffsetMilliseconds / 1000m,
                ["default"] = entry.track.Default,
                ["forced"] = entry.track.Forced
            });
            return;
        }

        WriteTextField(text.String_Remux_Mapping, Invariant(tracks.Count));
        for (var number = 0; number < tracks.Count; number++)
        {
            var track = tracks[number];
            CLIConsole.Heading(text.String_Remux_OutputTrackHeading(number));
            WriteTextField("  " + text.String_Remux_TrackId,
                new TrackId(IndexOf(sources, track.Source), track.Stream.Index).Text);
            var (_, label) = StreamType(text, track.Stream.Type);
            WriteTextField("  " + text.String_Probe_StreamType, label);
            WriteTextField("  " + text.String_Probe_Codec, track.Stream.Codec);
            WriteTextField("  " + text.String_Probe_Language, track.Language.Length > 0 ? track.Language : "-");
            WriteTextField("  " + text.String_Probe_Title,
                track.Title.Length > 0 ? track.Title.ReplaceLineEndings(" ") : "-");
            WriteTextField("  " + text.String_Remux_DelayMs,
                track.OffsetMilliseconds.ToString("0.###", CultureInfo.InvariantCulture));
            WriteTextField("  " + text.String_Probe_Default, YesNo(text, track.Default));
            WriteTextField("  " + text.String_Remux_Forced, YesNo(text, track.Forced));
        }
    }

    /// <summary>轨道类型的标识与本地化名称，与 probe 的类型列相同。</summary>
    private static (string Key, string Label) StreamType(CLIText text, AVMediaType type) => type switch
    {
        AVMediaType.AVMEDIA_TYPE_VIDEO => ("video", text.String_Probe_TypeVideo),
        AVMediaType.AVMEDIA_TYPE_AUDIO => ("audio", text.String_Probe_TypeAudio),
        AVMediaType.AVMEDIA_TYPE_SUBTITLE => ("subtitle", text.String_Probe_TypeSubtitle),
        AVMediaType.AVMEDIA_TYPE_ATTACHMENT => ("attachment", text.String_Probe_TypeAttachment),
        _ => ("data", text.String_Probe_TypeData)
    };

    /// <summary>加载 FFmpeg；不可用时输出本地化诊断并返回退出码。</summary>
    private static int? LoadFFmpeg(CLIText text, string? ffmpegRoot, bool reportFailure = true)
    {
        FFmpegNativeBootstrapper.Configure(ffmpegRoot is null ? null : Path.GetFullPath(ffmpegRoot), exclusive: ffmpegRoot is not null);
        try
        {
            FFmpegNativeBootstrapper.Initialize();
        }
        catch (FFmpegRuntimeException)
        {
        }
        if (FFmpegNativeBootstrapper.Failure is not { } failure)
        {
            // 标准错误只输出本地化诊断：FFmpeg 的告警不再打印，错误日志随失败说明给出。
            FFmpegLogCapture.EchoToConsole = false;
            NativeMethods.av_log_set_level(-8);
            return null;
        }
        if (!reportFailure)
            return ExitCodes.FFmpegRuntimeError;
        var required = string.Join(", ", FFmpegNativeBootstrapper.RequiredLibraryFileNames);
        var directory = failure.Directory ?? (ffmpegRoot is null ? null : Path.GetFullPath(ffmpegRoot));
        CLIConsole.Error(failure.Problem switch
        {
            FFmpegRuntimeProblem.NotIncluded => text.String_FFmpeg_NotIncluded,
            FFmpegRuntimeProblem.MissingLibraries => text.String_FFmpeg_MissingLibraries(directory ?? "-",
                string.Join(", ", MissingLibraries(directory))),
            FFmpegRuntimeProblem.IncompatibleArchitecture => text.String_FFmpeg_IncompatibleArchitecture(directory ?? "-",
                RuntimeInformation.RuntimeIdentifier),
            FFmpegRuntimeProblem.IncompatibleVersion => text.String_FFmpeg_IncompatibleVersion(directory ?? "-"),
            FFmpegRuntimeProblem.LoadFailed => text.String_FFmpeg_LoadFailed(directory ?? "-",
                failure.InnerException?.Message ?? failure.Message),
            _ when directory is not null => text.String_FFmpeg_NotFoundIn(directory, required),
            _ => text.String_FFmpeg_NotFound(required)
        });
        return ExitCodes.FFmpegRuntimeError;

        static IEnumerable<string> MissingLibraries(string? directory) => directory is null
            ? FFmpegNativeBootstrapper.RequiredLibraryFileNames
            : FFmpegNativeBootstrapper.RequiredLibraryFileNames.Where(name => !File.Exists(Path.Combine(directory, name)));
    }

    private static (string Message, int ExitCode)? DescribeRemuxFailure(CLIText text, string container, Exception exception) =>
        exception switch
    {
        MediaOutputConflictException conflict => (ConflictMessage(text, conflict.Path, conflict.SameAsSource), ExitCodes.FileError),
        MediaMuxException mux => (mux.Code switch
        {
            MediaMuxError.SameFile => text.String_Common_SameFile,
            MediaMuxError.SourceChanged => text.String_Remux_SourceChanged,
            MediaMuxError.UnsupportedTrack => text.String_Remux_UnsupportedTracks(container, mux.Message),
            MediaMuxError.MissingTimestamp => text.String_Remux_MissingTimestamp(mux.Message),
            MediaMuxError.NonMonotonicTimestamp => text.String_Remux_NonMonotonicTimestamp(mux.Message),
            MediaMuxError.NoPackets => text.String_Remux_NoTracks,
            _ => text.String_Remux_InvalidMedia(mux.Message)
        }, mux.Code is MediaMuxError.SameFile or MediaMuxError.SourceChanged ? ExitCodes.FileError : ExitCodes.InvalidInput),
        MediaMuxFailureException failure => (text.String_Remux_FFmpegFailure(failure.Operation switch
        {
            MediaMuxOperation.OpenInput => text.String_Remux_Operation_OpenInput,
            MediaMuxOperation.PrepareTracks => text.String_Remux_Operation_PrepareTracks,
            MediaMuxOperation.CreateOutput => text.String_Remux_Operation_CreateOutput,
            MediaMuxOperation.WriteHeader => text.String_Remux_Operation_WriteHeader,
            MediaMuxOperation.WritePackets => text.String_Remux_Operation_WritePackets,
            MediaMuxOperation.ConvertSubtitle => text.String_Remux_Operation_ConvertSubtitle,
            _ => text.String_Remux_Operation_FinalizeOutput
        }, failure.Track.Length == 0 ? "-" : failure.Track,
            failure.Diagnostic.Length == 0 ? failure.Message : failure.Diagnostic.ReplaceLineEndings(" ").Trim()),
            ExitCodes.InvalidInput),
        _ => null
    };
}
