using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 有些 H.264 编码器从不标记随机访问点：没有 IDR，也没有恢复点 SEI，只在每个 GOP 开头的 I 画面前重复参数集。
/// 解复用器因此一个关键包都不标。这里只读 TS 的开头，找出这种视频流；读取层再给这样的 I 画面补上恢复点 SEI，
/// 并标为关键包，定位、解码与剪辑都沿用关键帧流程。常规码流读到第一个关键包就停止。
/// </summary>
internal static unsafe class H264UnmarkedKeyFrames
{
    /// <summary>一段没有标记的内容至少包含这么多个带参数集的 I 画面，且不短于 <see cref="RunSeconds"/>。</summary>
    private const int RunPictures = 3;
    private const double RunSeconds = 5;
    // 还没有遇到这种 I 画面时只读到这里；遇到之后才继续，直到能够确定。
    private const long ProbeBytes = 16L * 1024 * 1024;
    private const long CandidateProbeBytes = 64L * 1024 * 1024;
    private const int CachedFiles = 64;

    private readonly record struct FileKey(string Path, long Length, DateTime Modified);

    // 同一个文件在预览、播放和导出时会多次打开，只在第一次判断；超出数量时先去掉最早的。
    private static readonly Dictionary<FileKey, int[]> Cache = [];
    private static readonly Queue<FileKey> CacheOrder = [];

    /// <summary>返回需要补标关键包的视频 PID；不是 TS、没有 H.264 视频或常规码流时为空。</summary>
    public static IReadOnlyCollection<int> Find(MediaInputFile input)
    {
        AVFormatContext* context = input;
        if (input.InputFormat?.Name != "mpegts" || input.InputPath is not { } path)
            return [];
        if (FindCached(path, out var key) is { } known)
            return known;
        if (key == default)
            return [];
        var pids = new HashSet<int>();
        for (var i = 0; i < context->nb_streams; i++)
        {
            var stream = context->streams[i];
            // 没有数据的视频（例如加扰）等不到画面，不能为它读满范围。
            if (stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_H264 &&
                (stream->event_flags & ffmpeg.AVSTREAM_EVENT_FLAG_NEW_PACKETS) != 0)
                pids.Add(stream->id);
        }
        var found = pids.Count == 0 ? [] : Scan(input, pids);
        // 中途取消或没有读出任何流时的结果不完整，下次重新判断。
        if (input.IsInterrupted || context->nb_streams == 0)
            return [];
        lock (Cache)
        {
            if (Cache.TryAdd(key, found))
                CacheOrder.Enqueue(key);
            while (Cache.Count > CachedFiles)
                Cache.Remove(CacheOrder.Dequeue());
        }
        return found;
    }

