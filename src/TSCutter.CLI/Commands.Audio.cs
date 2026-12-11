using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Media.DolbyE;
using TSCutter.FFmpeg.Muxing;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

/// <summary>多轨合并的一种映射：依次为前置（L/R）、中置与低音（C/LFE）、环绕（Ls/Rs）的来源 PID，以及是否左右互换。</summary>
internal sealed class MergeMapping(IReadOnlyList<(int Pid, bool Swap)> slots)
{
    public IReadOnlyList<(int Pid, bool Swap)> Slots { get; } = slots;

    public IReadOnlyList<int> Pids => Slots.Select(slot => slot.Pid).ToArray();

    /// <summary>与 --merge-stereo 相同的写法：PID 后加 s 表示左右互换。</summary>
    public string Text => string.Join(',', Slots.Select(slot =>
        string.Create(CultureInfo.InvariantCulture, $"0x{slot.Pid:X4}{(slot.Swap ? "s" : "")}")));

    public bool Matches(MergeMapping other) => Slots.SequenceEqual(other.Slots);
}

/// <summary>cut 的 --merge-stereo：<see cref="Mapping"/> 为 null 表示按分析建议（auto）；<see cref="Unverified"/> 表示分析不能确认时也合并。</summary>
/// <summary>
/// cut 的多轨合并请求：映射（null 表示 auto）、是否按 --merge-unverified 合并，以及 --merge-output 给出的输出
/// （为空时用默认的一路 5.1 AC3）与 --merge-keep（同时保留三条来源音轨）。
/// </summary>
internal sealed record MergeRequest(MergeMapping? Mapping, bool Unverified, IReadOnlyList<AudioOutputSpec> Outputs, bool Keep);

/// <summary>
/// 一个节目的合并分析结论。Suggested 为分析推出了唯一的映射；Ambiguous 为多于三条候选时有多种组合都能推出映射；
/// None 为没有一种组合能推出映射；TooMany 为候选太多、没有逐个组合检查。其余与桌面端的分析结论相同。
/// </summary>
internal enum MergeStatus
{
    Suggested,
    Ambiguous,
    None,
    NotSurround,
    ToneOnly,
    Undetermined,
    TooMany
}

/// <summary>一个节目的合并分析：候选音轨的声道特征、检查的三条音轨（逐个组合时为 null）、结论与建议的映射。</summary>
internal sealed record MergeProgramAnalysis(ChannelMergeProgramInfo Program, IReadOnlyList<ChannelMergeTrackLevel> Levels,
    IReadOnlyList<int>? Checked, MergeStatus Status, IReadOnlyList<MergeMapping> Suggestions);

/// <summary>一条音轨的探测结果：电平、杜比 E 信息，以及作为合并候选时的声道特征。</summary>
internal sealed record AudioTrackReport(int StreamIndex, int? Pid, IReadOnlyList<int> Programs, string Codec, int Channels,
    string Language, AudioTrackLevel Level, DolbyETrackInfo? DolbyE, ChannelMergeTrackLevel? Merge);

internal static partial class Commands
{
    // 多于这么多条候选时不逐个组合检查（组合数随候选数的立方增长）。
    private const int MaximumMergeCandidates = 12;

    /// <summary>
    /// 探测音轨，不写任何文件：在全片均匀抽样检测静音，识别 302M 中的杜比 E 及其声道组，
    /// 并分析每个节目中能否把三条立体声音轨合并为 5.1。结果只用于判断，转码或合并由 cut 的参数明确指定。
    /// </summary>
    internal static async Task<int> AudioAsync(CLIText text, string path, MergeMapping? merge, string? ffmpegRoot, JsonObject? json,
        CancellationToken token)
    {
        path = Path.GetFullPath(path);
        await using var source = OpenSource(path);
        if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
            return unavailable;
        try
        {
            var (format, tracks, merges) = await Task.Run(() => AnalyzeAudio(text, path, source, merge, token), token)
                .ConfigureAwait(false);
            WriteAudioReport(text, format, tracks, merges, json);
            return ExitCodes.Success;
        }
        catch (ClipPlanException plan)
        {
            CLIConsole.Error(plan.Message);
            return plan.ExitCode;
        }
        catch (Exception error) when (error is FFmpegException or MediaReadTimeoutException)
        {
            token.ThrowIfCancellationRequested();
            CLIConsole.Error(text.String_Remux_InvalidMedia(error.Message));
            return ExitCodes.InvalidInput;
        }
    }

