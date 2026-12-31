using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing;

// PGS 的普通显示集合可以复用较早的调色板、窗口和 RLE 对象。
// 在剪辑起点重建完整 epoch，保留压缩图形数据，不解码或重新编码字幕。
internal sealed class PgsSubtitleState
{
    private const int MaximumStateBytes = 64 * 1024 * 1024;
    private readonly Dictionary<byte, Palette> palettes = [];
    private readonly Dictionary<ushort, GraphicObject> objects = [];
    private readonly Dictionary<byte, byte[]> windows = [];
    private byte[]? presentation;
    private int objectBytes;
    private bool hasEpoch;
    private bool pendingDisplaySet;

    /// <summary>最近一个显示集合是否有图形，不论它是否完整。</summary>
    public bool IsVisible => presentation is { } header && header[10] > 0;

    private sealed class Palette(byte version)
    {
        public byte Version = version;
        public SortedDictionary<byte, byte[]> Entries { get; } = [];
    }

    private sealed class GraphicObject(byte version, int expected)
    {
        public byte Version { get; } = version;
        public int Expected { get; } = expected;
        public int Received;
        public bool Complete;
        public List<byte[]> Segments { get; } = [];
    }

    public void Read(ReadOnlySpan<byte> data)
    {
        try
        {
            if (PgsSubtitlePacket.Decompress(data) is { } decompressed)
                data = decompressed;
        }
        catch (InvalidDataException) { throw Invalid(); }
        while (!data.IsEmpty)
        {
            if (data.Length < 3)
                throw Invalid();
            var kind = data[0];
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[1..]);
            if (length > data.Length - 3)
                throw Invalid();
            var payload = data.Slice(3, length);
            switch (kind)
            {
                case 0x16:
                    if (payload.Length < 11)
                        throw Invalid();
                    if ((payload[7] & 0x80) != 0)
                    {
                        hasEpoch = true;
                        palettes.Clear();
                        objects.Clear();
                        windows.Clear();
                        objectBytes = 0;
                    }
                    presentation = payload.ToArray();
                    pendingDisplaySet = true;
                    break;
                case 0x80:
                    if (!payload.IsEmpty)
                        throw Invalid();
                    pendingDisplaySet = false;
                    break;
                case 0x14:
                    ReadPalette(payload);
                    break;
                case 0x15:
                    ReadObject(payload);
                    break;
                case 0x17:
                    if (payload.IsEmpty || payload.Length != 1 + payload[0] * 9)
                        throw Invalid();
                    for (var i = 1; i < payload.Length; i += 9)
                        windows[payload[i]] = payload.Slice(i, 9).ToArray();
                    break;
            }
            data = data[(3 + length)..];
        }
    }

    private void ReadPalette(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2 || (payload.Length - 2) % 5 != 0)
            throw Invalid();
        if (!palettes.TryGetValue(payload[0], out var palette))
            palettes[payload[0]] = palette = new Palette(payload[1]);
        palette.Version = payload[1];
        for (var i = 2; i < payload.Length; i += 5)
            palette.Entries[payload[i]] = payload.Slice(i, 5).ToArray();
    }

    private void ReadObject(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4)
            throw Invalid();
        var id = BinaryPrimitives.ReadUInt16BigEndian(payload);
        if ((payload[3] & 0x80) != 0)
        {
            if (payload.Length < 11)
                throw Invalid();
            var expected = payload[4] << 16 | payload[5] << 8 | payload[6];
            if (expected < 4 || expected > MaximumStateBytes)
                throw Invalid();
            if (objects.Remove(id, out var previous))
                objectBytes -= previous.Segments.Sum(segment => segment.Length);
            objects[id] = new GraphicObject(payload[2], expected);
        }
        // 定位可能落在对象的续片上；继续回看直到找到其首片。
        if (!objects.TryGetValue(id, out var graphic) || graphic.Version != payload[2])
            return;
        objectBytes = checked(objectBytes + payload.Length);
        if (objectBytes > MaximumStateBytes)
            throw Invalid();
        graphic.Segments.Add(payload.ToArray());
        graphic.Received += payload.Length - ((payload[3] & 0x80) != 0 ? 7 : 4);
        graphic.Complete = (payload[3] & 0x40) != 0 && graphic.Received == graphic.Expected;
    }

    // null 表示回看范围内没有足够的状态；空数组表示文件起点之后尚无字幕。
    public byte[]? CreateEpoch(bool fromBeginning)
    {
        if (presentation is null)
            return fromBeginning ? [] : null;
        if ((!hasEpoch && !fromBeginning) || pendingDisplaySet || objects.Values.Any(graphic => !graphic.Complete))
            return null;
        if (presentation[10] > 0 && !palettes.ContainsKey(presentation[9]))
            return null;
        var cursor = 11;
        for (var i = 0; i < presentation[10]; i++)
        {
            if (presentation.Length - cursor < 8)
                throw Invalid();
            var id = BinaryPrimitives.ReadUInt16BigEndian(presentation.AsSpan(cursor));
            if (!objects.TryGetValue(id, out var graphic) || !graphic.Complete || !windows.ContainsKey(presentation[cursor + 2]))
                return null;
            cursor += (presentation[cursor + 3] & 0x80) != 0 ? 16 : 8;
            if (cursor > presentation.Length)
                throw Invalid();
        }
        if (cursor != presentation.Length)
            throw Invalid();
        if (windows.Count > byte.MaxValue)
            throw Invalid();
        using var output = new MemoryStream();
        var header = presentation.ToArray();
        header[7] = 0x80;
        header[8] = 0;
        WriteSegment(output, 0x16, header);
        // 清屏后仍要保留缓存，后续的普通显示集合可能继续复用旧对象。
        var windowData = new[] { checked((byte)windows.Count) }.Concat(windows.Keys
            .Order().SelectMany(id => windows[id])).ToArray();
        if (windows.Count > 0)
            WriteSegment(output, 0x17, windowData);
        foreach (var (id, palette) in palettes.OrderBy(pair => pair.Key))
            WriteSegment(output, 0x14, new[] { id, palette.Version }
                .Concat(palette.Entries.Values.SelectMany(entry => entry)).ToArray());
        foreach (var id in objects.Keys.Order())
        foreach (var segment in objects[id].Segments)
            WriteSegment(output, 0x15, segment);
        WriteSegment(output, 0x80, []);
        return output.ToArray();
    }

    public byte[] CreateClear()
    {
        if (presentation is null)
            return [];
        var header = presentation.AsSpan(0, 11).ToArray();
        var number = unchecked((ushort)(BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(5)) + 1));
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(5), number);
        header[7] = header[8] = header[10] = 0;
        using var output = new MemoryStream();
        WriteSegment(output, 0x16, header);
        WriteSegment(output, 0x80, []);
        return output.ToArray();
    }

    private static void WriteSegment(Stream output, byte kind, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[3];
        header[0] = kind;
        BinaryPrimitives.WriteUInt16BigEndian(header[1..], checked((ushort)payload.Length));
        output.Write(header);
        output.Write(payload);
    }

    private static RemuxExportException Invalid() => new(RemuxExportError.UnsupportedTrack, "PGS display set");

    /// <summary>
    /// 各 PGS 轨在 <paramref name="startPts"/>（视频轨的 PTS）的显示状态：从起点前 <see cref="SubtitleReadDefaults.LookbackSeconds"/> 秒读到起点，
    /// 重建当时显示的完整显示集合（不解码图形）。回看范围内没有完整状态（没有找到这段字幕的起点）时，
    /// 视为起点处没有字幕，不补写；之后的显示集合照常复制。<paramref name="keepsDamage"/> 时遇到损坏的显示集合不报错，
    /// 从其后下一个完整状态重新开始。读取后 <paramref name="input"/> 的位置改变，需要重新定位。
    /// </summary>
    public static unsafe Dictionary<int, (PgsSubtitleState State, byte[] Start)> ReadStarts(FormatContext input, int videoIndex,
        IEnumerable<int> streams, long startPts, bool keepsDamage, CancellationToken token)
    {
        AVFormatContext* raw = input;
        var video = raw->streams[videoIndex];
        var indices = streams.Where(index => raw->streams[index]->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE)
            .ToArray();
        var result = new Dictionary<int, (PgsSubtitleState, byte[])>();
        if (indices.Length == 0)
            return result;
        var states = indices.ToDictionary(index => index, _ => new PgsSubtitleState());
        var origin = video->start_time == FF.AV_NOPTS_VALUE ? 0 : video->start_time;
        var from = startPts - Ticks(SubtitleReadDefaults.LookbackSeconds, video->time_base);
        var fromBeginning = from <= origin;
        var discards = new AVDiscard[raw->nb_streams];
        for (var i = 0; i < raw->nb_streams; i++)
        {
            discards[i] = raw->streams[i]->discard;
            if (i != video->index && !states.ContainsKey(i))
                raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        }
        try
        {
            input.SeekFrame(Math.Max(origin, from), video->index);
            var remaining = indices.ToHashSet();
            var stop = startPts + Ticks(2, video->time_base);
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                AVPacket* data = packet;
                if (data->pts == FF.AV_NOPTS_VALUE)
                    continue;
                if (data->stream_index == video->index)
                {
                    // 起点之后一段时间都没有字幕包：其余轨道的状态已经完整读到。
                    if (data->pts > stop)
                        break;
                    continue;
                }
                if (!remaining.Contains(data->stream_index))
                    continue;
                // 显示集合按 PCS 的显示时间取舍（光盘按段分包，PCS 之后的段时间更早），与复制时一致：
                // 起点之后开始的集合不计入起点状态，起点之前开始的集合即使后面的段较晚也读入。
                if (MediaTime.Compare(data->pts, raw->streams[data->stream_index]->time_base, startPts, video->time_base) >= 0 &&
                    RemuxExportService.StartsPgsDisplaySet(new ReadOnlySpan<byte>(data->data, data->size)))
                {
                    remaining.Remove(data->stream_index);
                    if (remaining.Count == 0)
                        break;
                    continue;
                }
                try { states[data->stream_index].Read(new ReadOnlySpan<byte>(data->data, data->size)); }
                catch (RemuxExportException) when (keepsDamage) { states[data->stream_index] = new PgsSubtitleState(); }
            }
        }
        finally
        {
            for (var i = 0; i < discards.Length; i++)
                raw->streams[i]->discard = discards[i];
        }
        foreach (var (index, state) in states)
        {
            byte[]? epoch = null;
            try { epoch = state.CreateEpoch(fromBeginning && !keepsDamage); }
            catch (RemuxExportException) when (keepsDamage) { }
            result[index] = (state, epoch ?? []);
        }
        return result;
    }

    private static long Ticks(double seconds, AVRational timeBase) => (long)Math.Ceiling(seconds * timeBase.den / timeBase.num);
}
