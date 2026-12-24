using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Media;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>
/// 剪出的 TS 封装为 MKV 时的 PGS 字幕。剪出的 TS 从片段起点的数据包开始，不含更早发出、仍在显示的字幕：
/// 写出方在每个片段开始时登记，从源文件回看当时的显示状态；封装方按画面的进度取出要写入的显示集合。
/// 所有时间戳均为 90 kHz，按 33 位回绕比较。
/// </summary>
internal sealed unsafe class PgsClipSubtitles : IDisposable
{
    /// <summary>要写入的一个显示集合；<paramref name="Offset"/> 是相对当前画面 PTS 的时间。</summary>
    public readonly record struct Output(int Pid, long Offset, byte[] Data);

    private const long Mask = (1L << 33) - 1;
    private const long Second = 90_000;
    // MKV 的一个时间刻度：相差不到一个刻度的显示集合会写在同一时刻，只能保留一个。
    private const long Tick = 90;
    // 起点之后再读这么久，取得数据包排在起点之前的显示集合。
    private const long ReadAhead = 2 * Second;
    // 与画面相差更多时，读到的是时间戳跳变之后的另一段。
    private const long MaximumOffset = 60 * Second;
    // 片段从文件开头或节目表处开始时，在这个范围内查找首个画面。
    private const int StartSearchBytes = 4 * 1024 * 1024;
    // 高码率来源回看的数据量很大：先读较短的一段，没有得到完整的显示状态时再扩大。
    private static readonly double[] Lookbacks = [10, SubtitleReadDefaults.LookbackSeconds];

    private readonly string path;
    private readonly FormatContext input;
    private readonly int videoIndex;
    private readonly Dictionary<int, int> pids;
    private readonly long firstTimestamp;
    private readonly CancellationToken token;
    private readonly ConcurrentQueue<Segment> upcoming = [];
    private readonly Dictionary<int, Track> tracks;
    private Segment? current;
    private long videoEnd;

    private sealed record Segment(long OutputPts, long Correction, IReadOnlyDictionary<int, Start> Starts);

    private sealed record DisplaySet(long Pts, byte[] Data);

    /// <summary>
    /// 片段起点的字幕：<paramref name="Epoch"/> 为完整的显示状态，得不到时为 null；<paramref name="Ahead"/> 是起点之后不久的
    /// 显示集合；<paramref name="Earlier"/> 是起点之前的各显示集合，只有时间戳与 PCS 的固定部分（含编号）。
    /// </summary>
    private sealed record Start(byte[]? Epoch, IReadOnlyList<DisplaySet> Earlier, IReadOnlyList<DisplaySet> Ahead);

    private PgsClipSubtitles(string path, FormatContext input, int videoIndex, Dictionary<int, int> pids, long firstTimestamp,
        CancellationToken token)
    {
        this.path = path;
        this.input = input;
        this.videoIndex = videoIndex;
        this.pids = pids;
        this.firstTimestamp = firstTimestamp;
        this.token = token;
        tracks = pids.Values.ToDictionary(pid => pid, _ => new Track());
        AVFormatContext* raw = input;
        VideoPid = raw->streams[videoIndex]->id;
    }

    /// <summary>据以定位片段起点的视频轨道；封装时用它的画面调用 <see cref="Advance"/>。</summary>
    public int VideoPid { get; }

    /// <summary>回看较慢时的提示，见 <see cref="SubtitleLookbackNotice"/>。</summary>
    public IProgress<bool>? Lookback { get; set; }

