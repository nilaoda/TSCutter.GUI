using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Packets;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 为探测时没有读到数据的 TS 音轨补全参数：按 PID 挑出节目表和这些音轨的传输包，跳过其他数据，
/// 再用 FFmpeg 的常规探测分析挑出的一小段。只在有音轨缺少采样率或声道数时读取来源。
/// </summary>
internal sealed unsafe class LateAudioParameters
{
    private const int ReadBytes = 1024 * 1024;
    /// <summary>每次分析所用的音频数据量；其中没有可用的帧时换后面一段，最多尝试 <see cref="MaximumAttempts"/> 次。</summary>
    private const int AttemptBytes = 256 * 1024;
    private const int AttemptPesCount = 24;
    private const int MaximumAttempts = 8;
    /// <summary>抽查大文件时均匀选取的位置数，每处读取 <see cref="ReadBytes"/>。</summary>
    private const int SampleCount = 64;

    private readonly FormatContext _input;
    private readonly CancellationToken _token;
    private readonly Dictionary<int, Track> _tracks = [];
    private readonly Dictionary<int, Table> _tables = [];
    private int _pending;

    private sealed class Track
    {
        /// <summary>同一 PID 的各条流：蓝光的 TrueHD 与内含的 AC-3 共用一个 PID。</summary>
        public List<int> Indices { get; } = [];
        /// <summary>节目表只声明为私有数据，尚不知道是不是音频。</summary>
        public bool Unidentified { get; init; }
        /// <summary>参数另行给出，只需确认有没有数据。</summary>
        public bool Declared { get; init; }
        public List<byte> Data { get; } = [];
        public int PesCount { get; set; }
        public int Attempts { get; set; }
        public bool HasData { get; set; }
        public bool Finished { get; set; }
    }

    /// <summary>一个表 PID 上最近的两段内容；读到新的一段时，前一段已经完整。</summary>
    private sealed class Table
    {
        public List<byte> Previous { get; set; } = [];
        public List<byte> Current { get; set; } = [];
    }

    private LateAudioParameters(FormatContext input, IEnumerable<int> indices, CancellationToken token, bool unidentified = false)
    {
        _input = input;
        _token = token;
        AVFormatContext* raw = input;
        foreach (var index in indices.Distinct())
            if (index >= 0 && index < raw->nb_streams && raw->streams[index]->id is > 0 and < 0x1FFF &&
                (unidentified ? IsUnidentified(raw->streams[index]) :
                    // SMPTE 302M 的参数固定，不需要查找。
                    raw->streams[index]->codecpar->codec_id != AVCodecID.AV_CODEC_ID_S302M &&
                    AudioStreamParameters.IsIncomplete(raw->streams[index]->codecpar)))
            {
                if (!_tracks.TryGetValue(raw->streams[index]->id, out var track))
                    _tracks.Add(raw->streams[index]->id, track = new Track
                    {
                        Unidentified = unidentified, Declared = raw->streams[index]->codecpar->codec_id == AVCodecID.AV_CODEC_ID_FLAC
                    });
                track.Indices.Add(index);
            }
        _pending = _tracks.Count;
        _tables.Add(0, new Table());
        for (var i = 0; i < raw->nb_programs; i++)
            if (raw->programs[i]->pmt_pid is > 0 and < 0x1FFF)
                _tables.TryAdd(raw->programs[i]->pmt_pid, new Table());
    }

    /// <summary>
    /// 从头顺序读取 <paramref name="open"/> 给出的 TS，到所有缺少参数的音轨都补全为止。没有缺少参数的音轨时不打开来源。
    /// </summary>
    /// <returns>读完整个来源也没有任何数据的音轨。</returns>
    public static IReadOnlySet<int> Complete(FormatContext input, IEnumerable<int> indices, Func<Stream> open,
        CancellationToken token)
    {
        var search = new LateAudioParameters(input, indices, token);
        if (search._pending == 0)
            return new HashSet<int>();
        using (var source = open())
            search.Read(source, long.MaxValue);
        return search._tracks.Values.Where(track => !track.HasData).SelectMany(track => track.Indices).ToHashSet();
    }

