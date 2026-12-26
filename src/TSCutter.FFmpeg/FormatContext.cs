using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.FFmpeg.Media;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.FFmpeg;

[Flags]
public enum AVSEEK_FLAG { Backward = 1, Byte = 2, Any = 4, Frame = 8 }

public unsafe class FormatContext : SafeHandle
{
    protected FormatContext(AVFormatContext* context, bool isOwner) : base(IntPtr.Zero, isOwner)
        => SetHandle((IntPtr)context);
    public override bool IsInvalid => handle == IntPtr.Zero;
    public static implicit operator AVFormatContext*(FormatContext? value)
        => value is null ? null : (AVFormatContext*)value.handle;
    private Packet? reusablePacket;
    private Packet? returnedPacket;
    private TsHevcTimestampRecovery?[]? timestampRecovery;
    private H264FieldTimestampRecovery?[]? fieldTimestampRecovery;
    private AviPacketReader? aviPackets;
    private Dictionary<int, CompletedAudio>? completedAudio;
    private bool readingPackets;
    private AVFormatContext* Raw => (AVFormatContext*)handle;
    public IReadOnlyList<MediaStream> Streams { get; private set; } = [];
    public IReadOnlyList<MediaProgram> Programs { get; private set; } = [];
    public long Duration => Raw->duration;
    public long BitRate => Raw->bit_rate;
    public AVIOContext* Pb => Raw->pb;
    public InputFormatInfo? InputFormat => Raw->iformat == null ? null
        : new InputFormatInfo(Marshal.PtrToStringUTF8((IntPtr)Raw->iformat->name) ?? "");

    public static FormatContext OpenInputUrl(string path)
        => Media.MediaInputFile.Open(path, static () => false);

    /// <summary>探测流参数之后、建立流列表之前调用，供子类补全解复用器没有给出的参数。</summary>
    protected virtual void CompleteStreamInfo() { }

    public void LoadStreamInfo()
    {
        // 纯二进制剪辑可能从两次节目表之间开始。仅在 TS 尚未找到节目表时
        // 扩大有界探测范围以读取节目清单。AV3A 内容探测修复后仍需要这一步：
        // 某些视频（如 AVS3）在节目表到达前仍不能正确识别。
        // 已有节目表的普通文件保留原探测上限，不额外扫描整个文件。
        if (Raw->nb_programs == 0 && InputFormat?.Name == "mpegts")
            Raw->probesize = Math.Max(Raw->probesize, TsStreamAnalyzeOptions.StandardProbeBytes);
        FFmpegException.Check(FF.avformat_find_stream_info(Raw, null));
        CompleteStreamInfo();
        aviPackets ??= AviPacketReader.Create(this);
        var streams = new MediaStream[Raw->nb_streams];
        for (var i = 0; i < streams.Length; i++) streams[i] = new MediaStream(Raw->streams[i]);
        Streams = streams;
        timestampRecovery = this is MediaInputFile file ? TsHevcTimestampRecovery.Create(file) : null;
        fieldTimestampRecovery = H264FieldTimestampRecovery.Create(Raw);
        var programs = new MediaProgram[Raw->nb_programs];
        for (var i = 0; i < programs.Length; i++) programs[i] = new MediaProgram(Raw->programs[i]);
        Programs = programs;
    }
    public MediaStream GetVideoStream() => Streams.First(s => s.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO);
    public MediaStream GetAudioStream() => Streams.First(s => s.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO);
    public virtual void SeekFrame(long timestamp, int streamIndex, AVSEEK_FLAG flags = AVSEEK_FLAG.Backward)
    {
        ResetPacketAnchors();
        if (aviPackets is not null && (flags & AVSEEK_FLAG.Byte) == 0)
            timestamp = aviPackets.SeekTarget(timestamp, streamIndex);
        var result = FF.av_seek_frame(Raw, streamIndex, timestamp, (int)flags);
        // 目标早于首个关键帧时，FLV 会定位失败，其他格式则落到首个关键帧：改为向后取，结果与其他格式相同。
        if (result < 0 && (flags & AVSEEK_FLAG.Backward) != 0 && InputFormat?.Name is "flv" or "live_flv")
            result = FF.av_seek_frame(Raw, streamIndex, timestamp, (int)(flags & ~AVSEEK_FLAG.Backward));
        FFmpegException.Check(result);
    }

    /// <summary>由外部补全参数的音轨。</summary>
    private sealed class CompletedAudio
    {
        public nint Parameters;
        public long FrameDuration;
        public long Expected = FF.AV_NOPTS_VALUE;
    }

