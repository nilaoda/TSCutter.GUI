using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Media;

public enum TsCodecDetectionStatus
{
    Detected,
    Unknown,
    NoPayload,
    Scrambled,
    ConflictingCodecs
}

public sealed record TsCodecDetectionResult(
    TsCodecDetectionStatus Status, TsRemuxStreamCodec? Codec, TsMpegAudioLayer? MpegAudioLayer = null,
    TsRemuxSubtitlePage? SubtitlePage = null)
{
    public bool NeedsSubtitlePage(TsStreamDefinition definition) =>
        Codec is TsRemuxStreamCodec.DvbSubtitle or TsRemuxStreamCodec.DvbTeletext &&
        SubtitlePage is null && !TsRemuxEngine.HasSubtitlePages(definition, Codec.Value);
}

/// <summary>一次性读取 TS 载荷识别实际编码；不依赖 PMT 声明，不解码音视频。</summary>
public static partial class TsStreamCodecDetector
{
    internal const long MaximumReadBytes = TsStreamAnalyzeOptions.StandardProbeBytes;
    private const int SampleBudget = 16 * 1024 * 1024;
    private const int ProbePadding = 64;
    private const int BatchSize = TsPacket.Size * 2048;

    public static async Task<IReadOnlyDictionary<int, TsCodecDetectionResult>> DetectAsync(
        string path, IEnumerable<int> pids, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default, TsPacketLayout? layout = null)
    {
        await using var input = MediaFileUtil.OpenRead(path, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await DetectAsync(input, layout ?? TsPacketLayout.Detect(input, cancellationToken),
            pids, progress, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyDictionary<int, TsCodecDetectionResult>> DetectAsync(
        Stream input, TsPacketLayout layout, IEnumerable<int> pids, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selected = pids.Distinct().ToArray();
        if (selected.Any(pid => pid is < 0 or >= 0x1FFF))
            throw new ArgumentOutOfRangeException(nameof(pids));
        if (selected.Length == 0)
            return new Dictionary<int, TsCodecDetectionResult>();

        layout.EnsureSupported(standardOnly: true);
        // 将 FFmpeg 需要的尾部填充计入总预算，避免大量 PID 的最低分配量叠加。
        var sampleSize = Math.Min(512 * 1024, SampleBudget / selected.Length - ProbePadding);
        var tracks = selected.ToDictionary(pid => pid, _ => new Track(sampleSize));
        var buffer = ArrayPool<byte>.Shared.Rent(BatchSize);
        var length = Math.Clamp(input.Length - layout.PacketOffset, 0, MaximumReadBytes);
        var scanned = 0L;
        var reported = Stopwatch.StartNew();
        try
        {
            input.Position = layout.PacketOffset;
            while (scanned <= length - TsPacket.Size)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = (int)Math.Min(BatchSize, length - scanned);
                count -= count % TsPacket.Size;
                await input.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                for (var offset = 0; offset < count; offset += TsPacket.Size)
                {
                    var packet = buffer.AsSpan(offset, TsPacket.Size);
                    var info = TsPacketParser.Parse(packet);
                    if (tracks.TryGetValue(info.Pid, out var track))
                        track.Process(packet, info);
                }
                scanned += count;
                // 处理完当前批次再判断，保留同批次内的加扰和编码冲突证据。
                var complete = true;
                foreach (var track in tracks.Values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    complete &= track.CheckSample();
                }
                if (complete)
                    break;
                if (reported.ElapsedMilliseconds >= 100)
                {
                    progress?.Report(scanned * 100.0 / length);
                    reported.Restart();
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var results = new Dictionary<int, TsCodecDetectionResult>();
            foreach (var (pid, track) in tracks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(pid, track.Complete());
            }
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(100);
            return results;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static bool MatchesDeclaration(TsStreamDefinition definition, TsRemuxStreamCodec codec)
    {
        // 同一轨道可能有多个相互矛盾的描述符，不能只检查最后一个解析出的类型。
        var identified = definition.StreamType != TsStreamTypes.PrivateData;
        if (identified && !MatchesType(definition.StreamType, codec))
            return false;
        var descriptors = definition.Descriptors.AsSpan();
        while (!descriptors.IsEmpty)
        {
            if (descriptors.Length < 2 || descriptors[1] + 2 > descriptors.Length)
                return false;
            var entry = descriptors[..(descriptors[1] + 2)];
            descriptors = descriptors[entry.Length..];
            if (TsRemuxEngine.IsSubtitleDescriptor(entry, codec))
            {
                identified = true;
                continue;
            }
            // DVB AAC 描述符同时适用于 ADTS 和 LATM，封装方式由 stream_type 指定。
            if (entry[0] == 0x7C && codec == TsRemuxStreamCodec.AacLatm)
                continue;
            var info = TsStreamAnalyzer.ResolveStreamInfo(TsStreamTypes.PrivateData, entry);
            if (info.SupplementaryStreamType is not null)
                return false;
            var type = info.StreamType;
            if (entry[0] == 0x05 && entry[2..].StartsWith("av3a"u8))
                type = TsStreamTypes.Av3a;
            if (type == TsStreamTypes.PrivateData)
                continue;
            if (!MatchesType(type, codec))
                return false;
            identified = true;
        }
        return identified;
    }

    private static bool MatchesType(byte type, TsRemuxStreamCodec codec) =>
        codec switch
        {
            TsRemuxStreamCodec.DvbSubtitle or TsRemuxStreamCodec.DvbTeletext => false,
            TsRemuxStreamCodec.Eac3 => type is TsStreamTypes.Eac3 or TsStreamTypes.Eac3Atsc or
                TsStreamTypes.Eac3Secondary,
            TsRemuxStreamCodec.Dts => type is TsStreamTypes.Dts or TsStreamTypes.DtsHd or
                TsStreamTypes.DtsHdMaster or TsStreamTypes.DtsExpressSecondary,
            _ => type == (byte)codec
        };

    private static unsafe TsRemuxStreamCodec? Probe(byte[] bytes, int count)
    {
        var sample = bytes.AsSpan(0, count);
        // AVS2/3 只能由序列头确认，裸流探测器可能将二者混淆。
        if (sample.IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0xB0]) >= 0 && ReadAvsSequence(sample) is { } avs)
            return avs;
        if (sample.IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0x40, 1]) >= 0 &&
            VideoBitstream.HasHevcRandomAccessPoint(sample))
            return TsRemuxStreamCodec.Hevc;

        // FFmpeg 要求探测缓冲末尾保留清零的 padding；不传文件名或 MIME，避免扩展名影响评分。
        bytes.AsSpan(count, ProbePadding).Clear();
        fixed (byte* data = bytes)
        {
            byte emptyName = 0;
            var probe = new AVProbeData { filename = &emptyName, buf = data, buf_size = count };
            var score = 0;
            var format = NativeMethods.av_probe_input_format3(&probe, 1, &score);
            var name = format == null ? null : Marshal.PtrToStringUTF8((IntPtr)format->name);
            // AC-3/E-AC-3 的 25 分已要求至少四个连续、CRC 正确的帧。
            // 其他格式只接受超过扩展名评分的内容证据。
            if (score < (name is "ac3" or "eac3" ? 25 : 51))
                return null;
            return name switch
            {
                "ac3" => TsRemuxStreamCodec.Ac3,
                "eac3" => TsRemuxStreamCodec.Eac3,
                "loas" => TsRemuxStreamCodec.AacLatm,
                "av3a" => TsRemuxStreamCodec.Av3a,
                "dts" => TsRemuxStreamCodec.Dts,
                "h264" => TsRemuxStreamCodec.H264,
                "hevc" => TsRemuxStreamCodec.Hevc,
                "mpegvideo" => ReadMpegVideoVersion(bytes.AsSpan(0, count)),
                "m4v" => TsRemuxStreamCodec.Mpeg4Video,
                "cavsvideo" => TsRemuxStreamCodec.Cavs,
                _ => null
            };
        }
    }

    private static TsRemuxStreamCodec? ReadAvsSequence(ReadOnlySpan<byte> data)
    {
        TsRemuxStreamCodec? sequence = null;
        foreach (var range in VideoBitstream.EnumerateNals(data, 0))
        {
            var unit = data[range];
            if (unit[0] == 0xB0)
                sequence = AvsGopJoinProbe.IdentifySequence(unit[1..]);
            else if (unit[0] == 0xB3 && unit.Length >= 6 && sequence.HasValue)
                return sequence;
            else if (unit[0] == 0xB1)
                sequence = null;
        }
        return null;
    }

    // 同一窗口可能包含多种编码，FFmpeg 只返回得分最高的一种。对常见音频按实际帧长
    // 连续确认，允许窗口从半帧开始，避免把压缩数据中偶然出现的同步字当成有效帧。
    private static void ObserveAudioFrames(ReadOnlySpan<byte> data,
        HashSet<(TsRemuxStreamCodec Codec, TsMpegAudioLayer? Layer)> codecs)
    {
        while (data.Length >= 7 && codecs.Count < 2)
        {
            var start = data.IndexOfAny((byte)0xFF, (byte)0x0B);
            if (start < 0)
                break;
            data = data[start..];
            var offset = 0;
            var frames = 0;
            TsRemuxStreamCodec? codec = null;
            TsMpegAudioLayer? layer = null;
            while (data.Length - offset >= 7)
            {
                var frame = data[offset..];
                var length = TsClipMergeAudioFrames.ReadMpegAudioFrameLength(frame, out var rate, out var layerCode);
                TsRemuxStreamCodec current;
                TsMpegAudioLayer? currentLayer = null;
                if (length != 0)
                {
                    current = rate >= 32_000 ? TsRemuxStreamCodec.Mpeg1Audio : TsRemuxStreamCodec.Mpeg2Audio;
                    currentLayer = layerCode switch
                    {
                        3 => TsMpegAudioLayer.LayerI,
                        2 => TsMpegAudioLayer.LayerII,
                        _ => TsMpegAudioLayer.LayerIII
                    };
                }
                else if (TsClipMergeAudioFrames.TryReadJoinAdtsFrame(frame, out var adts, requireChannelConfiguration: false))
                {
                    current = TsRemuxStreamCodec.Aac;
                    length = adts.Length;
                }
                else if (TsClipMergeAudioFrames.TryFrame(frame, out length, out _))
                    current = frame[5] >> 3 > 10 ? TsRemuxStreamCodec.Eac3 : TsRemuxStreamCodec.Ac3;
                else
                    break;
                if (length > frame.Length || codec.HasValue && (current != codec || currentLayer != layer))
                    break;
                codec = current;
                layer = currentLayer;
                offset += length;
                if (++frames == 5)
                    codecs.Add((current, layer));
            }
            data = data[(frames >= 5 ? offset : 1)..];
        }
    }

    private static TsRemuxStreamCodec? ReadMpegVideoVersion(ReadOnlySpan<byte> data)
    {
        var sequence = data.IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0xB3]);
        if (sequence < 0)
            return null;
        for (var i = sequence + 4; i + 5 <= data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1)
                continue;
            if (data[i + 3] == 0xB5 && (data[i + 4] >> 4) == 1)
                return TsRemuxStreamCodec.Mpeg2Video;
            if (data[i + 3] is 0 or 0xB8)
                return TsRemuxStreamCodec.Mpeg1Video;
        }
        return null;
    }
}
