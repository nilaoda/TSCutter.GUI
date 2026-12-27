using System;
using System.Collections.Generic;
using System.IO;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Editing;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 按关键帧合并多段时，改写同一视频轨道各段的包，使解码器在接缝处按顺序显示全部画面。
/// H.264 接续前一段的画面编号（<see cref="H264SeamNumbering"/>）；HEVC 把段首的 CRA 改为 BLA，从此处重新开始编号。
/// 段首是 IDR 时包不变。
/// </summary>
internal sealed unsafe class VideoSeamRewriter
{
    private readonly H264SeamNumbering? numbering;
    private int lengthSize;
    private bool first = true;
    private bool segmentStart;
    private bool segmentHasPackets = true;

    /// <summary>有切片头被改写。</summary>
    public bool Rewrote { get; private set; }

    private VideoSeamRewriter(bool hevc) => numbering = hevc ? null : new H264SeamNumbering();

    /// <summary>其他编码不需要改写，返回 null。</summary>
    public static VideoSeamRewriter? Create(AVCodecID codec) => codec switch
    {
        AVCodecID.AV_CODEC_ID_H264 => new VideoSeamRewriter(hevc: false),
        AVCodecID.AV_CODEC_ID_HEVC => new VideoSeamRewriter(hevc: true),
        _ => null
    };

    /// <summary>开始一段；包的格式与参数集取自来源轨道的附加数据。</summary>
    public void BeginSegment(AVCodecParameters* source)
    {
        var nals = new List<byte[]>();
        lengthSize = VideoBitstream.ReadParameterSets(
            new ReadOnlySpan<byte>(source->extradata, source->extradata_size), hevc: numbering is null, nals);
        segmentStart = !first;
        first = false;
        // 前一段没有经过这里（如重新编码）时，不知道解码器的状态。
        if (!segmentHasPackets)
            numbering?.Forget();
        segmentHasPackets = false;
        numbering?.AddParameterSets(nals);
        numbering?.BeginSegment();
    }

    /// <summary>按写出顺序处理一个包，需要时就地改写。NAL 不完整的包原样保留。</summary>
    public void Process(AVPacket* packet)
    {
        segmentHasPackets = true;
        try
        {
            if (numbering is not null)
                Renumber(packet, numbering);
            else if (segmentStart)
            {
                FFmpegException.Check(FF.av_packet_make_writable(packet));
                var data = new Span<byte>(packet->data, packet->size);
                Rewrote |= VideoBitstream.Contains(data, lengthSize, true, type => type == 21);
                VideoBitstream.ConvertCraToBla(data, lengthSize);
            }
        }
        catch (InvalidDataException) { }
        segmentStart = false;
    }

    private void Renumber(AVPacket* packet, H264SeamNumbering numbers)
    {
        if (numbers.MayRewrite)
            FFmpegException.Check(FF.av_packet_make_writable(packet));
        var data = new Span<byte>(packet->data, packet->size);
        Span<byte> head = stackalloc byte[H264SeamNumbering.RewrittenHeadBytes];
        List<(int Start, int Length, int Consumed, byte[] Head)>? resized = null;
        foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
        {
            var nal = data[range];
            if (!numbers.Read(nal, head, out var consumed, out var written))
                continue;
            Rewrote = true;
            if (written == consumed)
                head[..written].CopyTo(nal);
            else
                (resized ??= []).Add((range.Start.Value, nal.Length, consumed, head[..written].ToArray()));
        }
        if (resized is null)
            return;

        // 防竞争字节增减后 NAL 长度变化，重组整个包。
        using var output = new MemoryStream(data.Length + resized.Count * 4);
        var position = 0;
        foreach (var (start, length, consumed, rewritten) in resized)
        {
            output.Write(data[position..(start - lengthSize)]);
            var size = length - consumed + rewritten.Length;
            for (var index = lengthSize - 1; index >= 0; index--)
                output.WriteByte((byte)(size >> (index * 8)));
            output.Write(rewritten);
            position = start + consumed;
        }
        output.Write(data[position..]);
        RemuxExportService.ReplaceData(packet, output.ToArray());
    }
}
