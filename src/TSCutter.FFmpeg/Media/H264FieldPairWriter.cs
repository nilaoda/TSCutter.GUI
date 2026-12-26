using System;
using System.Collections.Generic;
using System.IO;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 向 FFmpeg 复用器写包，写成 MP4、MOV、MKV 等封装时让 H.264 场编码画面一帧一个样本。TS 中这样的一帧是两个包，
/// 原样写入会成为两个各占半帧时长的样本：文件记录的帧率加倍，与重编码的整帧接在一起时还会变成可变帧率。
/// 互补的两场接成一个样本，时间戳与标记取自第一场，压缩数据不变；没有第二场的单场、帧画面（逐行、MBAFF）
/// 和其他轨道原样写出。TS、M2TS 的两场仍各自成包。
/// </summary>
internal sealed unsafe class H264FieldPairWriter : IDisposable
{
    private const int HeaderBytes = 4096;
    private readonly AVFormatContext* output;
    private readonly Track?[] tracks;
    private readonly List<H264Splice.Mmco> scratch = [];

    /// <summary>在输出轨道建立之后创建：参数集取自输出轨道的附加数据，此后随带内参数集更新。</summary>
    public H264FieldPairWriter(AVFormatContext* output, string container)
    {
        this.output = output;
        tracks = new Track?[output->nb_streams];
        if (!RemuxContainers.IsValid(container))
            return;
        for (var index = 0; index < tracks.Length; index++)
        {
            var codec = output->streams[index]->codecpar;
            if (codec->codec_id == AVCodecID.AV_CODEC_ID_H264)
                tracks[index] = new Track(new ReadOnlySpan<byte>(codec->extradata, codec->extradata_size));
        }
    }

    /// <summary>写出一个包，返回后包为空。第一场先留下，等到同一轨道的下一个包时写出。</summary>
    public void Write(AVPacket* packet)
    {
        if (tracks[packet->stream_index] is not { } track)
        {
            Mux(packet);
            return;
        }
        var data = new ReadOnlySpan<byte>(packet->data, packet->size);
        var picture = ReadPicture(data, track);
        if (picture is { } current && H264Splice.IsSecondField(current, ref track.FirstField))
        {
            AVPacket* first = track.Held;
            var size = first->size;
            FFmpegException.Check(FF.av_grow_packet(first, packet->size));
            data.CopyTo(new Span<byte>(first->data + size, packet->size));
            // 换算到输出时间基时各自取整，按第二场的终点计算才与下一帧相接。
            first->duration = first->pts != FF.AV_NOPTS_VALUE && packet->pts > first->pts
                ? packet->pts + packet->duration - first->pts
                : first->duration + packet->duration;
            FF.av_packet_unref(packet);
            Mux(first);
            return;
        }
        Flush(track);
        if (picture is not { Field: true })
        {
            Mux(packet);
            return;
        }
        track.FirstField = picture;
        FF.av_packet_move_ref(track.Held, packet);
    }

    /// <summary>
    /// 参数集与首个切片头都在包的开头。Annex B 要扫描到切片结尾才能分出一个 NAL，因此先只看开头一段；
    /// 前面的 SEI 过长、没有读到切片时再看整个包。参数集都声明为逐行时没有场画面，不解析切片。
    /// </summary>
    private H264Splice.PictureInfo? ReadPicture(ReadOnlySpan<byte> data, Track track)
    {
        var head = track.LengthSize == 0 && data.Length > HeaderBytes ? data[..HeaderBytes] : data;
        if (!track.Sets.AllowsFields && !ReadSps(head, track))
            return null;
        return H264Splice.ReadPicture(head, track.LengthSize, track.Sets, scratch) ??
               (head.Length < data.Length ? H264Splice.ReadPicture(data, 0, track.Sets, scratch) : null);
    }

    /// <summary>录像中途可能从逐行变为隔行：读取画面之前的带内参数集，返回此后是否可能有场画面。</summary>
    private static bool ReadSps(ReadOnlySpan<byte> data, Track track)
    {
        try
        {
            foreach (var range in VideoBitstream.EnumerateNals(data, track.LengthSize))
            {
                var nal = data[range];
                var type = VideoBitstream.NalType(nal, hevc: false);
                if (type is 1 or 5)
                    break;
                if (VideoBitstream.IsSps(type, hevc: false))
                    track.Sets.Add(nal);
            }
        }
        catch (InvalidDataException) { }
        return track.Sets.AllowsFields;
    }

    /// <summary>写出留下的单场。片段结束和写文件尾之前调用，不同片段的场不会接在一起。</summary>
    public void Flush()
    {
        foreach (var track in tracks)
            if (track is not null)
                Flush(track);
    }

    private void Flush(Track track)
    {
        track.FirstField = null;
        AVPacket* held = track.Held;
        if (held->size > 0)
            Mux(held);
    }

    private void Mux(AVPacket* packet) => FFmpegException.Check(FF.av_interleaved_write_frame(output, packet));

    public void Dispose()
    {
        foreach (var track in tracks)
            track?.Held.Dispose();
    }

    private sealed class Track
    {
        public readonly H264Splice.ParameterSets Sets = new();
        public readonly int LengthSize;
        public readonly Packet Held = new();
        public H264Splice.PictureInfo? FirstField;

        public Track(ReadOnlySpan<byte> extradata)
        {
            var nals = new List<byte[]>();
            LengthSize = VideoBitstream.ReadParameterSets(extradata, hevc: false, nals);
            Sets.AddAll(nals);
        }
    }
}
