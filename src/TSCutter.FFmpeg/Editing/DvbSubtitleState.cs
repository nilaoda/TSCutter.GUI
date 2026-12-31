using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg.Media;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing;

/// <summary>
/// DVB 字幕当前的显示状态，用于补写片段起点正在显示的字幕，并在接缝处清除上一片段留下的字幕。一条轨道可以包含多个页面
/// （每种语言一页），每页保留最近一次完整页面起的全部段：之后的显示集合可能只更新其中一部分。时间均为秒。
/// </summary>
internal sealed unsafe class DvbSubtitleState
{
    private const byte PageComposition = 0x10;
    private const byte EndOfDisplaySet = 0x80;
    private const int HeaderSize = 6;
    // 更新会不断累积，补写的内容须能放进一个 PES；超过这个长度就放弃这一页，等下一个完整页面。
    private const int MaximumPageBytes = 60_000;
    // 起点之后不久就有新的显示集合时由它决定画面，不在同一时刻再补写一条。
    private const double SameTime = 0.002;

    // 高码率来源回看的数据量很大：先读较短的一段，没有读到完整页面时再扩大。
    internal static readonly double[] Lookbacks = [10, SubtitleReadDefaults.LookbackSeconds];

    private sealed record Page(List<byte[]> Segments)
    {
        public double Expires { get; set; }
        public bool Visible { get; set; }
        public int Version { get; set; }
    }

    private readonly SortedDictionary<int, Page> pages = [];

    /// <summary>已读到完整页面（包括清屏），起点的画面已经确定。</summary>
    public bool IsKnown => pages.Count > 0;

    public void Read(ReadOnlySpan<byte> data, double time)
    {
        var segments = new List<byte[]>();
        while (data.Length >= HeaderSize && data[0] == 0x0F)
        {
            var size = HeaderSize + BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
            if (size > data.Length)
                break;
            if (data[1] != EndOfDisplaySet)
                segments.Add(data[..size].ToArray());
            data = data[size..];
        }
        foreach (var composition in segments.Where(IsComposition))
        {
            var id = PageId(composition);
            // 状态不为 0 的页面合成段重新给出整页；在此之前的更新缺少基础，无法显示。
            if ((composition[7] >> 2 & 3) != 0)
                pages[id] = new Page([]);
            if (!pages.TryGetValue(id, out var page))
                continue;
            page.Visible = composition.Length > HeaderSize + 2;
            page.Expires = time + composition[6];
            page.Version = composition[7] >> 4;
            // 辅助页的段由各页面共用，只排除属于其他页面的段。
            page.Segments.AddRange(segments.Where(segment => PageId(segment) == id || !segments.Any(other =>
                IsComposition(other) && PageId(other) == PageId(segment))));
            if (page.Segments.Sum(segment => segment.Length) > MaximumPageBytes)
                pages.Remove(id);
        }
    }

    /// <summary>片段在 <paramref name="time"/> 结束，此时已超时的页面不再显示。</summary>
    public void Finish(double time)
    {
        foreach (var page in pages.Values)
            page.Visible &= page.Expires > time;
    }

    /// <summary>之后的时间改用另一条时间轴，它比原来的时间大 <paramref name="seconds"/>。</summary>
    public void Shift(double seconds)
    {
        foreach (var page in pages.Values)
            page.Expires += seconds;
    }

    /// <summary>
    /// 写在片段起点的显示集合：在 <paramref name="time"/> 仍在显示的字幕，页面超时只保留余下的时间；此时没有字幕的页面，
    /// 清除 <paramref name="previous"/>（上一片段结束时的状态）留下的画面。都不需要时为空。
    /// </summary>
    public byte[] CreateStart(double time, DvbSubtitleState? previous = null)
    {
        var output = new List<byte>();
        foreach (var id in pages.Keys.Union(previous?.pages.Keys ?? Enumerable.Empty<int>()).Order())
        {
            var page = pages.GetValueOrDefault(id);
            var last = previous?.pages.GetValueOrDefault(id);
            var count = output.Count;
            if (page is { Visible: true } && page.Expires > time)
            {
                // 版本号与解码器中已有的页面相同时，新的页面会被忽略，先换一个版本号清除。
                if (last?.Version == page.Version)
                    output.AddRange(Clear(id, page.Version + 8));
                foreach (var segment in page.Segments)
                {
                    output.AddRange(segment);
                    if (IsComposition(segment))
                        output[output.Count - segment.Length + 6] = (byte)Math.Ceiling(page.Expires - time);
                }
            }
            // 来源的下一个页面沿用后续的版本号，清除时用来源当前的版本号，两者才不会相同。
            else if (last is not null && (last.Visible || page is not null && page.Version == (last.Version - 1 & 15)))
                output.AddRange(Clear(id, page is not null && page.Version != last.Version ? page.Version : last.Version + 8));
            if (output.Count > count)
                output.AddRange([0x0F, EndOfDisplaySet, (byte)(id >> 8), (byte)id, 0, 0]);
            // 各页面合起来放不进一个 PES 时，写出能放下的页面。
            if (output.Count > TsSubtitlePes.MaximumDvbDataSize)
                output.RemoveRange(count, output.Count - count);
        }
        return output.ToArray();
    }