    /// <summary>同上；没有判断过的文件会打开一次。</summary>
    public static IReadOnlyCollection<int> Find(string path, CancellationToken token)
    {
        if (FindCached(path, out _) is { } known)
            return known;
        using var input = MediaInputFile.Open(path, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        return input.Streams.Select(stream => stream.Id).Where(input.HasUnmarkedKeyFrames).ToArray();
    }

    private static int[]? FindCached(string path, out FileKey key)
    {
        key = default;
        try
        {
            var file = new FileInfo(path);
            key = new FileKey(file.FullName, file.Length, file.LastWriteTimeUtc);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        lock (Cache)
            return Cache.GetValueOrDefault(key);
    }

    // recovery_frame_cnt = 0、exact_match_flag = 1：从这个画面开始，按显示顺序之后的画面都能正确解码。
    private static ReadOnlySpan<byte> RecoveryPoint => [0, 0, 1, 6, 6, 1, 0xC4, 0x80];

    /// <summary>
    /// 包内首个画面是带参数集、没有标记的 I 画面时，在首个切片之前补上恢复点 SEI 并标为关键包。MP4、MKV 读回时也只看
    /// 码流中的标记，只标包不够。原样复制的 TS 不经过这里，内容不变。
    /// </summary>
    public static void Mark(Packet source)
    {
        AVPacket* packet = source;
        if ((packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0 || packet->data == null)
            return;
        var data = new ReadOnlySpan<byte>(packet->data, packet->size);
        var slice = FindKeySlice(data);
        if (slice < 0)
            return;
        using var marked = new Packet();
        AVPacket* output = marked;
        FFmpegException.Check(FF.av_new_packet(output, checked(packet->size + RecoveryPoint.Length)));
        FFmpegException.Check(FF.av_packet_copy_props(output, packet));
        var target = new Span<byte>(output->data, output->size);
        data[..slice].CopyTo(target);
        RecoveryPoint.CopyTo(target[slice..]);
        data[slice..].CopyTo(target[(slice + RecoveryPoint.Length)..]);
        output->flags |= ffmpeg.AV_PKT_FLAG_KEY;
        FF.av_packet_unref(packet);
        FF.av_packet_move_ref(packet, output);
        source.AddedContent = slice..(slice + RecoveryPoint.Length);
    }

    /// <summary>包内首个画面是带参数集的 I 画面时，返回首个切片起始码的位置，否则为 -1。</summary>
    private static int FindKeySlice(ReadOnlySpan<byte> data)
    {
        var hasSps = false;
        for (var start = data.IndexOf((ReadOnlySpan<byte>)[0, 0, 1]); start >= 0 && start + 3 < data.Length;)
        {
            var type = data[start + 3] & 31;
            if (type == 7)
                hasSps = true;
            else if (type is >= 1 and <= 5)
                // 四字节起始码的首个零也属于这个切片。
                return !hasSps || type != 1 || !H264Splice.IsIntraPicture(data[start..], 0) ? -1
                    : start > 0 && data[start - 1] == 0 ? start - 1 : start;
            var next = data[(start + 3)..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
            start = next < 0 ? -1 : start + 3 + next;
        }
        return -1;
    }

    private static int[] Scan(MediaInputFile input, HashSet<int> pids)
    {
        AVFormatContext* context = null;
        var videos = pids.ToDictionary(pid => pid, _ => new Video());
        using var packet = new Packet();
        AVPacket* raw = packet;
        try
        {
            context = input.OpenForScanning();
            if (context == null)
                return [];
            long read = 0;
            while (videos.Values.Any(video => video.IsUnmarked is null) &&
                   read < (videos.Values.Any(video => video is { IsUnmarked: null, HasCandidate: true }) ? CandidateProbeBytes : ProbeBytes))
            {
                packet.Unref();
                var result = FF.av_read_frame(context, raw);
                if (result == FF.AVERROR_EOF)
                {
                    foreach (var video in videos.Values)
                        video.Complete();
                    break;
                }
                if (result < 0)
                    break;
                read += raw->size;
                var stream = context->streams[raw->stream_index];
                if (raw->data != null && videos.TryGetValue(stream->id, out var current) && current.IsUnmarked is null)
                    current.Observe(packet, stream->time_base);
            }
            // 码率很高时，读到上限也不足规定的时长，画面已经够多就下结论。
            foreach (var video in videos.Values)
                if (video.HasEnoughPictures)
                    video.Complete();
            return videos.Where(item => item.Value.IsUnmarked == true).Select(item => item.Key).ToArray();
        }
        catch (FFmpegException)
        {
            // 判断不了时按常规码流处理，由正常读取流程报告错误。
            return [];
        }
        finally
        {
            foreach (var video in videos.Values)
                video.Dispose();
            FF.avformat_close_input(&context);
        }
    }

    private sealed class Video : IDisposable
    {
        // 从第一个候选画面到第三个之前的包，用来确认从中间开始解码的结果不变。
        private readonly List<Packet> sample = [];
        private int secondPicture;
        private int pictures;
        private long runStart;

        /// <summary>是否需要补标；还不能确定时为 null。</summary>
        public bool? IsUnmarked { get; private set; }
        public bool HasCandidate => pictures > 0;
        public bool HasEnoughPictures => pictures >= RunPictures;

        public void Observe(Packet packet, AVRational timeBase)
        {
            AVPacket* raw = packet;
            if ((packet.Flags & ffmpeg.AV_PKT_FLAG_KEY) != 0)
            {
                // 只要有标记就按常规码流处理，中间夹着的普通 I 画面不一定能作为起点。
                IsUnmarked = false;
                return;
            }
            if (FindKeySlice(new ReadOnlySpan<byte>(raw->data, raw->size)) >= 0)
            {
                // 与实际读取一样补上标记再比较；没有标记时，解码器会少输出一些画面。
                Mark(packet);
                if (++pictures == 1)
                    runStart = packet.Dts;
                else if (pictures == 2)
                    secondPicture = sample.Count;
                if (HasEnoughPictures && (packet.Dts - runStart) * timeBase.num / (double)timeBase.den >= RunSeconds)
                {
                    IsUnmarked = DecodesFromSecondPicture();
                    return;
                }
            }
            if (HasCandidate && !HasEnoughPictures)
            {
                var copy = new Packet();
                sample.Add(copy);
                FFmpegException.Check(FF.av_packet_ref(copy, packet));
            }
        }

        /// <summary>读到文件结尾或上限仍不能确定：按已有的画面判断，不再要求时长与数量。</summary>
        public void Complete()
        {
            if (IsUnmarked is not null)
                return;
            // 只有一个画面时无从比较，但全片没有别的起点可用。
            IsUnmarked = pictures >= 2 ? DecodesFromSecondPicture() : pictures == 1;
        }

        /// <summary>
        /// 从第二个画面开始解码，与连续解码逐帧比较。显示时间更早的前导画面可以不同；之后的画面若有差别，
        /// 说明它们还参考了更早的内容，这样的 I 画面不能当作起点。
        /// </summary>
        private bool DecodesFromSecondPicture()
        {
            if (secondPicture <= 0 || secondPicture >= sample.Count)
                return false;
            var start = sample[secondPicture].Pts;
            var continuous = Decode(0, start);
            return continuous.Count > 0 && continuous.SequenceEqual(Decode(secondPicture, start));
        }

        private List<(long Pts, string Hash)> Decode(int first, long start)
        {
            using var decoder = new CodecContext(Codec.FindDecoderById(AVCodecID.AV_CODEC_ID_H264));
            decoder.ThreadCount = 1;
            decoder.Open();
            using var frame = new Frame();
            var frames = new List<(long, string)>();
            for (var i = first; i <= sample.Count; i++)
            {
                // 最后送入空包，取出仍在解码器中的画面。
                foreach (var decoded in decoder.DecodePacket(i < sample.Count ? sample[i] : null, frame, preserveRemainingOutput: true))
                    if (decoded.BestEffortTimestamp >= start)
                        frames.Add((decoded.BestEffortTimestamp, Hash(decoded)));
            }
            return frames;
        }

        private static string Hash(AVFrame* frame)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var format = FF.av_pix_fmt_desc_get((AVPixelFormat)frame->format);
            for (uint plane = 0; plane < 3 && frame->data[plane] != null; plane++)
            {
                var (shiftX, shiftY) = plane == 0 ? (0, 0) : (format->log2_chroma_w, format->log2_chroma_h);
                var rowBytes = ((frame->width + (1 << shiftX) - 1) >> shiftX) * (format->comp[0].depth > 8 ? 2 : 1);
                for (var row = 0; row < (frame->height + (1 << shiftY) - 1) >> shiftY; row++)
                    hash.AppendData(new ReadOnlySpan<byte>(frame->data[plane] + (long)row * frame->linesize[plane], rowBytes));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        public void Dispose()
        {
            foreach (var packet in sample)
                packet.Dispose();
        }
    }
}
