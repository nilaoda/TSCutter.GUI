using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using ModelContextProtocol.Protocol;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;

namespace TSCutter.Mcp;

/// <summary>
/// MCP 的音频波形：读取一条音轨在一段时间内的峰值，画成波形图，并列出安静与没有音频数据的片段。
/// 每次最多读取 <see cref="MaximumWaveformSeconds"/> 秒，只读这段时间前后的数据，不读取整个文件。
/// </summary>
internal static partial class McpTools
{
    private const double MaximumWaveformSeconds = 600;
    private const double DefaultWaveformSeconds = 60;
    private const int WaveformColumns = 1536;
    private const int WaveformHeight = 288;
    private const double WaveformRangeDb = 60;
    private const int WaveformQuality = 90;

    /// <summary>峰值的时间分辨率上限（秒）：短于一帧，安静片段的起止足以对上画面。</summary>
    private const double WaveformResolution = 0.01;

    /// <summary>列出的安静或没有数据的片段至少这么长（秒），更短的停顿不列。</summary>
    private const double MinimumQuietSeconds = 0.2;

    private const int MaximumListedStretches = 40;

    /// <summary>每隔多少秒画一条竖线：取不超过 8 条的最小间隔。</summary>
    private static readonly double[] WaveformMarkSteps = [0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300];

    private const int MaximumWaveformMarks = 8;

    /// <summary>竖线离右边缘近于此值（像素）时不标时间，标签放不下。</summary>
    private const int WaveformLabelRoom = 150;

    private static readonly McpTimeParameter WaveformEnd = new("end",
        "End time in seconds or HH:MM:SS.mmm, at most 600 seconds after start. Default: 60 seconds after start, or the end of the video.");
    private static readonly McpIntegerParameter WaveformTrack = new("track", 1, 99,
        "Audio track number in the order media_info lists them. Default 1.");
    private static readonly McpIntegerParameter WaveformQuietDb = new("quiet_db", -90, -20,
        "Level in dBFS below which a stretch counts as quiet. Default -50.");

    /// <summary>audio_waveform：一条音轨在一段时间内的波形图与安静片段。</summary>
    private static McpToolDefinition AudioWaveformTool => McpTool("audio_waveform", "TSCutter audio waveform",
        "TSCutter: the level of one audio track over a time range of up to 10 minutes as a waveform image (JPEG), with the quiet stretches and gaps without audio listed in text. The frames decide where to cut; the waveform is only supporting evidence and never settles a cut point on its own.",
        [SourcePath, RangeStart, WaveformEnd, WaveformTrack, WaveformQuietDb],
        readOnly: true, McpAudioWaveform);

    /// <summary>一条音轨：流序号、流 ID（TS 中为 PID）、编码、声道数、语言，以及运行库能否解码。</summary>
    internal readonly record struct McpAudioTrack(int StreamIndex, int Id, string Codec, int Channels, string? Language,
        bool Decodable);

    /// <summary>视频所属节目中的音轨，按流的顺序；没有节目时为文件中的全部音轨。工具中的音轨编号从 1 开始按这个顺序。</summary>
    private static IReadOnlyList<McpAudioTrack> McpAudioTracks(FormatContext input, MediaClipIndex index)
    {
        var program = index.ProgramId is { } id ? input.Programs.Where(item => item.Id == id).ToArray() : [];
        return input.Streams
            .Where(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO &&
                             (program.Length == 0 || program[0].ContainsStream(stream.Index)))
            .Select(stream => new McpAudioTrack(stream.Index, stream.Id, stream.Codecpar!.CodecName,
                stream.Codecpar.ChLayout.nb_channels,
                stream.Metadata.TryGetValue("language", out var language) && language.Length > 0 ? language : null,
                AudioLevelReader.CanDecode(stream)))
            .ToArray();
    }

