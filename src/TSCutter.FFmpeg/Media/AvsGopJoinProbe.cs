using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Editing;

namespace TSCutter.FFmpeg.Media;

/// <summary>按解码顺序识别 AVS 系列的 TS 直拷切点。AVS+、AVS3 等待下一序列确认完整 GOP，AVS2 检查参考窗口。</summary>
internal sealed partial class AvsGopJoinProbe(AVCodecID codec, bool fromStart = true)
{
    private const int MaxPictures = 64;
    private const int PesPrefixSize = 32;
    // GB/T 33475.2：RPS 的 COI 差值为 6 位，picture_output_delay 也小于 64。
    private const int ReferenceDistance = 63;

    internal static int StreamType(AVCodecID? codec) => codec switch
    {
        AVCodecID.AV_CODEC_ID_CAVS => TsStreamTypes.Cavs,
        AVCodecID.AV_CODEC_ID_AVS2 => TsStreamTypes.Avs2,
        AVCodecID.AV_CODEC_ID_AVS3 => TsStreamTypes.Avs3,
        _ => 0
    };

    internal int LookAhead => avs2 ? ReferenceDistance : MaxPictures;
    internal int LookBehind => avs2 ? ReferenceDistance : 1;

    private readonly bool avs2 = codec == AVCodecID.AV_CODEC_ID_AVS2;
    private readonly bool avs3 = codec == AVCodecID.AV_CODEC_ID_AVS3;
    private readonly record struct Observation(long Pts, long Position, long HighestEarlierPts, Picture? Picture,
        string? Configuration, PacketEndSignature SequencePrefix);

    // 保留候选切点及其前后各 63 帧。窗口完整后只保存验证结果，不随扫描长度累积逐帧状态。
    private readonly Observation[] pictures = codec == AVCodecID.AV_CODEC_ID_AVS2
        ? new Observation[2 * ReferenceDistance + 1] : [];
    private readonly Dictionary<int, TransportGopBoundary> complete = [];
    private readonly long[] displayPts = new long[MaxPictures];
    private int index = -1;
    private int first;
    private long highestPts = long.MinValue;
    private long lastPosition = -1;
    private TransportGopBoundary? start;
    private Sequence? sequence;
    private Picture intra;
    private int previousAnchor, anchor;
    private ulong available;

    internal TransportGopBoundary? FindBoundary(int picture, bool atEof = false)
    {
        // 只有读到文件末尾才可缩短切点之后的检查窗口，定位扫描提前结束不算。
        if (avs2 && atEof && picture >= 0 && picture <= index && index - picture < ReferenceDistance)
            return CheckReferenceWindow(picture, index - picture);
        return complete.GetValueOrDefault(picture);
    }

    internal bool HasCompleteDisplay => start is not null && CompleteDisplay(index - first + 1);
    internal bool HasValidEntry => start is not null && (first == 0 || start.Continuity!.CanEndPreviousRange);

    internal int Observe(ReadOnlySpan<byte> data, long pts, long position, bool corrupt)
    {
        index++;
        var earlierPts = highestPts;
        highestPts = Math.Max(highestPts, pts);
        var ordered = position > lastPosition;
        lastPosition = position;
        Picture? picture = null;
        string? configuration = null;
        PacketEndSignature prefix = default;
        if (corrupt)
            sequence = null;
        else if (avs2 || ordered && pts != long.MinValue)
        {
            try
            {
                picture = ReadAccessUnit(data, out configuration, out prefix);
            }
            catch (InvalidDataException)
            {
                sequence = null;
            }
        }

        // 解析失败的包也要在解码序列中占位，不能跳过坏包判断参考关系是否连续。
        if (avs2)
        {
            pictures[index % pictures.Length] = new(pts, position, earlierPts, picture, configuration, prefix);
            var candidate = index - ReferenceDistance;
            if (candidate >= 0 && CheckReferenceWindow(candidate, ReferenceDistance) is { } boundary)
                complete.Add(candidate, boundary);
        }
        else if (picture is not { } parsed || !ObserveGop(parsed, pts, earlierPts, configuration, prefix))
            start = null;
        return index;
    }