    private static (string Format, IReadOnlyList<AudioTrackReport> Tracks, IReadOnlyList<MergeProgramAnalysis> Merges)
        AnalyzeAudio(CLIText text, string path, Stream source, MergeMapping? merge, CancellationToken token)
    {
        var layout = TsScramblingDetector.ProbeLayout(source, token);
        var offset = layout.IsSupported ? layout.PacketOffset : -1;
        using var input = OpenMedia(path, offset, token);
        var audio = input.Streams.Where(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO).ToArray();
        var dolbyE = DolbyEProbe.Probe(input, path, offset, token);
        var programs = merge is null ? ChannelMergeProbe.Probe(input) : [MergeProgram(text, input, merge, null)];

        var status = new ProgressLine(text);
        try
        {
            var phases = 1 + programs.Count;
            IProgress<double>? Phase(int phase) => status.Enabled
                ? new ImmediateProgress<double>(value => status.Report("audio_analysis", text.String_Audio_Progress, (phase + value) * 100 / phases))
                : null;
            var levels = SilentTrackDetector.Analyze(path, null, offset, audio.Select(stream => stream.Index).ToArray(),
                Phase(0), token);
            var merges = programs.Select((program, index) =>
                AnalyzeMerge(path, offset, program, merge?.Pids, Phase(1 + index), token)).ToArray();

            var tracks = audio.Select(stream =>
            {
                var parameters = stream.Codecpar!;
                stream.Metadata.TryGetValue("language", out var language);
                int? pid = offset >= 0 && stream.Id is > 0 and < 0x1FFF ? stream.Id : null;
                var level = levels.FirstOrDefault(item => item.StreamIndex == stream.Index);
                var mergeLevel = pid is { } id
                    ? merges.SelectMany(item => item.Levels).FirstOrDefault(item => item.Pid == id)
                    : null;
                return new AudioTrackReport(stream.Index, pid,
                    input.Programs.Where(program => program.ContainsStream(stream.Index)).Select(program => program.Id).ToArray(),
                    parameters.CodecName.ToUpperInvariant(), parameters.ChLayout.nb_channels, language ?? "", level,
                    pid is { } dolbyPid && dolbyE.TryGetValue(dolbyPid, out var info) ? info : null, mergeLevel);
            }).ToArray();
            return (input.InputFormat?.Name ?? "", tracks, merges);
        }
        finally
        {
            status.End();
        }
    }

    private static MediaInputFile OpenMedia(string path, long tsSyncOffset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        MediaInputFile? input = null;
        try
        {
            input = MediaInputFile.Open(path, () => token.IsCancellationRequested, tsSyncOffset);
            token.ThrowIfCancellationRequested();
            input.LoadStreamInfo();
            token.ThrowIfCancellationRequested();
            return input;
        }
        catch (Exception error)
        {
            input?.Dispose();
            if (error is FFmpegException)
                token.ThrowIfCancellationRequested();
            throw;
        }
    }

    /// <summary>
    /// 给定的三条音轨所在的节目：须是同一节目中可以合并的立体声音轨（相同采样率的 MPEG 音频、AAC、AC-3 或 E-AC-3），
    /// 指定 <paramref name="programId"/> 时须属于该节目。
    /// </summary>
    private static ChannelMergeProgramInfo MergeProgram(CLIText text, FormatContext input, MergeMapping mapping, int? programId) =>
        ChannelMergeProbe.FindProgram(input, mapping.Pids, programId)
        ?? throw new ClipPlanException(text.String_Audio_MergeNotCandidates(mapping.Text), ExitCodes.InvalidInput);