    /// <summary>
    /// 标记参数由外部补全的音轨。解复用器内部仍不知道它的采样率：读包时会把补全的参数改回去，一个 PES 含多帧时
    /// 也只有首帧带时间戳。因此保留一份参数，读包后恢复，并按每帧样本数补上时长，使后续各帧从上一帧的结束时间接续。
    /// 参数仍不完整的音轨也可以标记，此时 AAC 的时长按各帧的 ADTS 头计算。
    /// </summary>
    internal void MarkCompletedAudio(int index)
    {
        var stream = Raw->streams[index];
        var parameters = stream->codecpar;
        // AAC 每帧 1024 个样本；HE-AAC 的采样率按扩展后的值计，样本数同样加倍。
        if (parameters->frame_size <= 0 && parameters->codec_id is AVCodecID.AV_CODEC_ID_AAC or AVCodecID.AV_CODEC_ID_AAC_LATM)
            parameters->frame_size = parameters->profile is AacProfileHe or AacProfileHeV2 ? 2048 : 1024;
        completedAudio ??= [];
        if (!completedAudio.TryGetValue(index, out var completed))
        {
            var copy = FF.avcodec_parameters_alloc();
            if (copy == null)
                throw new OutOfMemoryException();
            completedAudio.Add(index, completed = new CompletedAudio { Parameters = (nint)copy });
        }
        FFmpegException.Check(FF.avcodec_parameters_copy((AVCodecParameters*)completed.Parameters, parameters));
        completed.FrameDuration = parameters->frame_size > 0 && parameters->sample_rate > 0
            ? (long)Math.Round(parameters->frame_size * (double)stream->time_base.den /
                               ((double)parameters->sample_rate * stream->time_base.num)) : 0;
    }

    private const int AacProfileHe = 4;
    private const int AacProfileHeV2 = 28;

    private void RestoreCompletedAudio(AVPacket* packet)
    {
        foreach (var (index, completed) in completedAudio!)
        {
            var parameters = Raw->streams[index]->codecpar;
            if (AudioStreamParameters.IsIncomplete(parameters) &&
                !AudioStreamParameters.IsIncomplete((AVCodecParameters*)completed.Parameters))
                FFmpegException.Check(FF.avcodec_parameters_copy(parameters, (AVCodecParameters*)completed.Parameters));
            if (index != packet->stream_index)
                continue;
            if (packet->duration <= 0)
                packet->duration = completed.FrameDuration > 0 ? completed.FrameDuration
                    : parameters->codec_id == AVCodecID.AV_CODEC_ID_AAC
                        ? AdtsDuration(new ReadOnlySpan<byte>(packet->data, packet->size), Raw->streams[index]->time_base) : 0;
            if (packet->pts == FF.AV_NOPTS_VALUE && packet->dts == FF.AV_NOPTS_VALUE)
                packet->pts = packet->dts = completed.Expected;
            var start = packet->pts != FF.AV_NOPTS_VALUE ? packet->pts : packet->dts;
            completed.Expected = start == FF.AV_NOPTS_VALUE ? FF.AV_NOPTS_VALUE : start + packet->duration;
        }
    }

    private static long AdtsDuration(ReadOnlySpan<byte> frame, AVRational timeBase)
    {
        ReadOnlySpan<int> rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
        if (frame.Length < 7 || frame[0] != 0xFF || (frame[1] & 0xF6) != 0xF0 || (frame[2] >> 2 & 15) >= rates.Length)
            return 0;
        var samples = 1024 * ((frame[6] & 3) + 1);
        return (long)Math.Round(samples * (double)timeBase.den / ((double)rates[frame[2] >> 2 & 15] * timeBase.num));
    }

    internal void ResetPacketAnchors()
    {
        returnedPacket?.Unref();
        aviPackets?.Reset();
        if (completedAudio is not null)
            foreach (var completed in completedAudio.Values)
                completed.Expected = FF.AV_NOPTS_VALUE;
        if (timestampRecovery is not null)
            foreach (var recovery in timestampRecovery)
                recovery?.Reset();
        if (fieldTimestampRecovery is not null)
            foreach (var recovery in fieldTimestampRecovery)
                recovery?.Reset();
    }