    private static CallToolResult McpAudioWaveform(McpArguments args, CancellationToken token)
    {
        var path = args.ExistingFile(SourcePath);
        var number = args.Get(WaveformTrack) ?? 1;
        var quietDb = args.Get(WaveformQuietDb) ?? -50;
        using var index = OpenMcpIndex(path, token);
        var start = args.Get(RangeStart) ?? 0;
        var end = args.Get(WaveformEnd) ?? Math.Min(index.Duration, start + DefaultWaveformSeconds);
        if (start < 0 || end > index.Duration + ClipRangePlanner.BoundaryTolerance || !(end > start))
            throw new McpToolException(
                $"The range {McpClock(start)}-{McpClock(end)} is outside the video (0 to {McpClock(index.Duration)}) or empty.");
        if (end - start > MaximumWaveformSeconds + 1e-6)
            throw new McpToolException(string.Create(CultureInfo.InvariantCulture,
                $"At most {MaximumWaveformSeconds} seconds can be read per call; split the range into several calls."));

        IReadOnlyList<McpAudioTrack> tracks;
        using (var input = MediaInputFile.Open(path, () => token.IsCancellationRequested))
        {
            input.LoadStreamInfo();
            tracks = McpAudioTracks(input, index);
        }
        if (tracks.Count == 0)
            throw new McpToolException("The video has no audio track.");
        if (number > tracks.Count)
            throw new McpToolException($"track must be from 1 to {tracks.Count}; media_info lists the audio tracks.");
        var track = tracks[number - 1];
        if (!track.Decodable)
            throw new McpToolException(
                $"TSCutter has no decoder for audio track {number} ({track.Codec}); media_info marks the tracks that can be decoded.");

        var perColumn = Math.Max(1, (int)Math.Ceiling((end - start) / WaveformColumns / WaveformResolution));
        var levels = AudioLevelReader.Read(index, track.StreamIndex, start, end, WaveformColumns * perColumn, token);
        var columns = WaveformColumnPeaks(levels.Peaks, perColumn);
        var step = WaveformMarkSteps.FirstOrDefault(value => (end - start) / value <= MaximumWaveformMarks,
            WaveformMarkSteps[^1]);
        var marks = new List<(int X, string Label)>();
        for (var mark = Math.Ceiling(start / step - 1e-9) * step; mark <= end + 1e-9; mark += step)
        {
            var x = (int)Math.Round((mark - start) / (end - start) * WaveformColumns);
            marks.Add((x, x <= WaveformColumns - WaveformLabelRoom ? McpClock(mark) : ""));
        }
        var jpeg = WaveformImage.Compose(columns, WaveformHeight, WaveformRangeDb, marks, WaveformQuality);

        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture,
            $"Audio track {number} of {tracks.Count}: {McpAudioTrackText(track, index.IsTransportStream)}" +
            $"{(levels.DolbyE ? ", Dolby E (all programmes together)" : "")}.");
        text.AppendLine(CultureInfo.InvariantCulture,
            $"{McpClock(start)} - {McpClock(end)} ({McpSeconds(end - start)} s) in {WaveformColumns} columns of " +
            $"{McpSeconds((end - start) / WaveformColumns)} s, left to right. Each column is the loudest sample of its moment on a dB scale " +
            $"from -{WaveformRangeDb} dBFS (bottom) to 0 dBFS (top), with faint lines every 20 dB. " +
            $"Vertical lines mark every {McpSeconds(step)} s, labelled with their time above. Gray columns have no audio data.");
        var loudest = Enumerable.Range(0, levels.Peaks.Length).Where(i => !float.IsNaN(levels.Peaks[i]))
            .DefaultIfEmpty(-1).MaxBy(i => i < 0 ? 0 : levels.Peaks[i]);
        if (loudest < 0)
            text.AppendLine("There is no audio data in this range.");
        else if (levels.Peaks[loudest] <= 0)
            text.AppendLine("The track is completely silent in this range.");
        else
            text.AppendLine(CultureInfo.InvariantCulture,
                $"Loudest: {20 * Math.Log10(levels.Peaks[loudest]):0.0} dBFS at {McpClock(start + loudest * levels.BucketSeconds)}.");

        var minimum = (int)Math.Ceiling(MinimumQuietSeconds / levels.BucketSeconds - 1e-6);
        var threshold = (float)Math.Pow(10, quietDb / 20.0);
        AppendStretches(text, $"Quiet stretches (below {quietDb} dBFS for at least {McpSeconds(MinimumQuietSeconds)} s)",
            WaveformRuns(levels.Peaks, peak => !float.IsNaN(peak) && peak < threshold, minimum), levels);
        var missing = WaveformRuns(levels.Peaks, float.IsNaN, minimum);
        if (missing.Count > 0)
            AppendStretches(text, $"No audio data (for at least {McpSeconds(MinimumQuietSeconds)} s)", missing, levels);
        return new CallToolResult
        {
            Content = [ImageContentBlock.FromBytes(jpeg, "image/jpeg"), new TextContentBlock { Text = text.ToString() }]
        };

        static void AppendStretches(StringBuilder text, string title, IReadOnlyList<(int First, int End)> runs, AudioLevels levels)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"{title}: {(runs.Count == 0 ? "none" : runs.Count)}");
            foreach (var (run, i) in runs.Take(MaximumListedStretches).Select((run, i) => (run, i)))
            {
                var from = levels.Start + run.First * levels.BucketSeconds;
                var to = levels.Start + run.End * levels.BucketSeconds;
                text.AppendLine(CultureInfo.InvariantCulture,
                    $"{i + 1}. {McpClock(from)} - {McpClock(to)} ({to - from:0.00} s)");
            }
            if (runs.Count > MaximumListedStretches)
                text.AppendLine(CultureInfo.InvariantCulture,
                    $"... and {runs.Count - MaximumListedStretches} more; read a shorter range to see them.");
        }
    }

    /// <summary>音轨的说明：TS 中的 PID（其他容器为流序号）、编码、声道数与语言。</summary>
    private static string McpAudioTrackText(McpAudioTrack track, bool transportStream) =>
        string.Join(", ", new[]
        {
            transportStream ? $"PID 0x{track.Id:X4}" : $"stream #{track.StreamIndex}",
            track.Codec,
            track.Channels > 0 ? $"{track.Channels} channel(s)" : null,
            track.Language is { } language ? $"language {language}" : null
        }.Where(item => item is not null));

    /// <summary>每 <paramref name="perColumn"/> 格合成一列，取其中的最大值；全部没有数据时为 NaN。</summary>
    internal static float[] WaveformColumnPeaks(float[] peaks, int perColumn)
    {
        var columns = new float[peaks.Length / perColumn];
        for (var column = 0; column < columns.Length; column++)
        {
            var peak = float.NaN;
            for (var i = column * perColumn; i < (column + 1) * perColumn; i++)
                if (!float.IsNaN(peaks[i]) && (float.IsNaN(peak) || peaks[i] > peak))
                    peak = peaks[i];
            columns[column] = peak;
        }
        return columns;
    }

    /// <summary>连续满足条件、至少 <paramref name="minimum"/> 格的片段，返回起始格与结束格（不含）。</summary>
    internal static IReadOnlyList<(int First, int End)> WaveformRuns(float[] peaks, Func<float, bool> matches, int minimum)
    {
        var runs = new List<(int First, int End)>();
        for (var i = 0; i < peaks.Length;)
        {
            if (!matches(peaks[i]))
            {
                i++;
                continue;
            }
            var first = i;
            while (i < peaks.Length && matches(peaks[i]))
                i++;
            if (i - first >= Math.Max(1, minimum))
                runs.Add((first, i));
        }
        return runs;
    }
}
