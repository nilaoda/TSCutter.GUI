using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal static partial class JoinerExportService
{
    // TS 重新探测后流索引可能变化，按 PID 记录；其他格式按流序号记录。
    private static int TrackId(SourceTracks source, MediaStream track) => source.Transport ? track.Id : track.Index;

    /// <summary>
    /// 按用户指定的对应关系排列轨道，未选中的轨道不写入成品。首个条目换了文件或多出轨道、所选轨道已不存在时，
    /// 对应关系不完整，返回 null 改为自动配对。
    /// </summary>
    private static SourceTracks? ApplyPairing(SourceTracks reference, SourceTracks source, JoinerEntry first, JoinerEntry entry)
    {
        if (entry.TrackPairing is not { } pairing || !pairing.AppliesTo(first))
            return null;
        var slots = new List<MediaStream> { source.Video };
        foreach (var output in reference.Tracks.Skip(1))
        {
            var outputId = TrackId(reference, output);
            var matches = pairing.Pairs.Where(pair => pair.Output == outputId)
                .SelectMany(pair => source.Tracks.Skip(1).Where(track => TrackId(source, track) == pair.Source)).ToArray();
            if (matches.Length != 1 || matches[0].Codecpar?.CodecType != output.Codecpar?.CodecType || slots.Contains(matches[0]))
                return null;
            slots.Add(matches[0]);
        }
        return source with { Tracks = slots.ToArray(), ChosenByUser = true };
    }

    /// <summary>读取一个条目可以选择的轨道，并给出现有的配对结果。轨道数量可以与首个条目不同。</summary>
    internal static Task<JoinerTrackOptions> ReadTrackOptionsAsync(JoinerEntry first, JoinerEntry entry,
        CancellationToken token = default) => Task.Run(() =>
        {
            using var firstInput = Open(first, token);
            using var input = Open(entry, token);
            var container = PairingContainer(firstInput);
            var reference = SelectTracks(firstInput, first, container);
            var source = SelectTracks(input, entry, container);
            int?[] suggested;
            if (ApplyPairing(reference, source, first, entry) is { } paired)
                suggested = paired.Tracks.Skip(1).Select(track => (int?)TrackId(source, track)).ToArray();
            else
            {
                var remaining = source.Tracks.Skip(1).ToList();
                var sameSource = SameSource(first, entry);
                var samePids = HasSamePids(reference, source);
                suggested = reference.Tracks.Skip(1).Select(output =>
                {
                    if (FindMatch(output, remaining, TrackRole(output).Language, sameSource, samePids) is not { } match)
                        return (int?)null;
                    remaining.Remove(match);
                    return TrackId(source, match);
                }).ToArray();
            }
            return new JoinerTrackOptions(source.Transport, Describe(firstInput, reference), Describe(input, source), suggested);
        }, token);

    /// <summary>
    /// 按导出时的规则为各条目配对，返回每个条目与首个条目的对应关系；配不上的条目和首个条目本身为 null。
    /// </summary>
    internal static Task<JoinerTrackPairing?[]> ResolvePairingsAsync(IReadOnlyList<JoinerEntry> entries,
        CancellationToken token = default) => Task.Run(() =>
        {
            var first = entries[0];
            using var firstInput = Open(first, token);
            var container = PairingContainer(firstInput);
            var reference = SelectTracks(firstInput, first, container);
            var languages = reference.Tracks.Select(track => TrackRole(track).Language).ToArray();
            var pairings = new JoinerTrackPairing?[entries.Count];
            for (var i = 1; i < entries.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                using var input = Open(entries[i], token);
                try
                {
                    var source = MatchTracks(reference, SelectTracks(input, entries[i], container), entries, i, languages);
                    pairings[i] = new(first.SourcePath, reference.Tracks.Zip(source.Tracks).Skip(1)
                        .Select(pair => new JoinerTrackPair(TrackId(reference, pair.First), TrackId(source, pair.Second))).ToArray());
                }
                catch (InvalidDataException error) when (JoinerExportFailure.From(error)?.UnmatchedEntry is not null) { }
            }
            return pairings;
        }, token);

    private static string PairingContainer(MediaInputFile input) => input.InputFormat?.Name == "mpegts" ? "ts" : "mkv";

    private static JoinerTrack[] Describe(MediaInputFile input, SourceTracks source)
    {
        var described = RemuxExportService.DescribeTracks(input).ToDictionary(track => track.Index);
        return source.Tracks.Skip(1).Select(track => new JoinerTrack(TrackId(source, track), described[track.Index],
            track.Codecpar?.ChLayout.nb_channels ?? 0)).ToArray();
    }
}