    private Picture? ReadAccessUnit(ReadOnlySpan<byte> data, out string? configuration, out PacketEndSignature prefix)
    {
        configuration = null;
        prefix = default;
        int sequenceStart = -1, pictureStart = -1;
        var slice = false;
        var secondField = false;
        var patchEnd = false;
        Picture picture = default;
        var offset = VideoBitstream.FindStartCode(data, 0);
        if (offset < 0 || data[..offset].ContainsAnyExcept((byte)0))
            return null;
        while (offset >= 0)
        {
            if (data.Length - offset < 4)
                return null;
            var next = VideoBitstream.FindStartCode(data, offset + 4);
            var payload = data[(offset + 4)..(next < 0 ? data.Length : next)];
            switch (data[offset + 3])
            {
                case 0xB1 when (sequenceStart < 0 && pictureStart < 0 || slice && next < 0) &&
                               (avs2 ? IsSequenceEndPayload(payload) : !payload.ContainsAnyExcept((byte)0)):
                    if (avs2)
                        sequence = null;
                    break;
                case 0xB0 when sequenceStart < 0 && pictureStart < 0:
                    sequence = codec switch
                    {
                        AVCodecID.AV_CODEC_ID_CAVS => ReadCavsSequence(payload),
                        AVCodecID.AV_CODEC_ID_AVS2 => ReadAvs2Sequence(payload),
                        AVCodecID.AV_CODEC_ID_AVS3 => ReadAvs3Sequence(payload),
                        _ => throw new InvalidDataException("Unsupported AVS codec.")
                    };
                    sequenceStart = offset;
                    break;
                case 0xB2 or 0xB5 when !payload.IsEmpty && (avs2 || !slice):
                    break;
                case 0xB3 or 0xB6 when pictureStart < 0 && sequence is { } active:
                    var isIntra = data[offset + 3] == 0xB3;
                    if (!avs2 && (isIntra != (sequenceStart >= 0) || !isIntra && start is null))
                        return null;
                    pictureStart = offset;
                    picture = codec switch
                    {
                        AVCodecID.AV_CODEC_ID_CAVS => ReadCavsPicture(payload, active, isIntra),
                        AVCodecID.AV_CODEC_ID_AVS2 => ReadAvs2Picture(payload, active, isIntra),
                        AVCodecID.AV_CODEC_ID_AVS3 => ReadAvs3Picture(payload, active, isIntra),
                        _ => throw new InvalidDataException("Unsupported AVS codec.")
                    };
                    break;
                case 0x8F when avs3 && slice && !patchEnd && !payload.ContainsAnyExcept((byte)0):
                    patchEnd = true;
                    break;
                case <= 0x8F when pictureStart >= 0 && !payload.IsEmpty && !patchEnd:
                    var row = data[offset + 3];
                    if (!avs2 && (row == 0x8F || !slice && row != 0 || avs3 && slice))
                        return null;
                    slice = true;
                    if (picture.Fields && row == sequence!.FieldRow)
                        secondField = true;
                    break;
                default:
                    sequence = null;
                    return null;
            }
            offset = next;
        }
        if (!slice || picture.Fields != secondField || avs3 && !patchEnd)
            return null;
        if (sequenceStart >= 0 && picture.Type == 0)
        {
            // 配置包括序列头到 I 图像之间的扩展和用户数据，前缀另用于和原始 PES 核对。
            prefix = ReadSequencePrefix(avs2 ? data[sequenceStart..] : data);
            if (prefix != default)
                configuration = Convert.ToHexString(SHA256.HashData(data[sequenceStart..pictureStart]));
            else if (!avs2)
                return null;
        }
        return picture;
    }

    private bool ObserveGop(Picture picture, long pts, long earlierPts, string? configuration, PacketEndSignature prefix)
    {
        var distance = index - first;
        if (configuration is not null)
        {
            if (pts <= earlierPts || picture.Display != 0 || picture.References != 0)
                return false;
            var closed = start is not null && distance <= MaxPictures && start.Configuration == configuration &&
                         (!avs3 || picture.Order == (intra.Order + distance) % 256) && CompleteDisplay(distance);
            if (closed)
                complete.Add(first, start!);
            first = index;
            intra = picture;
            // 两侧各取一帧作为验证起点，再向外扩展到完整 GOP。即使配置相同也要解码比对。
            start = new(configuration, pts, Continuity: new(prefix, closed, VerificationPictures: 1));
            Array.Fill(displayPts, long.MinValue);
            displayPts[0] = pts;
            previousAnchor = anchor = 0;
            available = 1;
            return true;
        }
        if (distance >= MaxPictures || pts <= displayPts[0])
            return false;
        int display;
        if (avs3)
        {
            // RPL 包含所有保留的参考图像，而不只是当前启用的图像。I 帧的 RPL 为空时清空旧参考，后续图像不能再引用它们。
            if (picture.Order != (intra.Order + distance) % 256 || (picture.References & ~available) != 0)
                return false;
            available = (picture.References << 1) | 1UL;
            display = distance + picture.Display;
        }
        else
        {
            // AVS+ 的 picture_distance 表示显示顺序而非解码顺序。B 帧前后的参考帧都必须在本 GOP 内且已解码。
            display = picture.Display;
            if (picture.Fields != intra.Fields || picture.TopFirst != intra.TopFirst)
                return false;
            if (picture.Type == 1)
            {
                if (display <= anchor || anchor == 0 && !picture.Fields && picture.References != 1)
                    return false;
                previousAnchor = anchor;
                anchor = display;
            }
            else if (display <= previousAnchor || display >= anchor)
                return false;
        }
        if (display is <= 0 or >= MaxPictures || displayPts[display] != long.MinValue)
            return false;
        displayPts[display] = pts;
        return true;
    }

