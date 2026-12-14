using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Media;

namespace TSCutter.FFmpeg.Editing;

internal sealed record TransportGopBoundary(string Configuration, long FirstDisplayPts, bool Open = false,
    bool Rewrite = false, bool VerifyIntra = false, TransportJoinContinuity? Continuity = null);

// 缺少可比对的参考帧状态时，除了连续解码验证接缝，还须验证每个入点能否独立起播。
internal sealed record TransportJoinContinuity(PacketEndSignature SequencePrefix, bool CanEndPreviousRange,
    int VerificationPictures, (int Order, string ReferenceState)? Signature = null)
{
    internal bool VerifyEntry => Signature is null;

    internal TransportJoinDecision Assess(TransportJoinContinuity? outgoing, bool allowVerification)
    {
        if (outgoing is not { CanEndPreviousRange: true } || outgoing.VerifyEntry != VerifyEntry)
            return VerifyEntry
                ? new(0, (JoinerExportError.IncompleteGop, "no verified AVS GOP closes the previous range."))
                : new(0, (JoinerExportError.UnsafeAvs2Splice, "no matching, verified AVS2 boundary closes the previous range."));
        if (Signature is not null && Signature == outgoing.Signature)
            return default;
        if (allowVerification)
            return new(VerificationPictures);
        return VerifyEntry
            ? new(0, (JoinerExportError.VideoVerificationUnavailable, "AVS+ and AVS3 splices require keyframe mode and decoded GOP verification."))
            : new(0, (JoinerExportError.UnsafeAvs2Splice, "cannot verify AVS2 coding order and reference cleanup at the TS splice."));
    }
}

/// <summary>按解码顺序检查 TS 中的完整 GOP。另记最早显示时间，不用前导画面的时间戳和位置覆盖索引中的关键包信息。</summary>
internal sealed class TransportGopProbe(AVCodecID codec, List<ClipFrame> frames)
{
    private int keyIndex = -1;
    private long previousMax = long.MinValue;
    private long maximum = long.MinValue;
    private long firstDisplay;
    private bool trailing;
    private bool open;
    private bool rewrite;
    private bool verifyIntra;
    private int sliceType;
    private string? configuration;

    public void Invalidate() => configuration = null;

    public void Observe(ReadOnlySpan<byte> data, bool corrupt)
    {
        var frame = frames[^1];
        if (frame.KeyFrame)
        {
            Complete();
            keyIndex = frames.Count - 1;
            previousMax = maximum;
            firstDisplay = frame.Pts;
            trailing = open = verifyIntra = false;
            rewrite = frame.RecoveredHevcPesPosition.HasValue;
            sliceType = -1;
            configuration = codec == AVCodecID.AV_CODEC_ID_MPEG2VIDEO ? Mpeg2Configuration(data) : NalConfiguration(data);
        }
        else if (configuration is not null)
        {
            var key = frames[keyIndex];
            if (frame.Pts == key.Pts)
                Invalidate();
            else if (frame.Pts > key.Pts)
                trailing = true;
            else
            {
                if (trailing || !ValidLeading(data))
                    Invalidate();
                firstDisplay = Math.Min(firstDisplay, frame.Pts);
            }
        }
        maximum = Math.Max(maximum, frame.Pts);
        if (corrupt)
            Invalidate();
    }

    public void Complete()
    {
        if (configuration is null || firstDisplay <= previousMax)
            return;
        frames[keyIndex] = frames[keyIndex] with
        {
            TransportGop = new(configuration, firstDisplay, open, rewrite, verifyIntra)
        };
    }

    private bool ValidLeading(ReadOnlySpan<byte> data)
    {
        // H.264 的参考 B 帧不能直接丢弃。普通 I 帧作为入点时，还须在重编号后解码并逐帧比对。
        if (codec == AVCodecID.AV_CODEC_ID_H264)
            return verifyIntra;
        if (!LeadingPicture.CanDrop(codec, data, []))
            return false;
        if (codec == AVCodecID.AV_CODEC_ID_MPEG2VIDEO)
            return VideoBitstream.ReadMpeg2(data).PictureType == 3;
        if (sliceType == 20)
            return false;
        // IDR_W_RADL 后的前导画面只能是 RADL，不能是 RASL。以 CRA 为入点时则丢弃前导画面，保留 CRA 画面。
        if (sliceType == 19)
            foreach (var range in VideoBitstream.EnumerateNals(data, 0))
                if (VideoBitstream.NalType(data[range], true) is 8 or 9)
                    return false;
        return true;
    }

    private string? Mpeg2Configuration(ReadOnlySpan<byte> data)
    {
        var picture = VideoBitstream.ReadMpeg2(data);
        var sequence = VideoBitstream.ReadMpeg2Sequence(data);
        if (picture.PictureType != 1 || sequence is null || picture.ClosedGop is null && !sequence.LowDelay)
            return null;
        open = rewrite = picture.ClosedGop == false && !sequence.LowDelay;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(sequence.Header);
        if (sequence.Extension is { } extension)
            hash.AppendData(extension);
        if (sequence.Display is { } display)
            hash.AppendData(display);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private string? NalConfiguration(ReadOnlySpan<byte> data)
    {
        var hevc = codec == AVCodecID.AV_CODEC_ID_HEVC;
        var configuration = new SortedSet<string>(StringComparer.Ordinal);
        var groups = 0;
        foreach (var range in VideoBitstream.EnumerateNals(data, 0))
        {
            var nal = data[range];
            var type = VideoBitstream.NalType(nal, hevc);
            if (hevc ? type <= 31 : type is >= 1 and <= 5)
            {
                if (groups != (hevc ? 7 : 6) || sliceType >= 0 && sliceType != type)
                    return null;
                if (hevc)
                {
                    if (type is not (19 or 20 or 21) || nal.Length < 3 || (nal[1] & 7) == 0)
                        return null;
                    var firstSlice = (nal[2] & 0x80) != 0;
                    if (firstSlice != (sliceType < 0))
                        return null;
                    open = type == 21;
                    rewrite |= open || (nal[2] & 0x40) != 0;
                }
                else if (type != 5)
                {
                    if (type != 1 || sliceType < 0 && !H264Splice.IsIntraPicture(data, 0))
                        return null;
                    open = rewrite = verifyIntra = true;
                }
                sliceType = type;
                continue;
            }
            var order = VideoBitstream.ParameterSetOrder(type, hevc);
            if (order < 0)
                continue;
            if (sliceType >= 0)
                return null;
            groups |= 1 << order;
            configuration.Add(Convert.ToHexString(SHA256.HashData(nal)));
        }
        return sliceType >= 0 ? string.Join(':', configuration) : null;
    }
}