    /// <summary>探测时没有读到数据、节目表又只声明为私有数据（流类型 6，没有说明编码的描述符）的流。</summary>
    private static bool IsUnidentified(AVStream* stream) =>
        stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_DATA && stream->codecpar->codec_tag == 6 &&
        stream->start_time == FF.AV_NOPTS_VALUE;

    /// <summary>
    /// 有的 M2TS 把 AAC 等音频声明为私有数据，要读到内容才能识别。所选的流在探测时没有数据而无法识别时，
    /// 在 TS 文件中抽查；是音频则记下编码，采样率等参数仍待补全。没有这样的流时不读取来源。
    /// </summary>
    /// <returns>识别出的音轨。</returns>
    public static IReadOnlyList<int> IdentifyFromSamples(FormatContext input, IEnumerable<int> indices, string path,
        CancellationToken token)
    {
        var search = new LateAudioParameters(input, indices, token, unidentified: true);
        search.ReadSamples(path);
        return search._tracks.Values.SelectMany(track => track.Indices).Where(index =>
            ((AVFormatContext*)input)->streams[index]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO).ToArray();
    }

    /// <summary>
    /// 在 TS 文件中均匀抽查若干位置来补全参数，读取量有上限；小文件完整读取。只短暂出现的音轨可能找不到。
    /// </summary>
    public static void CompleteFromSamples(FormatContext input, IEnumerable<int> indices, string path, CancellationToken token) =>
        new LateAudioParameters(input, indices, token).ReadSamples(path);

    private void ReadSamples(string path)
    {
        if (_pending == 0)
            return;
        using var source = MediaFileUtil.OpenRead(path, 1);
        if (source.Length <= (long)SampleCount * ReadBytes)
        {
            Read(source, long.MaxValue);
            return;
        }
        for (var i = 0; i < SampleCount && _pending > 0; i++)
        {
            source.Position = source.Length / SampleCount * i;
            Read(source, ReadBytes);
        }
    }

    private void Read(Stream source, long limit)
    {
        var buffer = new byte[ReadBytes];
        var length = 0;
        var stride = 0;
        while (_pending > 0)
        {
            _token.ThrowIfCancellationRequested();
            var requested = (int)Math.Min(buffer.Length - length, limit);
            var read = requested == 0 ? 0 : source.ReadAtLeast(buffer.AsSpan(length, requested), requested, throwOnEndOfStream: false);
            limit -= read;
            length += read;
            var ended = read < requested || limit == 0;
            var position = 0;
            while (_pending > 0)
            {
                if (stride == 0)
                {
                    var layout = TsPacketLayout.FindLayout(buffer.AsSpan(position, length - position));
                    if (layout.PacketSize == 0)
                    {
                        // 保留可能跨越两次读取的几个包，其余没有同步的数据跳过。
                        position = Math.Max(position, length - TsPacketLayout.SyncProbeOverlapBytes - TsPacket.Size);
                        break;
                    }
                    stride = layout.PacketSize;
                    position += layout.SyncOffset;
                }
                if (position + TsPacket.Size > length)
                    break;
                if (buffer[position] != TsPacket.SyncByte)
                {
                    stride = 0;
                    continue;
                }
                Accept(buffer.AsSpan(position, TsPacket.Size));
                position += stride;
            }
            if (ended)
                break;
            // 附加头可能让下一个包的位置落在已读数据之后。
            var consumed = Math.Min(position, length);
            buffer.AsSpan(consumed, length - consumed).CopyTo(buffer);
            length -= consumed;
            for (var skip = position - consumed; skip > 0; skip--)
                if (source.ReadByte() >= 0)
                    limit--;
        }
        // 余下的数据不足一次分析的用量时也要分析；下一处的数据与它不连续。
        foreach (var (pid, track) in _tracks)
            if (!track.Finished && track.Data.Count > 0)
                Analyze(pid, track);
        foreach (var table in _tables.Values)
        {
            // 只读到一次的表也保留，供后面各处使用。
            if (table.Previous.Count == 0)
                table.Previous = table.Current;
            table.Current = [];
        }
    }

