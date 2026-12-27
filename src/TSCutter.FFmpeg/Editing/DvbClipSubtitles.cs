using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Media;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing;

/// <summary>
/// 按字节区间剪辑 TS 时各区间的 DVB 字幕。区间从起点的数据包开始，不含更早发出的字幕：从源文件回看，补写起点正在显示的、
/// 以及起点之前发出但之后才显示的字幕，并清除上一区间留下的画面。只处理与参考视频同一节目的字幕，其他节目的时间可能不同。
/// </summary>
internal sealed unsafe class DvbClipSubtitles : IDisposable
{
    private const long Mask = (1L << 33) - 1;
    private const double Second = 90_000;
    // 与参考画面相差更多时，读到的是时间戳跳变之后的另一段。
    private const long MaximumOffset = 60 * 90_000;
    // 在这个范围内查找切点处的画面。
    private const int PictureSearchBytes = 4 * 1024 * 1024;

    // 回看的起点离切点更远时，定位到的是另一段时间轴，不再顺序读到切点。
    private const long MaximumLookbackBytes = 1L << 29;
    // 显示时间早于起点画面的字幕，最迟在解码到此后这么久的画面之前发出。
    private const double DeliverySeconds = 2;

    /// <summary>某一位置的字幕：各轨的显示状态；此前发出、之后才显示的字幕；此后第一条字幕相对该时间的显示时间（90 kHz）。</summary>
    private sealed record Snapshot(Dictionary<int, DvbSubtitleState> States, List<TsDvbSubtitle> Pending, Dictionary<int, long> Next);

    private readonly string path;
    private readonly TsPacketLayout layout;
    private readonly FormatContext input;
    private readonly int videoIndex;
    private readonly int videoPid;
    private readonly Dictionary<int, int> pids;
    private readonly long firstTimestamp;
    private readonly CancellationToken token;

    private DvbClipSubtitles(string path, TsPacketLayout layout, FormatContext input, int videoIndex, Dictionary<int, int> pids,
        long firstTimestamp, CancellationToken token)
    {
        this.path = path;
        this.layout = layout;
        this.input = input;
        this.videoIndex = videoIndex;
        this.pids = pids;
        this.firstTimestamp = firstTimestamp;
        this.token = token;
        AVFormatContext* raw = input;
        videoPid = raw->streams[videoIndex]->id;
    }