    /// <summary>
    /// 打开来源；没有 PGS 轨道，或来源无法读取时返回 null，不影响导出。流类型来自文件开头的节目表，不探测各轨道的参数。
    /// </summary>
    public static PgsClipSubtitles? Open(string path, IReadOnlyCollection<int> excludedPids, CancellationToken token)
    {
        try
        {
            return OpenSource(path, excludedPids, token);
        }
        catch (FFmpegException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static PgsClipSubtitles? OpenSource(string path, IReadOnlyCollection<int> excludedPids, CancellationToken token)
    {
        var input = MediaInputFile.Open(path, () => token.IsCancellationRequested);
        PgsClipSubtitles? result = null;
        try
        {
            AVFormatContext* raw = input;
            var pids = new Dictionary<int, int>();
            var video = -1;
            for (var index = 0; index < raw->nb_streams; index++)
            {
                var stream = raw->streams[index];
                var kept = !excludedPids.Contains(stream->id);
                if (kept && stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE)
                    pids[index] = stream->id;
                else if (kept && video < 0 && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                    video = index;
                else
                    stream->discard = AVDiscard.AVDISCARD_ALL;
            }
            if (pids.Count == 0 || video < 0)
                return null;
            foreach (var packet in input.ReadPackets())
            {
                AVPacket* data = packet;
                if (data->stream_index == video && data->dts != FF.AV_NOPTS_VALUE)
                    return result = new PgsClipSubtitles(path, input, video, pids, data->dts, token);
            }
            return null;
        }
        finally
        {
            if (result is null)
                input.Dispose();
        }
    }

    // ---------------- 写出方 ----------------

    /// <summary>
    /// 即将写出从源文件 <paramref name="startPosition"/> 开始的片段，其时间戳加上 <paramref name="correction"/>。
    /// 起点不一定是画面（例如从文件开头保留），附近找不到带时间戳的画面时不处理这个片段的字幕。
    /// </summary>
    public void BeginSegment(long startPosition, long correction)
    {
        var layout = TsPacketLayout.Detect(path, token);
        using var file = MediaFileUtil.OpenRead(path, 64 * 1024, FileOptions.SequentialScan);
        file.Position = startPosition;
        var packet = new byte[layout.PacketSize];
        for (var read = 0; read < StartSearchBytes; read += packet.Length)
        {
            if (file.ReadAtLeast(packet, packet.Length, throwOnEndOfStream: false) < packet.Length)
                return;
            var body = layout.GetPacketBody(packet.AsSpan());
            if (body[0] != TsPacket.SyncByte || ((body[1] & 0x1F) << 8 | body[2]) != VideoPid ||
                !TsTimestampFieldCodec.TryLocatePesTimestamps(body, out var pts, out _))
                continue;
            Begin(TsTimestampFieldCodec.ReadPesTimestamp(body.Slice(pts, 5)), correction, startsAtPicture: true);
            return;
        }
    }

    /// <summary>
    /// 即将写出首个画面在源文件中为 <paramref name="startPts"/> 的帧精确片段，其时间戳加上 <paramref name="correction"/>。
    /// 首个画面之前可能先写出源文件中更早的数据包。
    /// </summary>
    public void BeginSegmentAt(long startPts, long correction) => Begin(startPts, correction, startsAtPicture: false);

    private void Begin(long startPts, long correction, bool startsAtPicture)
    {
        using var notice = SubtitleLookbackNotice.Begin(Lookback);
        IReadOnlyDictionary<int, Start> starts = new Dictionary<int, Start>();
        foreach (var lookback in Lookbacks)
        {
            starts = ReadStart(startPts, lookback, out var fromBeginning);
            if (fromBeginning || starts.Values.All(start => start.Epoch is not null))
                break;
        }
        if (startsAtPicture)
            starts = starts.ToDictionary(pair => pair.Key, pair => pair.Value with { Earlier = [] });
        upcoming.Enqueue(new Segment((startPts + correction) & Mask, correction, starts));
    }

    private Dictionary<int, Start> ReadStart(long startPts, double lookback, out bool fromBeginning)
    {
        var readers = pids.Keys.ToDictionary(index => index, _ => new StartReader());
        var from = firstTimestamp + Difference(startPts, firstTimestamp) - (long)(lookback * Second);
        fromBeginning = from <= firstTimestamp;
        var reached = false;
        try
        {
            input.SeekFrame(Math.Max(firstTimestamp, from), videoIndex);
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                AVPacket* data = packet;
                if (data->pts == FF.AV_NOPTS_VALUE)
                    continue;
                var offset = Difference(data->pts, startPts);
                if (readers.TryGetValue(data->stream_index, out var reader))
                    reader.Read(new ReadOnlySpan<byte>(data->data, data->size), data->pts & Mask, offset);
                // 超出范围即停止：时间戳有跳变时不能一直读到文件末尾。
                else if (offset is > ReadAhead or < -MaximumOffset)
                    break;
                else
                    reached |= offset == 0;
            }
        }
        catch (FFmpegException) when (!token.IsCancellationRequested)
        {
            reached = false;
        }
        token.ThrowIfCancellationRequested();
        // 无法回看，或没有读到起点画面（读到的可能是另一段时间轴）时不补写。
        var complete = fromBeginning;
        return readers.ToDictionary(pair => pids[pair.Key],
            pair => reached ? pair.Value.Create(complete) : new Start(null, [], []));
    }

    private sealed class StartReader
    {
        private PgsSubtitleState state = new();
        private readonly List<DisplaySet> earlier = [];
        private readonly SetAssembler ahead = new();
        private readonly List<DisplaySet> sets = [];
        private bool started;
        private bool broken;

        public void Read(ReadOnlySpan<byte> data, long pts, long offset)
        {
            // 显示集合按 PCS 的显示时间归属，其后各段的时间可能更早。
            if (PgsSubtitlePacket.StartsDisplaySet(data))
            {
                started = offset >= Tick;
                if (!started)
                    earlier.Add(new DisplaySet(pts, Header(data)));
            }
            if (started)
            {
                if (ahead.Add(data, pts) is { } set)
                    sets.Add(set);
                return;
            }
            try { state.Read(data); }
            catch (RemuxExportException)
            {
                // 从损坏处之后的下一个完整状态重新开始。
                state = new PgsSubtitleState();
                broken = true;
            }
        }

        public Start Create(bool fromBeginning)
        {
            byte[]? epoch = null;
            try { epoch = state.CreateEpoch(fromBeginning && !broken); }
            catch (RemuxExportException) { }
            return new Start(epoch, earlier, sets);
        }
    }

    // ---------------- 封装方 ----------------

    /// <summary>
    /// 读到剪出的 TS 中的一个字幕包。返回 true 时由本类保管，之后从 <see cref="Advance"/> 或 <see cref="Complete"/> 取出；
    /// 没有登记过片段时返回 false，照常写入。
    /// </summary>
    public bool Read(int pid, ReadOnlySpan<byte> data, long pts)
    {
        if (current is null && upcoming.IsEmpty || !tracks.TryGetValue(pid, out var track))
            return false;
        // 第一个片段的起点画面之前没有可用的字幕，起点之后的由回看补齐。
        if (track.Assembler.Add(data, pts & Mask) is { } set && current is not null && !IsOutsideSegment(pid, track, set))
            track.Waiting.Enqueue(set);
        return true;
    }

    /// <summary>即将写入 <paramref name="pts"/> 处的画面，返回须在它之前写入的显示集合。</summary>
    public IReadOnlyList<Output> Advance(long pts, long dts)
    {
        var output = new List<Output>();
        // 第一个片段的起点画面缺失时，从其后的第一个画面开始。
        if (upcoming.TryPeek(out var next) && Difference(pts, next.OutputPts) is var offset &&
            (offset == 0 || current is null && offset > 0))
        {
            upcoming.TryDequeue(out _);
            Release(output, pts, videoEnd);
            current = next;
            videoEnd = pts & Mask;
            foreach (var (pid, track) in tracks)
            {
                var start = next.Starts[pid];
                track.Waiting.Clear();
                track.Inserted.Clear();
                // 没有得到起点状态时，至少结束上一段仍在显示的字幕。
                if ((start.Epoch ?? track.CreateClear()) is { Length: > 0 } state)
                    track.Write(output, pid, 0, state);
                foreach (var set in start.Ahead)
                {
                    var time = (set.Pts + next.Correction) & Mask;
                    track.Inserted.Add(time);
                    track.Waiting.Enqueue(set with { Pts = time });
                }
            }
        }
        if (current is null)
            return output;
        if (Difference(pts, videoEnd) > 0)
            videoEnd = pts & Mask;
        Release(output, pts, dts);
        return output;
    }

    /// <summary>画面已全部写入，返回剩余的显示集合。</summary>
    public IReadOnlyList<Output> Complete(long pts)
    {
        var output = new List<Output>();
        Release(output, pts, videoEnd);
        return output;
    }

    // 只取出画面已到达的显示集合；片段结束后仍未到达的属于片段之外。
    private void Release(List<Output> output, long pts, long limit)
    {
        foreach (var (pid, track) in tracks)
            while (track.Waiting.TryPeek(out var set) && Difference(set.Pts, limit) is <= 0 or >= MaximumOffset)
                track.Write(output, pid, Difference(set.Pts, pts), track.Waiting.Dequeue().Data);
    }

    /// <summary>
    /// 起点之前的显示集合已计入补写的状态，回看时已取得的不再重复。下一个帧精确片段的首个画面之前可能先写出更早的数据包，
    /// 按源文件中的时间戳和编号认出它们；字幕时间都对齐到帧，只看时间戳会误删本片段的字幕。
    /// </summary>
    private bool IsOutsideSegment(int pid, Track track, DisplaySet set) =>
        Difference(set.Pts, current!.OutputPts) is < Tick and > -MaximumOffset || track.Inserted.Contains(set.Pts) ||
        upcoming.Any(segment => segment.Correction != current.Correction && segment.Starts[pid].Earlier.Any(earlier =>
            earlier.Pts == ((set.Pts - segment.Correction) & Mask) && earlier.Data.AsSpan().SequenceEqual(Header(set.Data))));

    private static byte[] Header(ReadOnlySpan<byte> data) => data[..Math.Min(data.Length, 14)].ToArray();

    /// <summary>两个 33 位时间戳的差，取回绕后较近的一侧。</summary>
    private static long Difference(long value, long reference)
    {
        var difference = (value - reference) & Mask;
        return difference > Mask / 2 ? difference - Mask - 1 : difference;
    }

    public void Dispose() => input.Dispose();

    private sealed class Track
    {
        private byte[]? last;

        public SetAssembler Assembler { get; } = new();
        public Queue<DisplaySet> Waiting { get; } = [];
        public HashSet<long> Inserted { get; } = [];

        public void Write(List<Output> output, int pid, long offset, byte[] data)
        {
            last = data;
            output.Add(new Output(pid, offset, data));
        }

        public byte[]? CreateClear()
        {
            // PCS 的第 14 个字节是显示的对象数；其余各段可能已损坏，只取 PCS 的固定部分。
            if (last is not { Length: >= 14 } || last[13] == 0)
                return null;
            var state = new PgsSubtitleState();
            state.Read([0x16, 0, 11, .. last.AsSpan(3, 11)]);
            return state.CreateClear();
        }
    }

    /// <summary>光盘的显示集合按段分包：合并为一个包，时间为 PCS 的显示时间。</summary>
    private sealed class SetAssembler
    {
        private readonly MemoryStream buffer = new();
        private long setPts;

        public DisplaySet? Add(ReadOnlySpan<byte> data, long pts)
        {
            if (PgsSubtitlePacket.StartsDisplaySet(data))
            {
                buffer.SetLength(0);
                setPts = pts;
            }
            else if (buffer.Length == 0)
                return null;
            buffer.Write(data);
            if (!Ends(data))
                return null;
            var set = new DisplaySet(setPts, buffer.ToArray());
            buffer.SetLength(0);
            return set;
        }

        private static bool Ends(ReadOnlySpan<byte> data)
        {
            // 分段长度损坏时改看末尾是不是结束段，不让整个显示集合丢失。
            var ending = data.EndsWith<byte>([0x80, 0, 0]);
            while (!data.IsEmpty)
            {
                if (data.Length < 3 || data[0] is < 0x14 or > 0x18 and not 0x80)
                    return ending;
                if (data[0] == 0x80)
                    return true;
                var length = 3 + BinaryPrimitives.ReadUInt16BigEndian(data[1..]);
                if (length > data.Length)
                    return ending;
                data = data[length..];
            }
            return false;
        }
    }
}
