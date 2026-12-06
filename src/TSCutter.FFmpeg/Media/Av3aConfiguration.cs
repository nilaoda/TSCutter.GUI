using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>流式预读到达内存上限，尚未查完目标音轨。</summary>
internal sealed class Av3aPrefixLimitException : Exception;

/// <summary>从 AV3A 压缩帧头恢复缺少的封装配置，不解码音频。</summary>
internal static unsafe class Av3aConfiguration
{
    private const int MaxTrackPackets = 256;
    private const int MaxPrefixPackets = 4096;
    private const long MaxPrefixBytes = 16 * 1024 * 1024;

    internal static bool NeedsRecovery(bool isAv3a, bool hasReliableParameters, int configurationSize) =>
        isAv3a && hasReliableParameters && configurationSize <= 0;

    private static bool NeedsRecovery(MediaStream stream) =>
        stream.Codecpar is { } parameters && NeedsRecovery(parameters.IsAv3a, parameters.HasReliableCodecParameters,
            ((AVCodecParameters*)parameters)->extradata_size);

    /// <returns>读取过音轨并恢复配置时返回 true；调用方继续读包前需要重新定位。</returns>
    public static bool Recover(FormatContext input, IEnumerable<int> indices, CancellationToken token,
        Func<int, Exception> unsupportedTrack)
    {
        var recovered = false;
        foreach (var index in indices)
        {
            if (!NeedsRecovery(input.Streams[index]))
                continue;
            token.ThrowIfCancellationRequested();
            var discards = input.Streams.Select(item => ((AVStream*)item)->discard).ToArray();
            AVStream* stream = input.Streams[index];
            using var parser = new RecoveryParser(stream->codecpar, () => unsupportedTrack(index));
            try
            {
                // 只读取缺少配置的音轨。
                foreach (var item in input.Streams)
                    ((AVStream*)item)->discard = item.Index == index ? AVDiscard.AVDISCARD_DEFAULT : AVDiscard.AVDISCARD_ALL;
                input.SeekFrame(stream->start_time == FF.AV_NOPTS_VALUE ? 0 : stream->start_time, index);
                foreach (var packet in input.ReadPackets().Take(MaxTrackPackets))
                {
                    token.ThrowIfCancellationRequested();
                    if (packet.StreamIndex == index && parser.Read(packet))
                        break;
                }
                if (!parser.Recovered)
                    throw unsupportedTrack(index);
                recovered = true;
            }
            finally
            {
                for (var i = 0; i < discards.Length; i++)
                    ((AVStream*)input.Streams[i])->discard = discards[i];
            }
        }
        return recovered;
    }

    /// <summary>恢复实际所选轨道的配置。顺序输入保留有界前缀，可重读的剪辑输入使用独立的定向读取。</summary>
    public static bool RecoverTransport(TransportStreamInput input, IEnumerable<int> indices, CancellationToken token,
        Func<int, Exception> unsupportedTrack, Func<Stream>? reopenClip = null)
    {
        var missing = indices.Where(index => NeedsRecovery(input.Streams[index])).ToArray();
        if (missing.Length == 0)
            return false;

        using var replayStream = reopenClip?.Invoke();
        using var replay = replayStream is null ? null : TransportStreamInput.Open(replayStream, token);
        replay?.LoadStreamInfo();
        var reader = replay ?? input;
        var parsers = new Dictionary<int, (int Index, RecoveryParser Parser)>();
        try
        {
            foreach (var index in missing)
            {
                var track = input.Streams[index];
                var readerTrack = index < reader.Streams.Count ? reader.Streams[index] : default;
                if (!readerTrack.IsValid || readerTrack.Id != track.Id || readerTrack.Codecpar?.CodecId != track.Codecpar?.CodecId)
                    throw unsupportedTrack(index);
                AVStream* stream = track;
                parsers.Add(readerTrack.Index, (index, new RecoveryParser(stream->codecpar, () => unsupportedTrack(index))));
            }
            if (replay is not null)
                foreach (var track in replay.Streams)
                    if (!parsers.ContainsKey(track.Index))
                        ((AVStream*)track)->discard = AVDiscard.AVDISCARD_ALL;

            var remaining = parsers.Count;
            long bytes = 0;
            using var packet = new Packet();
            for (var count = 0; remaining > 0; count++)
            {
                token.ThrowIfCancellationRequested();
                var result = reader.ReadUnbufferedPacket(packet);
                if (result == FF.AVERROR_EOF)
                    break;
                FFmpegException.Check(result);
                AVPacket* raw = packet;
                if (replay is null)
                {
                    bytes += raw->size;
                    for (var i = 0; i < raw->side_data_elems; i++)
                        bytes += (long)raw->side_data[i].size;
                    if (count == MaxPrefixPackets || bytes > MaxPrefixBytes)
                        throw new Av3aPrefixLimitException();
                }
                if (parsers.TryGetValue(raw->stream_index, out var target) && !target.Parser.Recovered)
                {
                    if (target.Parser.Read(raw))
                        remaining--;
                    else if (target.Parser.PacketsRead == MaxTrackPackets)
                        throw unsupportedTrack(target.Index);
                }
                if (replay is null)
                    input.BufferPacket(packet);
                else
                    packet.Unref();
            }
            if (remaining > 0)
                throw unsupportedTrack(parsers.Values.First(target => !target.Parser.Recovered).Index);
            return true;
        }
        finally
        {
            foreach (var target in parsers.Values)
                target.Parser.Dispose();
        }
    }

    private sealed class RecoveryParser : IDisposable
    {
        private readonly AVCodecParameters* _parameters;
        private AVCodecParserContext* _parser;
        private AVCodecContext* _context;

        public RecoveryParser(AVCodecParameters* parameters, Func<Exception> unsupported)
        {
            _parameters = parameters;
            _parser = FF.av_parser_init((int)parameters->codec_id);
            if (_parser == null)
                throw unsupported();
            try
            {
                _context = FF.avcodec_alloc_context3(null);
                if (_context == null)
                    throw new OutOfMemoryException();
                FFmpegException.Check(FF.avcodec_parameters_to_context(_context, parameters));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public int PacketsRead { get; private set; }
        public bool Recovered => _context->extradata_size > 0;

        public bool Read(AVPacket* packet)
        {
            PacketsRead++;
            var data = packet->data;
            var remaining = packet->size;
            while (remaining > 0 && !Recovered)
            {
                byte* parsed = null;
                var parsedSize = 0;
                var used = FF.av_parser_parse2(_parser, _context, &parsed, &parsedSize,
                    data, remaining, packet->pts, packet->dts, packet->pos);
                FFmpegException.Check(used);
                if (used == 0)
                    break;
                data += used;
                remaining -= used;
            }
            if (Recovered)
                FFmpegException.Check(FF.avcodec_parameters_from_context(_parameters, _context));
            return Recovered;
        }

        public void Dispose()
        {
            FF.av_parser_close(_parser);
            var context = _context;
            FF.avcodec_free_context(&context);
        }
    }
}
