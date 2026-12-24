using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 补写 MOV 音轨的语言。FFmpeg 写 MOV 时只使用 Macintosh 语言编号，编号表中没有的语言（如普通话、粤语）记为未指定；
/// QuickTime 格式也允许在同一字段中写三字母代码。
/// </summary>
internal static unsafe class MovAudioLanguages
{
    private const ushort Unspecified = 0x7FFF;

    /// <summary>写完文件尾后，按输出顺序取得各音轨的语言；没有数据的音轨不在文件中。其他容器或没有音轨时为空。</summary>
    public static IReadOnlyList<string?> Collect(AVFormatContext* output, string container)
    {
        var languages = new List<string?>();
        if (container != "mov")
            return languages;
        for (var i = 0; i < output->nb_streams; i++)
        {
            var stream = output->streams[i];
            if (stream->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO || stream->nb_frames == 0)
                continue;
            var tag = FF.av_dict_get(stream->metadata, "language", null, 0);
            languages.Add(tag == null ? null : Marshal.PtrToStringUTF8((IntPtr)tag->value));
        }
        return languages;
    }

    /// <summary>把记为未指定的语言改为 <paramref name="languages"/> 中的代码；音轨数量不符时不改动文件。</summary>
    public static void Write(Stream file, IReadOnlyList<string?> languages)
    {
        var fields = new List<long>();
        foreach (var movie in Atoms(file, 0, file.Length, "moov"))
        foreach (var track in Atoms(file, movie.Start, movie.End, "trak"))
        foreach (var media in Atoms(file, track.Start, track.End, "mdia"))
        {
            var handler = Atoms(file, media.Start, media.End, "hdlr").FirstOrDefault();
            var header = Atoms(file, media.Start, media.End, "mdhd").FirstOrDefault();
            if (handler.End - handler.Start < 12 || header.End - header.Start < 24 ||
                Encoding.ASCII.GetString(Read(file, handler.Start + 8, 4)) != "soun")
                continue;
            // 版本 1 的时间与时长是 64 位。
            fields.Add(header.Start + (Read(file, header.Start, 1)[0] == 1 ? 32 : 20));
        }
        if (fields.Count != languages.Count)
            return;
        foreach (var (field, language) in fields.Zip(languages))
        {
            if (!AudioTrackLanguages.IsCode(language) || language == "und" ||
                BinaryPrimitives.ReadUInt16BigEndian(Read(file, field, 2)) != Unspecified)
                continue;
            var packed = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(packed,
                (ushort)((language![0] - 0x60) << 10 | (language[1] - 0x60) << 5 | (language[2] - 0x60)));
            file.Position = field;
            file.Write(packed);
        }
    }

    private static IEnumerable<(long Start, long End)> Atoms(Stream file, long start, long end, string type)
    {
        while (start + 8 <= end)
        {
            var head = Read(file, start, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(head);
            var body = start + 8;
            if (size == 1 && start + 16 <= end)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(Read(file, body, 8));
                body += 8;
            }
            else if (size == 0)
                size = end - start;
            if (size < body - start || size > end - start)
                yield break;
            if (Encoding.ASCII.GetString(head, 4, 4) == type)
                yield return (body, start + size);
            start += size;
        }
    }

    private static byte[] Read(Stream file, long position, int count)
    {
        var data = new byte[count];
        file.Position = position;
        file.ReadExactly(data);
        return data;
    }
}