    /// <summary>
    /// 分析一个节目的合并候选：抽样统计各候选音轨的声道特征，再得出结论。给定三条音轨（<paramref name="requested"/>）
    /// 或恰好三条候选时只看这三条；多于三条时逐个组合检查，只有一种组合能推出映射才算有建议。
    /// </summary>
    private static MergeProgramAnalysis AnalyzeMerge(string path, long tsSyncOffset, ChannelMergeProgramInfo program,
        IReadOnlyList<int>? requested, IProgress<double>? progress, CancellationToken token)
    {
        var pids = program.Tracks.Select(track => track.Pid).ToArray();
        var first = requested ?? pids.Take(ChannelMergeSettings.SlotCount).ToArray();
        var levels = ChannelMergeAnalyzer.Analyze(path, null, tsSyncOffset, pids, first, progress, token).Tracks;
        if (requested is not null || pids.Length == ChannelMergeSettings.SlotCount)
        {
            var conclusion = ChannelMergeAnalyzer.Conclude(levels, first);
            return new MergeProgramAnalysis(program, levels, first, conclusion.Verdict switch
            {
                ChannelMergeVerdict.Suggested => MergeStatus.Suggested,
                ChannelMergeVerdict.NotSurround => MergeStatus.NotSurround,
                ChannelMergeVerdict.ToneOnly => MergeStatus.ToneOnly,
                _ => MergeStatus.Undetermined
            }, conclusion.Suggestion is { } suggestion ? [new MergeMapping(suggestion)] : []);
        }
        if (pids.Length > MaximumMergeCandidates)
            return new MergeProgramAnalysis(program, levels, null, MergeStatus.TooMany, []);
        var found = new List<MergeMapping>();
        for (var a = 0; a < pids.Length; a++)
        for (var b = a + 1; b < pids.Length; b++)
        for (var c = b + 1; c < pids.Length; c++)
            if (ChannelMergeAnalyzer.Conclude(levels, [pids[a], pids[b], pids[c]]).Suggestion is { } suggestion)
                found.Add(new MergeMapping(suggestion));
        return new MergeProgramAnalysis(program, levels, null,
            found.Count switch { 1 => MergeStatus.Suggested, 0 => MergeStatus.None, _ => MergeStatus.Ambiguous }, found);
    }

    private static string MergeStatusKey(MergeStatus status) => status switch
    {
        MergeStatus.Suggested => "suggested",
        MergeStatus.Ambiguous => "ambiguous",
        MergeStatus.None => "none",
        MergeStatus.NotSurround => "not-surround",
        MergeStatus.ToneOnly => "tone-only",
        MergeStatus.Undetermined => "undetermined",
        _ => "too-many"
    };

    private static string MergeStatusText(CLIText text, MergeStatus status) => status switch
    {
        MergeStatus.Suggested => text.String_Audio_Verdict_Suggested,
        MergeStatus.Ambiguous => text.String_Audio_Verdict_Ambiguous,
        MergeStatus.None => text.String_Audio_Verdict_None,
        MergeStatus.NotSurround => text.String_Audio_Verdict_NotSurround,
        MergeStatus.ToneOnly => text.String_Audio_Verdict_ToneOnly,
        MergeStatus.Undetermined => text.String_Audio_Verdict_Undetermined,
        _ => text.String_Audio_Verdict_TooMany(MaximumMergeCandidates)
    };

    /// <summary>建议的映射（--merge-stereo 的写法），没有时为“-”。</summary>
    private static string SuggestionList(MergeProgramAnalysis analysis) => analysis.Suggestions.Count == 0
        ? "-"
        : string.Join(' ', analysis.Suggestions.Select(mapping => mapping.Text));

    private static string PeakDb(double peak) =>
        peak > 0 ? (20 * Math.Log10(peak)).ToString("F1", CultureInfo.InvariantCulture) : "-";

    /// <summary>默认输出的简述：编码、声道布局、码率与语言，例如“AC3 5.1 448 kbps eng”。</summary>
    private static string OutputText(AudioOutput output, string layout) => string.Join(' ', new[]
    {
        output.Codec.ToString().ToUpperInvariant(), layout,
        AudioOutputCodecInfo.IsLossless(output.Codec) ? "" : string.Create(CultureInfo.InvariantCulture, $"{output.BitrateKbps} kbps"),
        output.Language
    }.Where(part => part.Length > 0));