    // 不含区域的完整页面。
    private static byte[] Clear(int id, int version) =>
        [0x0F, PageComposition, (byte)(id >> 8), (byte)id, 0, 2, 1, (byte)((version & 15) << 4 | 2 << 2 | 3)];

    private static bool IsComposition(byte[] segment) => segment[1] == PageComposition && segment.Length >= HeaderSize + 2;

    private static int PageId(byte[] segment) => BinaryPrimitives.ReadUInt16BigEndian(segment.AsSpan(2));

    /// <summary>
    /// 读取各 DVB 字幕轨在 <paramref name="start"/> 的显示状态，最多从此前 <see cref="SubtitleReadDefaults.LookbackSeconds"/> 秒读起，
    /// 更早开始的字幕视为没有显示。起点处紧接着就有新的显示集合时 Covered 为 true，不需要补写。
    /// 读取后 <paramref name="input"/> 的位置改变，需要重新定位。
    /// </summary>
    public static Dictionary<int, (DvbSubtitleState State, bool Covered)> ReadStarts(FormatContext input, int videoIndex,
        IEnumerable<int> streams, double start, CancellationToken token)
    {
        AVFormatContext* raw = input;
        var indices = streams.Where(index => raw->streams[index]->codecpar->codec_id == AVCodecID.AV_CODEC_ID_DVB_SUBTITLE).ToArray();
        var result = new Dictionary<int, (DvbSubtitleState State, bool Covered)>();
        if (indices.Length == 0)
            return result;
        var discards = new AVDiscard[raw->nb_streams];
        for (var i = 0; i < discards.Length; i++)
        {
            discards[i] = raw->streams[i]->discard;
            raw->streams[i]->discard = i == videoIndex || indices.Contains(i) ? AVDiscard.AVDISCARD_DEFAULT : AVDiscard.AVDISCARD_ALL;
        }
        try
        {
            var video = raw->streams[videoIndex];
            var origin = video->start_time == FF.AV_NOPTS_VALUE ? 0 : Seconds(video->start_time, video);
            foreach (var lookback in Lookbacks)
            {
                result = indices.ToDictionary(index => index, _ => (new DvbSubtitleState(), false));
                input.SeekFrame((long)(Math.Max(origin, start - lookback) * video->time_base.den / video->time_base.num), videoIndex);
                var remaining = indices.ToHashSet();
                foreach (var packet in input.ReadPackets())
                {
                    token.ThrowIfCancellationRequested();
                    AVPacket* data = packet;
                    if (data->pts == FF.AV_NOPTS_VALUE)
                        continue;
                    var index = data->stream_index;
                    var time = Seconds(data->pts, raw->streams[index]);
                    // 起点之后一段时间都没有字幕包：其余轨道的状态已经完整读到。
                    if (index == videoIndex && time > start + 2)
                        break;
                    if (!remaining.Contains(index))
                        continue;
                    if (time < start)
                    {
                        result[index].State.Read(new ReadOnlySpan<byte>(data->data, data->size), time);
                        continue;
                    }
                    remaining.Remove(index);
                    result[index] = (result[index].State, time < start + SameTime);
                    if (remaining.Count == 0)
                        break;
                }
                if (start - lookback <= origin || result.Values.All(item => item.State.IsKnown))
                    break;
            }
        }
        finally
        {
            for (var i = 0; i < discards.Length; i++)
                raw->streams[i]->discard = discards[i];
        }
        return result;
    }

    private static double Seconds(long timestamp, AVStream* stream) =>
        timestamp * (double)stream->time_base.num / stream->time_base.den;
}
