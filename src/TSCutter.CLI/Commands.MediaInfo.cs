using System;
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

    private static (JsonObject General, JsonArray Streams, JsonArray Programs) ReadMediaInfo(
        CLIText text, string path, CancellationToken token)
    {
        FormatContext input;
        try
        {
            input = MediaInputFile.Open(path, () => token.IsCancellationRequested);
        }
        catch (FFmpegException exception) when (exception.ErrorCode == NativeMethods.AVERROR_INVALIDDATA)
        {
            if (TsMediaInfoProbe.Read(path, token) is { IsEncrypted: true, Streams.Count: > 0 } encrypted)
                return ReadEncryptedMediaInfo(path, encrypted);
            throw;
        }
        using var context = input;
        var format = context.InputFormat?.Name;
        var ts = format == "mpegts" ? TsMediaInfoProbe.Read(path, token) : null;
        if (ts is { IsEncrypted: true, Streams.Count: > 0 })
            return ReadEncryptedMediaInfo(path, ts);

        context.LoadStreamInfo();
        var general = MediaInfoGeneral(path, format, ts, Microseconds(context.Duration), context.BitRate,
            FrameRate(context.Streams.FirstOrDefault().AvgFrameRate));
        var streams = JsonRows(context.Streams.Where(stream => stream.Codecpar is not null), stream =>
        {
            var parameters = stream.Codecpar!;
            var timeBase = stream.TimeBase;
            return new JsonObject
            {
                ["stream_index"] = stream.Index,
                ["pid"] = format == "mpegts" && stream.Id >= 0 ? stream.Id : (int?)null,
                ["type"] = StreamType(text, parameters.CodecType).Key,
                ["codec"] = parameters.CodecId == AVCodecID.AV_CODEC_ID_NONE && !parameters.IsAv3a ? null : parameters.CodecName,
                ["language"] = Metadata(stream.Metadata, "language"),
                ["title"] = Metadata(stream.Metadata, "title"),
                ["duration"] = stream.Duration >= 0 && timeBase.den > 0
                    ? JsonSeconds(stream.Duration * (double)timeBase.num / timeBase.den) : null,
                ["bit_rate"] = parameters.BitRate > 0 ? parameters.BitRate : (long?)null,
                ["width"] = parameters.Width > 0 ? parameters.Width : (int?)null,
                ["height"] = parameters.Height > 0 ? parameters.Height : (int?)null,
                ["frame_rate"] = FrameRate(stream.AvgFrameRate),
                ["sample_rate"] = parameters.SampleRate > 0 ? parameters.SampleRate : (int?)null,
                ["channels"] = parameters.ChLayout.nb_channels > 0 ? parameters.ChLayout.nb_channels : (int?)null,
                ["encrypted"] = false
            };
        });
        var programs = JsonRows(context.Programs, program =>
        {
            TsMediaInfoProbe.ProgramInfo? info = null;
            ts?.Programs.TryGetValue(program.Id, out info);
            return new JsonObject
            {
                ["program"] = program.Id,
                ["pmt_pid"] = format == "mpegts" && program.PmtPid >= 0 ? program.PmtPid : (int?)null,
                ["duration"] = program.EndTime > program.StartTime && program.StartTime != long.MinValue
                    ? Microseconds(program.EndTime - program.StartTime) : null,
                ["service_names"] = Names(info?.Names, Metadata(program.Metadata, "service_name")),
                ["service_providers"] = Names(info?.Providers, Metadata(program.Metadata, "service_provider")),
                ["service_types"] = JsonNumbers(info is null ? [] : info.ServiceTypes.Select(value => (int)value).Order()),
                ["stream_indices"] = JsonNumbers(context.Streams.Where(stream => program.ContainsStream(stream.Index))
                    .Select(stream => stream.Index))
            };
        });
        return (general, streams, programs);

        static string? Metadata(NativeMetadata metadata, string name) =>
            metadata.TryGetValue(name, out var value) ? JsonString(value) : null;
        static JsonArray Names(System.Collections.Generic.IReadOnlyCollection<string>? names, string? fallback) =>
            JsonRows(names is { Count: > 0 } ? names : fallback is null ? [] : [fallback], value => value);
        static double? Microseconds(long timestamp) => timestamp >= 0 ? timestamp / 1_000_000.0 : null;
        static double? FrameRate(AVRational rate) => rate.num > 0 && rate.den > 0 ? (double)rate.num / rate.den : null;
    }

    private static (JsonObject General, JsonArray Streams, JsonArray Programs) ReadEncryptedMediaInfo(string path, TsMediaInfoProbe ts)
    {
        var streams = JsonRows(ts.Streams.OrderBy(entry => entry.Key), entry => new JsonObject
        {
            ["stream_index"] = null,
            ["pid"] = entry.Key,
            ["type"] = entry.Value.ResolvedTypes.Any(TsStreamTypes.IsVideo) ? "video" :
                entry.Value.ResolvedTypes.Any(type => TsStreamTypes.IsAudio(type)) ? "audio" : "data",
            ["stream_types"] = JsonNumbers(entry.Value.Types.Order().Select(value => (int)value)),
            ["languages"] = JsonRows(entry.Value.Languages, value => value),
            ["programs"] = JsonNumbers(entry.Value.Programs.Order()),
            ["encrypted"] = ts.ScrambledPids.Contains(entry.Key)
        });
        var programs = JsonRows(ts.Programs.Where(entry => entry.Value.PmtPid >= 0).OrderBy(entry => entry.Key),
            entry => new JsonObject
            {
                ["program"] = entry.Key,
                ["pmt_pid"] = entry.Value.PmtPid,
                ["duration"] = null,
                ["service_names"] = JsonRows(entry.Value.Names, value => value),
                ["service_providers"] = JsonRows(entry.Value.Providers, value => value),
                ["service_types"] = JsonNumbers(entry.Value.ServiceTypes.Order().Select(value => (int)value)),
                ["stream_indices"] = new JsonArray()
            });
        return (MediaInfoGeneral(path, "mpegts", ts, null, 0, null), streams, programs);
    }

    private static JsonObject MediaInfoGeneral(string path, string? format, TsMediaInfoProbe? ts,
        double? duration, long bitRate, double? frameRate) => new()
    {
        ["complete_name"] = path,
        ["format"] = format,
        ["file_size"] = new FileInfo(path).Length,
        ["transport_stream_id"] = ts?.TransportStreamId,
        ["network_names"] = JsonRows(ts?.NetworkNames ?? [], value => value),
        ["duration"] = duration,
        ["overall_bit_rate"] = bitRate > 0 ? bitRate : (long?)null,
        ["frame_rate"] = frameRate,
        ["encrypted"] = ts?.IsEncrypted ?? false
    };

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