    /// <summary>
    /// 打开来源；没有需要处理的 DVB 字幕，或来源无法读取时返回 null，不影响导出。
    /// <paramref name="restores"/> 按 PID 判断是否处理该字幕轨，为 null 时都处理。
    /// </summary>
    public static DvbClipSubtitles? Open(string path, TsPacketLayout layout, int preferredVideoPid, int? programId,
        Func<int, bool>? restores, CancellationToken token)
    {
        try
        {
            return OpenSource(path, layout, preferredVideoPid, programId, restores, token);
        }
        catch (FFmpegException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static DvbClipSubtitles? OpenSource(string path, TsPacketLayout layout, int preferredVideoPid, int? programId,
        Func<int, bool>? restores, CancellationToken token)
    {
        var input = MediaInputFile.Open(path, () => token.IsCancellationRequested);
        DvbClipSubtitles? result = null;
        try
        {
            AVFormatContext* raw = input;
            for (var program = 0; program < raw->nb_programs; program++)
            {
                var entry = raw->programs[program];
                if (programId is { } selected && entry->program_num != selected)
                    continue;
                var video = -1;
                var pids = new Dictionary<int, int>();
                for (var item = 0; item < entry->nb_stream_indexes; item++)
                {
                    var index = checked((int)entry->stream_index[item]);
                    var stream = raw->streams[index];
                    if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO &&
                        (preferredVideoPid < 0 ? video < 0 : stream->id == preferredVideoPid))
                        video = index;
                    else if (stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_DVB_SUBTITLE && restores?.Invoke(stream->id) != false)
                        pids[index] = stream->id;
                }
                if (video < 0)
                    continue;
                if (pids.Count == 0)
                    return null;
                for (var index = 0; index < raw->nb_streams; index++)
                    if (index != video && !pids.ContainsKey(index))
                        raw->streams[index]->discard = AVDiscard.AVDISCARD_ALL;
                foreach (var packet in input.ReadPackets())
                {
                    AVPacket* data = packet;
                    if (data->stream_index == video && data->dts != FF.AV_NOPTS_VALUE)
                        return result = new DvbClipSubtitles(path, layout, input, video, pids, data->dts, token);
                }
                return null;
            }
            return null;
        }
        finally
        {
            if (result is null)
                input.Dispose();
        }
    }

    /// <summary>
    /// 区间 <paramref name="start"/>（源文件偏移）的字幕。<paramref name="end"/> 为区间终点，到文件末尾时为 null；
    /// <paramref name="previousEnd"/> 为上一区间的终点。附近找不到画面，或无法回看时不补写。
    /// </summary>
    public TsClipMergeDvbSubtitles Read(long start, long? end, long? previousEnd)
    {
        var output = new List<TsDvbSubtitle>();
        if (FindPicture(start) is { } startPts)
        {
            var current = ReadAt(start, startPts, readsNext: true);
            var previous = previousEnd is { } position && FindPicture(position, earliest: true) is { } previousPts ? ReadAt(position, previousPts) : null;
            foreach (var (index, pid) in pids)
            {
                var state = current?.States[index] ?? new DvbSubtitleState();
                var last = previous?.States[index];
                last?.Finish(0);
                if (state.CreateStart(0, last) is not { Length: > 0 } data)
                    continue;
                // 区间内的第一条字幕可能不晚于起点画面，补写的内容须早于它；时间相同时，后一条会被当作没有时间戳。
                var time = startPts;
                if (current is not null && current.Next.TryGetValue(index, out var next) && next is <= 0 and > -(long)Second)
                    time += next - 1;
                output.Add(new(pid, time & Mask, data));
            }
            if (current is not null)
                output.AddRange(current.Pending);
        }
        return new(output, pids.Values, end is { } stop ? FindPicture(stop, earliest: true) : null);
    }

    /// <summary>位于 <paramref name="position"/> 之前的字幕包在 <paramref name="pts"/> 时的状态；时间以它为 0。</summary>
    private Snapshot? ReadAt(long position, long pts, bool readsNext = false)
    {
        Snapshot? result = null;
        foreach (var lookback in DvbSubtitleState.Lookbacks)
        {
            result = new(pids.Keys.ToDictionary(index => index, _ => new DvbSubtitleState()), [], []);
            var from = firstTimestamp + Difference(pts, firstTimestamp) - (long)(lookback * Second);
            var reached = false;
            try
            {
                input.SeekFrame(Math.Max(firstTimestamp, from), videoIndex);
                foreach (var packet in input.ReadPackets())
                {
                    token.ThrowIfCancellationRequested();
                    AVPacket* data = packet;
                    if (data->pos >= 0 && position - data->pos > MaximumLookbackBytes)
                        break;
                    if (data->pos >= position)
                    {
                        reached = true;
                        // 字幕包可能比它之前的画面更早读出，读到画面时起点之前的包才全部读到。
                        if (data->stream_index == videoIndex)
                        {
                            if (!readsNext || result.Next.Count == pids.Count ||
                                data->dts != FF.AV_NOPTS_VALUE && Difference(data->dts, pts) / Second > DeliverySeconds)
                                break;
                        }
                        else if (data->pts != FF.AV_NOPTS_VALUE)
                            result.Next.TryAdd(data->stream_index, Difference(data->pts, pts));
                        continue;
                    }
                    if (data->pts == FF.AV_NOPTS_VALUE || !pids.TryGetValue(data->stream_index, out var pid))
                        continue;
                    var offset = Difference(data->pts, pts);
                    if (Math.Abs(offset) > MaximumOffset)
                        continue;
                    var content = new ReadOnlySpan<byte>(data->data, data->size);
                    if (offset <= 0)
                        result.States[data->stream_index].Read(content, offset / Second);
                    else if (content.Length > 0 && content[0] == 0x0F && content.Length <= TsDvbSubtitle.MaximumDataSize)
                        result.Pending.Add(new(pid, data->pts & Mask, content.ToArray()));
                }
            }
            catch (FFmpegException) when (!token.IsCancellationRequested)
            {
                reached = false;
            }
            token.ThrowIfCancellationRequested();
            // 没有读到切点（时间戳有跳变）时，读到的可能是另一段。
            if (!reached)
                return null;
            if (from <= firstTimestamp || result.States.Values.All(state => state.IsKnown))
                break;
        }
        return result;
    }

    /// <summary>
    /// 从 <paramref name="position"/> 起第一个画面的显示时间；<paramref name="earliest"/> 为 true 时取其中最早显示的一个
    /// （存储顺序与显示顺序不同）。
    /// </summary>
    private long? FindPicture(long position, bool earliest = false)
    {
        using var file = MediaFileUtil.OpenRead(path, 64 * 1024, FileOptions.SequentialScan);
        file.Position = position;
        var packet = new byte[layout.PacketSize];
        long? result = null;
        for (var read = 0; read < PictureSearchBytes; read += packet.Length)
        {
            token.ThrowIfCancellationRequested();
            if (file.ReadAtLeast(packet, packet.Length, throwOnEndOfStream: false) < packet.Length)
                break;
            var body = layout.GetPacketBody(packet.AsSpan());
            if (body[0] != TsPacket.SyncByte || (body[1] & 0x80) != 0 || ((body[1] & 0x1F) << 8 | body[2]) != videoPid ||
                !TsTimestampFieldCodec.TryLocatePesTimestamps(body, out var pts, out var dts))
                continue;
            var time = TsTimestampFieldCodec.ReadPesTimestamp(body.Slice(pts, 5));
            // 之后的画面都不早于它的解码时间。
            if (result is { } found && Difference(dts < 0 ? time : TsTimestampFieldCodec.ReadPesTimestamp(body.Slice(dts, 5)), found) >= 0)
                break;
            if (result is null || Difference(time, result.Value) < 0)
                result = time;
            if (!earliest)
                break;
        }
        return result;
    }

    /// <summary>两个 33 位时间戳的差，取回绕后较近的一侧。</summary>
    private static long Difference(long value, long reference)
    {
        var difference = value - reference & Mask;
        return difference > Mask / 2 ? difference - Mask - 1 : difference;
    }

    public void Dispose() => input.Dispose();
}