    private void Accept(ReadOnlySpan<byte> packet)
    {
        var pid = (packet[1] & 0x1F) << 8 | packet[2];
        var start = (packet[1] & 0x40) != 0;
        if (_tables.TryGetValue(pid, out var table))
        {
            if (start && table.Current.Count > 0)
            {
                table.Previous = table.Current;
                table.Current = [];
            }
            if (start || table.Current.Count > 0)
                table.Current.AddRange(packet);
            return;
        }
        if (!_tracks.TryGetValue(pid, out var track) || track.Finished || (packet[3] & 0x10) == 0)
            return;
        track.HasData = true;
        if (track.Declared)
        {
            track.Finished = true;
            _pending--;
            return;
        }
        // 加扰的包无法分析。
        if ((packet[3] & 0xC0) != 0 || track.Data.Count == 0 && !start)
            return;
        if (start && track.PesCount++ >= AttemptPesCount || track.Data.Count >= AttemptBytes)
        {
            Analyze(pid, track);
            if (track.Finished || !start)
                return;
            track.PesCount = 1;
        }
        track.Data.AddRange(packet);
    }

    private void Analyze(int pid, Track track)
    {
        var data = new List<byte>();
        // 节目表放在最前，并重复一次：解复用器读文件头时只处理到首个节目映射表。
        for (var i = 0; i < 2; i++)
            foreach (var table in _tables.OrderBy(item => item.Key).Select(item => item.Value))
                data.AddRange(table.Previous.Count > 0 ? table.Previous : table.Current);
        data.AddRange(track.Data);
        track.Data.Clear();
        track.PesCount = 0;
        track.Attempts++;
        using var stream = new MemoryStream(data.ToArray());
        try
        {
            using var probe = TransportStreamInput.Open(stream, _token);
            AVFormatContext* raw = probe;
            for (var i = 0; i < raw->nb_streams; i++)
                if (raw->streams[i]->id != pid)
                    raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
            probe.LoadStreamInfo();
            probe.CheckReadFailure();
            for (var i = 0; i < raw->nb_streams; i++)
            {
                var parameters = raw->streams[i]->codecpar;
                if (raw->streams[i]->id != pid || parameters->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO ||
                    AudioStreamParameters.IsIncomplete(parameters))
                    continue;
                foreach (var index in track.Indices)
                {
                    var target = ((AVFormatContext*)_input)->streams[index]->codecpar;
                    if (track.Unidentified)
                    {
                        (target->codec_type, target->codec_id) = (parameters->codec_type, parameters->codec_id);
                        continue;
                    }
                    if (!AudioStreamParameters.IsIncomplete(target) || !IsSameCodec(parameters->codec_id, target->codec_id))
                        continue;
                    FFmpegException.Check(FF.avcodec_parameters_copy(target, parameters));
                    _input.MarkCompletedAudio(index);
                }
            }
            track.Finished = track.Indices.All(index =>
            {
                var target = ((AVFormatContext*)_input)->streams[index]->codecpar;
                return track.Unidentified ? target->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO : !AudioStreamParameters.IsIncomplete(target);
            });
        }
        catch (FFmpegException) when (!_token.IsCancellationRequested)
        {
            // 这一段无法解析，换后面一段。
        }
        track.Finished |= track.Attempts >= MaximumAttempts;
        if (track.Finished)
            _pending--;
    }

    /// <summary>MPEG 音频各层共用流类型，读到帧头之后才能区分。</summary>
    private static bool IsSameCodec(AVCodecID found, AVCodecID declared) =>
        found == declared || IsMpegAudio(found) && IsMpegAudio(declared);

    private static bool IsMpegAudio(AVCodecID codec) =>
        codec is AVCodecID.AV_CODEC_ID_MP1 or AVCodecID.AV_CODEC_ID_MP2 or AVCodecID.AV_CODEC_ID_MP3;
}