    private static void WriteAudioReport(CLIText text, string format, IReadOnlyList<AudioTrackReport> tracks,
        IReadOnlyList<MergeProgramAnalysis> merges, JsonObject? json)
    {
        if (json is not null)
        {
            json["input_format"] = format;
            json["tracks"] = JsonRows(tracks, JsonAudioTrack);
            json["merge_programs"] = JsonRows(merges, merge => new JsonObject
            {
                ["merge_program"] = merge.Program.ProgramId,
                ["candidates"] = JsonNumbers(merge.Program.Tracks.Select(track => track.Pid)),
                ["checked"] = merge.Checked is { } pids ? JsonNumbers(pids) : null,
                ["verdict"] = MergeStatusKey(merge.Status),
                ["suggestion"] = JsonRows(merge.Suggestions, JsonMergeMapping)
            });
            return;
        }

        // JSON 保留解复用器名称，文本与 probe 一样显示容器名。
        WriteTextField(text.String_Remux_InputFormat, MediaMuxService.FormatLabel(format));
        WriteTextField(text.String_Remux_Tracks, Invariant(tracks.Count));
        foreach (var track in tracks)
        {
            CLIConsole.Heading(text.String_Probe_StreamHeading(track.StreamIndex));
            if (track.Pid is { } pid)
                WriteTextField("  " + text.String_Probe_Pid, Pid(pid));
            if (track.Programs.Count > 0)
                WriteTextField("  " + text.String_Audio_Programs,
                    string.Join(' ', track.Programs.Select(program => Invariant(program))));
            WriteTextField("  " + text.String_Probe_Codec, track.Codec);
            WriteTextField("  " + text.String_Audio_Channels, Invariant(track.Channels));
            if (track.Language.Length > 0)
                WriteTextField("  " + text.String_Probe_Language, track.Language.ReplaceLineEndings(" "));
            var (_, levelText) = !track.Level.Decodable ? ("unknown", text.String_Audio_LevelUnknown)
                : track.Level.Silent ? ("silent", text.String_Audio_LevelSilent) : ("sound", text.String_Audio_LevelSound);
            WriteTextField("  " + text.String_Audio_Level, levelText);
            WriteTextField("  " + text.String_Audio_PeakDb, track.Level.Decodable ? PeakDb(track.Level.Peak) : "-");
            WriteTextField("  " + text.String_Audio_DolbyE, YesNo(text, track.DolbyE is not null));
            if (track.DolbyE is { } dolbyE)
            {
                WriteTextField("  " + text.String_Audio_DolbyEConfig,
                    DolbyEConfiguration.Name(dolbyE.Header.ProgramConfig));
                var defaults = AudioRebuildDefaults.DolbyE(dolbyE);
                foreach (var program in dolbyE.Programs)
                {
                    var peak = track.Level.DolbyE?.FirstOrDefault(item => item.Number == program.Number).Peak ?? 0;
                    var output = defaults.Outputs.First(item => item.Program == program.Number);
                    Console.WriteLine(text.String_Audio_DolbyEGroup(program.Number, program.LayoutName, PeakDb(peak),
                            OutputText(output, program.LayoutName)));
                }
            }
            WriteTextField("  " + text.String_Audio_MergeCandidate, YesNo(text, track.Merge is not null));
            if (track.Merge is not { } merge)
                continue;
            var (_, lowOnlyText) = (merge.Left.LowOnly, merge.Right.LowOnly) switch
            {
                (true, true) => ("both", text.String_Audio_LowOnlyBoth),
                (true, false) => ("left", text.String_Audio_LowOnlyLeft),
                (false, true) => ("right", text.String_Audio_LowOnlyRight),
                _ => ("none", text.String_Audio_LowOnlyNone)
            };
            WriteTextField("  " + text.String_Audio_LowOnly, lowOnlyText);
            WriteTextField("  " + text.String_Audio_Mono, YesNo(text, merge.Mono));
            WriteTextField("  " + text.String_Audio_Tone, YesNo(text, merge.Tone));
            WriteTextField("  " + text.String_Audio_DuplicateOf,
                merge.DuplicateOf is { } other ? Pid(other) : "-");
        }
        WriteTextField(text.String_Audio_MergePrograms, Invariant(merges.Count));
        foreach (var merge in merges)
        {
            CLIConsole.Heading(text.String_Audio_MergeProgramHeading(merge.Program.ProgramId));
            WriteTextField("  " + text.String_Audio_Candidates,
                string.Join(' ', merge.Program.Tracks.Select(track => Pid(track.Pid))));
            WriteTextField("  " + text.String_Audio_Checked,
                merge.Checked is { } checkedPids ? string.Join(' ', checkedPids.Select(Pid)) : "-");
            WriteTextField("  " + text.String_Audio_Verdict,
                MergeStatusText(text, merge.Status));
            WriteTextField("  " + text.String_Audio_Suggestion, SuggestionList(merge));
        }
    }