    // 输入上下文始终复用一个原生包；连续搜索每次返回关键帧后，
    // 不必在下一次枚举重新分配 AVPacket，提前返回也会解除载荷引用。
    public IEnumerable<Packet> ReadPackets()
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (readingPackets) throw new InvalidOperationException("Concurrent packet enumeration is not supported.");
        readingPackets = true;
        try
        {
            var packet = reusablePacket ??= new Packet();
            while (TryReadPacket(packet))
            {
                try { yield return packet; }
                finally { packet.Unref(); }
            }
        }
        finally { readingPackets = false; }
    }

    internal long? RecoveredHevcPesPosition { get; private set; }

    public virtual int ReadPacket(Packet packet)
    {
        var result = aviPackets?.Read(packet) ?? FF.av_read_frame(Raw, packet);
        RecoveredHevcPesPosition = null;
        if (result >= 0 && timestampRecovery is not null && (uint)packet.StreamIndex < timestampRecovery.Length &&
            timestampRecovery[packet.StreamIndex] is { } recovery)
        {
            recovery.Observe(packet);
            RecoveredHevcPesPosition = recovery.PicturePesPosition;
        }
        // TS 中一帧的两个场同在一个 PES 时，给第二场补上时间戳，各处都按两个场各占一个 PES 处理。
        if (result >= 0 && fieldTimestampRecovery is not null && (uint)packet.StreamIndex < fieldTimestampRecovery.Length)
            fieldTimestampRecovery[packet.StreamIndex]?.Observe(packet);
        if (result >= 0 && completedAudio is not null)
            RestoreCompletedAudio(packet);
        return result;
    }

    /// <summary>退回向后多读的一个包，下次 <see cref="ReadPackets"/> 先给出它；定位后作废。</summary>
    internal void ReturnPacket(Packet packet)
    {
        returnedPacket ??= new Packet();
        returnedPacket.Unref();
        FFmpegException.Check(FF.av_packet_ref(returnedPacket, packet));
    }

    private bool TryReadPacket(Packet packet)
    {
        if (returnedPacket is not null && ((AVPacket*)returnedPacket)->data != null)
        {
            FFmpegException.Check(FF.av_packet_ref(packet, returnedPacket));
            returnedPacket.Unref();
            return true;
        }
        var result = ReadPacket(packet);
        if (result == FF.AVERROR_EOF) return false;
        FFmpegException.Check(result);
        return true;
    }
    protected override bool ReleaseHandle()
    {
        reusablePacket?.Dispose();
        returnedPacket?.Dispose();
        aviPackets?.Dispose();
        if (completedAudio is not null)
            foreach (var completed in completedAudio.Values)
            {
                var parameters = (AVCodecParameters*)completed.Parameters;
                FF.avcodec_parameters_free(&parameters);
            }
        var raw = Raw;
        FF.avformat_close_input(&raw);
        handle = IntPtr.Zero;
        return true;
    }
}

public sealed record InputFormatInfo(string Name);

// 以下结构只借用输入上下文中的指针，不能在 FormatContext 释放后继续访问。
public readonly unsafe struct MediaStream
{
    private readonly AVStream* raw;
    internal MediaStream(AVStream* raw) { this.raw = raw; Codecpar = raw->codecpar == null ? null : new CodecParameters(raw->codecpar); }
    public CodecParameters? Codecpar { get; }
    public int Index => raw == null ? 0 : raw->index;
    public int Id => raw == null ? -1 : raw->id;
    public bool IsAttachedPicture => raw != null && (raw->disposition & (1 << 10)) != 0; // AV_DISPOSITION_ATTACHED_PIC
    public long Duration => raw == null ? 0 : raw->duration;
    public long StartTime => raw == null ? FF.AV_NOPTS_VALUE : raw->start_time;
    public AVRational TimeBase => raw == null ? default : raw->time_base;
    public AVRational AvgFrameRate => raw == null ? default : raw->avg_frame_rate;
    public AVRational SampleAspectRatio => raw == null ? default : raw->sample_aspect_ratio;
    public NativeMetadata Metadata => new(raw == null ? null : raw->metadata);
    public static implicit operator AVStream*(MediaStream stream) => stream.raw;
    /// <summary>默认结构体（没有对应流）为 false；调用方用它区分“没有音轨”。</summary>
    public bool IsValid => raw != null;
}

public readonly unsafe struct MediaProgram(AVProgram* raw)
{
    public int Id => raw->id;
    /// <summary>PMT 声明的 PCR PID；不是 TS 时没有意义。</summary>
    public int PcrPid => raw->pcr_pid;
    public bool ContainsStream(int index)
    {
        for (var i = 0; i < raw->nb_stream_indexes; i++)
            if (raw->stream_index[i] == index) return true;
        return false;
    }
    public int PmtPid => raw->pmt_pid;
    public long StartTime => raw->start_time;
    public long EndTime => raw->end_time;
    public NativeMetadata Metadata => new(raw->metadata);
}

public readonly unsafe struct NativeMetadata(AVDictionary* raw)
{
    public bool TryGetValue(string key, out string value)
    {
        var entry = FF.av_dict_get(raw, key, null, 0);
        value = entry == null ? "" : DecodeValue(key, entry->value);
        return entry != null;
    }
    private static string DecodeValue(string key, byte* value)
    {
        if (value == null)
            return string.Empty;
        // FFmpeg 可能原样保留带 GB2312 标识的 SDT 文本，须在 UTF-8 转换丢失字节前解码。
        if (*value == 0x13 && (key.Equals("service_name", StringComparison.OrdinalIgnoreCase)
            || key.Equals("service_provider", StringComparison.OrdinalIgnoreCase)))
            return TsDvbTextCodec.Decode(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(value));
        return Marshal.PtrToStringUTF8((IntPtr)value) ?? string.Empty;
    }

    public Enumerator GetEnumerator() => new(raw);
    public unsafe struct Enumerator(AVDictionary* raw)
    {
        private AVDictionaryEntry* entry;
        public bool MoveNext() { entry = FF.av_dict_iterate(raw, entry); return entry != null; }
        public KeyValuePair<string, string> Current
        {
            get
            {
                var key = Marshal.PtrToStringUTF8((IntPtr)entry->key) ?? "";
                return new(key, DecodeValue(key, entry->value));
            }
        }
    }
}