    private bool CompleteDisplay(int count)
    {
        for (var i = 1; i < count; i++)
            if (displayPts[i] <= displayPts[i - 1])
                return false;
        return true;
    }

    private ref readonly Observation PictureAt(int picture) => ref pictures[picture % pictures.Length];

    private TransportGopBoundary? CheckReferenceWindow(int index, int followingCount)
    {
        ref readonly var start = ref PictureAt(index);
        if (start.Configuration is not { } config || start.Picture is not { Display: 0, Rps.FarthestReference: 0 } key ||
            start.Position < 0 || start.Pts <= start.HighestEarlierPts ||
            index > 0 && start.Position <= PictureAt(index - 1).Position)
            return null;

        Span<long> displayPts = stackalloc long[2 * ReferenceDistance + 1];
        displayPts.Fill(long.MinValue);
        displayPts[0] = start.Pts;
        Span<ulong> cleanup = stackalloc ulong[ReferenceDistance + 1];
        cleanup.Clear();
        cleanup[0] = key.Rps.RemovedReferences & ~1UL;
        var previousPosition = start.Position;
        for (var distance = 1; distance <= followingCount; distance++)
        {
            ref readonly var observed = ref PictureAt(index + distance);
            if (observed.Picture is not { RandomAccess: true } picture ||
                picture.Order != (key.Order + distance) % 256 ||
                picture.Rps.FarthestReference > distance || observed.Position <= previousPosition ||
                observed.Pts <= start.Pts)
                return null;
            var displayOrder = distance + picture.Display;
            if (displayOrder <= 0 || displayPts[displayOrder] != long.MinValue)
                return null;
            displayPts[displayOrder] = observed.Pts;
            // 只记录接缝前的参考图像何时被移出解码图像缓冲区（DPB），以便比较拼接前后的清理时机。
            cleanup[distance] = (picture.Rps.RemovedReferences >> distance) & ~1UL;
            previousPosition = observed.Position;
        }
        var lastPts = start.Pts;
        foreach (var pts in displayPts[1..])
        {
            if (pts == long.MinValue)
                continue;
            if (pts <= lastPts)
                return null;
            lastPts = pts;
        }

        // 作为出点时还要检查切点前的重排窗口。若从文件中途开始扫描，不能把未读到的包当作不存在。
        var canEnd = index > 0 && (fromStart || index >= ReferenceDistance);
        for (var distance = 1; canEnd && distance <= Math.Min(index, ReferenceDistance); distance++)
        {
            ref readonly var earlier = ref PictureAt(index - distance);
            if (earlier.Pts == long.MinValue || earlier.Position < 0 || earlier.Position >= start.Position ||
                earlier.Picture is not { } picture || picture.Display >= distance ||
                picture.Order != (key.Order + 256 - distance) % 256)
                canEnd = false;
        }
        var referenceCleanup = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(cleanup)));
        return new(config, start.Pts, Continuity: new(start.SequencePrefix, canEnd, ReferenceDistance + 1,
            (key.Order, referenceCleanup)));
    }

    internal static PacketEndSignature ReadSequencePrefix(ReadOnlySpan<byte> payload)
    {
        var start = VideoBitstream.FindStartCode(payload, 0);
        if (start < 0 || payload.Length - start < 4 || payload[..start].ContainsAnyExcept((byte)0))
            return default;
        // FFmpeg 可能把 B1 附到前一个访问单元，即使它在原 TS 中与下一个 B0 同属一条 PES。
        if (payload[start + 3] == 0xB1)
        {
            var next = VideoBitstream.FindStartCode(payload, start + 4);
            if (next < 0 || !IsSequenceEndPayload(payload[(start + 4)..next]))
                return default;
            start = next;
        }
        return payload.Length - start >= PesPrefixSize && payload[start + 3] == 0xB0
            ? PacketEndSignature.Create(payload.Slice(start, PesPrefixSize)) : default;
    }

    private static bool IsSequenceEndPayload(ReadOnlySpan<byte> payload) =>
        !(payload.Length > 0 && payload[0] == 0x80 ? payload[1..] : payload).ContainsAnyExcept((byte)0);
}