    private static JsonObject JsonAudioTrack(AudioTrackReport track)
    {
        var row = new JsonObject
        {
            ["stream_index"] = track.StreamIndex,
            ["pid"] = track.Pid,
            ["programs"] = JsonNumbers(track.Programs),
            ["codec"] = track.Codec,
            ["channels"] = track.Channels,
            ["language"] = JsonString(track.Language),
            ["level"] = !track.Level.Decodable ? "unknown" : track.Level.Silent ? "silent" : "sound",
            ["peak_db"] = track.Level.Decodable ? PeakDbValue(track.Level.Peak) : null,
            ["dolby_e"] = track.DolbyE is not null,
            ["dolby_e_config"] = track.DolbyE is { } dolby ? DolbyEConfiguration.Name(dolby.Header.ProgramConfig) : null,
            ["dolby_e_groups"] = new JsonArray(),
            ["merge_candidate"] = track.Merge is not null,
            ["low_only"] = track.Merge is { } merge ? (merge.Left.LowOnly, merge.Right.LowOnly) switch
            {
                (true, true) => "both",
                (true, false) => "left",
                (false, true) => "right",
                _ => "none"
            } : null,
            ["mono"] = track.Merge?.Mono,
            ["tone"] = track.Merge?.Tone,
            ["duplicate_of"] = track.Merge?.DuplicateOf
        };
        if (track.DolbyE is { } dolbyE)
        {
            var defaults = AudioRebuildDefaults.DolbyE(dolbyE);
            row["dolby_e_groups"] = JsonRows(dolbyE.Programs, program =>
            {
                var peak = track.Level.DolbyE?.FirstOrDefault(item => item.Number == program.Number).Peak ?? 0;
                var output = defaults.Outputs.First(item => item.Program == program.Number);
                return new JsonObject
                {
                    ["dolby_e_group"] = program.Number,
                    ["layout"] = program.LayoutName,
                    ["peak_db"] = PeakDbValue(peak),
                    ["output_codec"] = output.Codec.ToString().ToLowerInvariant(),
                    ["output_kbps"] = AudioOutputCodecInfo.IsLossless(output.Codec) ? (int?)null : output.BitrateKbps,
                    ["output_language"] = JsonString(output.Language)
                };
            });
        }
        return row;
    }

    private static double? PeakDbValue(double peak) => peak > 0 ? JsonSeconds(20 * Math.Log10(peak)) : null;

    private static JsonArray JsonMergeMapping(MergeMapping mapping) => JsonRows(mapping.Slots,
        slot => new JsonObject { ["pid"] = slot.Pid, ["swap"] = slot.Swap });

    private static JsonObject JsonAudioOutput(AudioOutput output) => new()
    {
        ["codec"] = AudioOutputSpec.CodecName(output.Codec),
        ["layout"] = AudioOutputSpec.LayoutName(output.Layout),
        ["bitrate_kbps"] = AudioOutputCodecInfo.IsLossless(output.Codec) ? (int?)null : output.BitrateKbps,
        ["language"] = JsonString(output.Language)
    };
}
