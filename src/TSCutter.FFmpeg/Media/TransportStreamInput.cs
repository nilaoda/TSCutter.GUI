using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>通过只读 AVIO 把顺序写出的 TS 送给解复用器，探测缓存中的包由同一输入继续读取。</summary>
internal sealed unsafe class TransportStreamInput : FormatContext
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadCallback(nint opaque, byte* buffer, int size);

    private sealed class Reader(Stream stream, CancellationToken token)
    {
        public ExceptionDispatchInfo? Failure { get; private set; }

        public int Read(nint opaque, byte* buffer, int size)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var count = stream.Read(new Span<byte>(buffer, size));
                return count == 0 ? FF.AVERROR_EOF : count;
            }
            catch (Exception error)
            {
                Failure ??= ExceptionDispatchInfo.Capture(error);
                return FF.AVERROR_EOF;
            }
        }
    }

    private readonly Reader _reader;
    private readonly ReadCallback _read;
    private readonly AVIOInterruptCB_callback _interrupt;
    private AVIOContext* _io;
    private Queue<Packet>? _bufferedPackets;
    private readonly HashSet<int> _unparsed = [];

    private TransportStreamInput(AVFormatContext* context, AVIOContext* io, Reader reader, ReadCallback read,
        AVIOInterruptCB_callback interrupt) : base(context, true)
    {
        _io = io;
        _reader = reader;
        _read = read;
        _interrupt = interrupt;
    }

    public static TransportStreamInput Open(Stream stream, CancellationToken token)
    {
        const int bufferSize = 64 * 1024;
        var reader = new Reader(stream, token);
        ReadCallback read = reader.Read;
        AVIOInterruptCB_callback interrupt = _ => token.IsCancellationRequested ? 1 : 0;
        var context = FF.avformat_alloc_context();
        var buffer = (byte*)FF.av_malloc(bufferSize);
        AVIOContext* io = null;
        try
        {
            if (context == null || buffer == null)
                throw new OutOfMemoryException();
            io = FF.avio_alloc_context(buffer, bufferSize, 0, 0, Marshal.GetFunctionPointerForDelegate(read), 0, 0);
            if (io == null)
                throw new OutOfMemoryException();
            buffer = null;
            context->pb = io;
            context->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            context->interrupt_callback = new AVIOInterruptCB { callback = interrupt };
            FFmpegException.Check(FF.av_opt_set_int(context, "skip_estimate_duration_from_pts", 1, 0));
            var result = FF.avformat_open_input(&context, "", FF.av_find_input_format("mpegts"), null);
            reader.Failure?.Throw();
            FFmpegException.Check(result);
            return new TransportStreamInput(context, io, reader, read, interrupt);
        }
        catch
        {
            if (context != null)
                FF.avformat_close_input(&context);
            FreeIo(io);
            FF.av_free(buffer);
            throw;
        }
        finally
        {
            GC.KeepAlive(read);
            GC.KeepAlive(interrupt);
        }
    }

    public void CheckReadFailure() => _reader.Failure?.Throw();

    /// <summary>
    /// 该轨道的每个 PES 已是完整的一帧，按原样读出。FFmpeg 读到轨道的第一个包时按编码选择解析器，在此之前读取时不让它知道编码。
    /// </summary>
    public void ReadWithoutParser(int streamIndex) => _unparsed.Add(streamIndex);

    public int ReadUnbufferedPacket(Packet packet)
    {
        if (_unparsed.Count == 0)
        {
            var read = base.ReadPacket(packet);
            CheckReadFailure();
            return read;
        }
        AVFormatContext* context = this;
        var codecs = new List<(int Index, AVCodecID Codec)>();
        foreach (var index in _unparsed)
        {
            codecs.Add((index, context->streams[index]->codecpar->codec_id));
            context->streams[index]->codecpar->codec_id = AVCodecID.AV_CODEC_ID_NONE;
        }
        var result = base.ReadPacket(packet);
        foreach (var (index, codec) in codecs)
            context->streams[index]->codecpar->codec_id = codec;
        if (result >= 0)
            _unparsed.Remove(packet.StreamIndex);
        CheckReadFailure();
        return result;
    }

    public void BufferPacket(Packet packet)
    {
        var buffered = new Packet();
        FF.av_packet_move_ref(buffered, packet);
        (_bufferedPackets ??= new Queue<Packet>()).Enqueue(buffered);
    }

    public override int ReadPacket(Packet packet)
    {
        if (_bufferedPackets is not null && _bufferedPackets.TryDequeue(out var buffered))
        {
            using (buffered)
            {
                packet.Unref();
                FF.av_packet_move_ref(packet, buffered);
            }
            return 0;
        }
        return ReadUnbufferedPacket(packet);
    }

    protected override bool ReleaseHandle()
    {
        try
        {
            if (_bufferedPackets is not null)
                foreach (var buffered in _bufferedPackets)
                    buffered.Dispose();
            return base.ReleaseHandle();
        }
        finally
        {
            FreeIo(_io);
            _io = null;
            GC.KeepAlive(_read);
            GC.KeepAlive(_interrupt);
        }
    }

    private static void FreeIo(AVIOContext* io)
    {
        if (io == null)
            return;
        FF.av_free(io->buffer);
        FF.avio_context_free(&io);
    }
}
