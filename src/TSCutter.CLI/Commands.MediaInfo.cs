using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TSCutter.Core.TransportStream.Analysis;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    internal static async Task<int> MediaInfoAsync(CLIText text, string path, string? ffmpegRoot, JsonObject? json, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        await OpenSource(path).DisposeAsync();
        if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
            return unavailable;
        try
        {
            if (json is null)
            {
                var report = await Task.Run(() => MediaInfoBuilder.Build(path, token), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                WriteMediaInfoReport(report);
            }
            else
            {
                var report = await Task.Run(() => ReadMediaInfo(text, path, token), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                json["general"] = report.General;
                json["streams"] = report.Streams;
                json["programs"] = report.Programs;
            }
            return ExitCodes.Success;
        }
        catch (FFmpegException error)
        {
            token.ThrowIfCancellationRequested();
            CLIConsole.Error(text.String_Remux_InvalidMedia(error.Message));
            return ExitCodes.InvalidInput;
        }
    }

    /// <summary>着色时分节标题高亮、字段名变暗；不着色时原样输出。</summary>
    private static void WriteMediaInfoReport(string report)
    {
        if (!CLIStyle.Enabled(error: false))
        {
            Console.WriteLine(report);
            return;
        }
        foreach (var line in report.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'))
        {
            var separator = line.IndexOf(": ", StringComparison.Ordinal);
            Console.WriteLine(line.Length == 0 ? line
                : separator < 0 ? CLIStyle.Paint(line, Tone.Heading)
                : CLIStyle.Paint(line[..(separator + 1)], Tone.Muted) + line[(separator + 1)..]);
        }
    }

    private static JsonObject JsonStream(CLIText text, MediaMuxStream stream, int? source = null)
    {
        var row = new JsonObject
        {
            ["stream_index"] = stream.Index,
            ["pid"] = stream.Pid,
            ["type"] = StreamType(text, stream.Type).Key,
            ["codec"] = stream.Codec,
            ["language"] = JsonString(stream.Language),
            ["title"] = JsonString(stream.Title),
            ["default"] = (stream.Disposition & 1) != 0,
            ["selectable"] = stream.IsSelectable
        };
        if (source is { } index)
        {
            row["track"] = new JsonObject { ["source"] = index, ["stream_index"] = stream.Index };
            row["forced"] = (stream.Disposition & 64) != 0;
        }
        return row;
    }

    /// <summary>与文字报告读取同一份媒体信息；字段取值不随界面语言变化。</summary>
    private static (JsonObject General, JsonArray Streams, JsonArray Programs) ReadMediaInfo(
        CLIText text, string path, CancellationToken token)
    {
        var info = MediaInfoBuilder.Read(path, token);
        var general = info.General;
        var json = new JsonObject
        {
            ["complete_name"] = general.Path,
            ["format"] = general.Container,
            ["file_size"] = general.FileSize,
            ["transport_stream_id"] = general.TransportStreamId,
            ["network_names"] = JsonRows(general.NetworkNames, value => value),
            ["duration"] = general.Duration / 1_000_000.0,
            ["overall_bit_rate"] = general.OverallBitRate,
            ["frame_rate"] = general.FrameRate,
            ["encrypted"] = general.Encrypted
        };
        // 仅有节目表信息的轨道按 PID 列出；已探测的轨道沿用 FFmpeg 流索引。
        var streams = JsonRows(info.Streams.OrderBy(stream => stream.Index ?? stream.Id), stream => new JsonObject
        {
            ["stream_index"] = stream.Index,
            ["pid"] = stream.Pid,
            ["type"] = StreamType(text, stream.Type).Key,
            ["codec"] = stream.Codec,
            ["language"] = JsonString(stream.Language),
            ["title"] = JsonString(stream.Title),
            ["duration"] = stream.Duration is { } duration ? JsonSeconds(duration) : null,
            ["bit_rate"] = stream.BitRate,
            ["width"] = stream.Width,
            ["height"] = stream.Height,
            ["frame_rate"] = stream.FrameRate,
            ["sample_rate"] = stream.SampleRate,
            ["channels"] = stream.Channels,
            ["channel_layout"] = stream.ChannelLayout,
            ["objects"] = stream.Objects,
            ["programs"] = JsonNumbers(stream.Programs),
            ["stream_types"] = JsonNumbers(stream.StreamTypes),
            ["languages"] = JsonRows(stream.Languages, value => value),
            ["format_info"] = stream.FormatInfo,
            ["commercial_name"] = stream.CommercialName,
            ["profiles"] = JsonRows(stream.Profiles, value => value),
            ["codec_id"] = JsonString(stream.CodecId),
            ["hdr_format"] = stream.HdrFormat,
            ["display_aspect_ratio"] = stream.DisplayAspectRatio is { } aspect
                ? FormattableString.Invariant($"{aspect.Numerator}:{aspect.Denominator}") : null,
            ["color_space"] = stream.ColorSpace?.ToLowerInvariant(),
            ["chroma_subsampling"] = stream.ChromaSubsampling is "Unknown" ? null : stream.ChromaSubsampling,
            ["bit_depth"] = stream.BitDepth,
            ["scan_type"] = stream.Scan.ScanTypeKey,
            ["scan_store_method"] = stream.Scan.StoreMethodKey,
            ["scan_order"] = stream.Scan.ScanOrderKey,
            ["picture_structure"] = stream.Scan.PictureStructureKey,
            ["color_range"] = stream.ColorRange switch
            {
                null => null, AVColorRange.AVCOL_RANGE_JPEG => "full", _ => "limited"
            },
            ["color_primaries"] = EnumKey(stream.ColorPrimaries, "AVCOL_PRI_"),
            ["transfer_characteristics"] = EnumKey(stream.TransferCharacteristics, "AVCOL_TRC_"),
            ["matrix_coefficients"] = EnumKey(stream.MatrixCoefficients, "AVCOL_SPC_"),
            ["delay_relative_to_video"] = stream.DelayRelativeToVideo / 1000.0,
            ["stream_size"] = stream.StreamSize,
            ["metadata"] = new JsonObject(stream.Metadata.DistinctBy(entry => entry.Key)
                .Select(entry => KeyValuePair.Create(entry.Key, (JsonNode?)entry.Value))),
            ["encrypted"] = stream.Encrypted
        });
        var programs = JsonRows(info.Programs, program => new JsonObject
        {
            ["program"] = program.Number,
            ["pmt_pid"] = program.PmtPid,
            ["duration"] = program.Duration / 1_000_000.0,
            ["service_names"] = JsonRows(program.ServiceNames, value => value),
            ["service_providers"] = JsonRows(program.ServiceProviders, value => value),
            ["service_types"] = JsonNumbers(program.ServiceTypes),
            ["stream_indices"] = JsonNumbers(program.StreamIndices)
        });
        return (json, streams, programs);

        // 枚举名去掉前缀后转成小写，例如 AVCOL_PRI_BT2020 写成 bt2020。
        static string? EnumKey<T>(T? value, string prefix) where T : struct, Enum =>
            value?.ToString() is { } name && name.StartsWith(prefix, StringComparison.Ordinal)
                ? name[prefix.Length..].ToLowerInvariant() : null;
    }

    /// <summary>与 remux 使用同一来源及原始索引；这里只读取流摘要，不生成详细报告或做 HDR 包抽样。</summary>
    private static async Task<int> ProbeTracksAsync(CLIText text, string path, string? ffmpegRoot,
        JsonObject? json, bool optional, CancellationToken token, TsProbeEvidence? evidence = null)
    {
        // TS 没有 FFmpeg 时仍输出 TS 信息；明确指定了运行库目录时先说明该目录为何不可用。
        if (LoadFFmpeg(text, ffmpegRoot, reportFailure: !optional || ffmpegRoot is not null) is { } unavailable)
        {
            if (optional)
                CLIConsole.Warning(text.String_Probe_TracksUnavailable);
            return optional ? ExitCodes.Success : unavailable;
        }
        try
        {
            var service = new MediaMuxService();
            var source = evidence is null ? await service.ProbeAsync(path, token).ConfigureAwait(false)
                : await service.ProbeAsync(path, evidence, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var streams = evidence is { ScrambledPids.Count: > 0 }
                ? source.AllStreams.Where(stream => stream.Pid is { } pid && evidence.HasClearPesFor(pid) &&
                    stream.IsSelectable).ToArray() : source.AllStreams;
            if (evidence is { ScrambledPids.Count: > 0 })
                CLIConsole.Warning(text.String_Probe_ScrambledTracksUnavailable);
            if (json is not null)
            {
                json["input_format"] = source.Format;
                json["tracks"] = JsonRows(streams, stream => JsonStream(text, stream));
                return ExitCodes.Success;
            }
            WriteTextField(text.String_Remux_InputFormat, source.Format);
            WriteTextField(text.String_Remux_Tracks, Invariant(streams.Count));
            foreach (var stream in streams)
            {
                CLIConsole.Heading(text.String_Probe_StreamHeading(stream.Index));
                var (_, label) = StreamType(text, stream.Type);
                WriteTextField("  " + text.String_Probe_StreamType, label);
                WriteTextField("  " + text.String_Probe_Codec, stream.Codec);
                if (stream.Pid is { } pid)
                    WriteTextField("  " + text.String_Probe_Pid, Pid(pid));
                if (stream.Language.Length > 0)
                    WriteTextField("  " + text.String_Probe_Language, stream.Language.ReplaceLineEndings(" "));
                if (stream.Title.Length > 0)
                    WriteTextField("  " + text.String_Probe_Title, stream.Title.ReplaceLineEndings(" "));
                WriteTextField("  " + text.String_Probe_Default, YesNo(text, (stream.Disposition & 1) != 0));
                WriteTextField("  " + text.String_Probe_Selectable, YesNo(text, stream.IsSelectable));
            }
            return ExitCodes.Success;
        }
        catch (Exception error) when (error is FFmpegException or MediaReadTimeoutException or MediaMuxException)
        {
            token.ThrowIfCancellationRequested();
            if (optional)
                CLIConsole.Warning(text.String_Probe_TracksUnavailable);
            else
                CLIConsole.Error(text.String_Remux_InvalidMedia(error.Message));
            return optional ? ExitCodes.Success : error is MediaMuxException { Code: MediaMuxError.SourceChanged }
                ? ExitCodes.FileError : ExitCodes.InvalidInput;
        }
    }
}
