using System.Buffers.Binary;
using System.IO.Compression;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.CLI;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>关键帧剪辑、智能剪辑与媒体混流保留封面图片：MP4 写入封面字段，MKV 写成附件，都不会变成普通视频轨。</summary>
[Collection("Media file access")]
public sealed class CoverArtExportTests
{
    [NativeMediaTheory("remux")]
    [InlineData("jpg", "mkv")]
    [InlineData("png", "mkv")]
    [InlineData("bmp", "mkv")]
    [InlineData("jpg", "mp4")]
    [InlineData("png", "mp4")]
    [InlineData("bmp", "mp4")]
    public async Task EveryExportKeepsTheCover(string kind, string container)
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-cover-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.mp4");
            var picture = await CreateSourceAsync(source, kind);
            string[][] commands =
            [
                ["cut", source, "--range", "0:4"],
                ["cut", source, "--range", "0:2", "--range", "4:6"],
                ["cut", source, "--range", "1.1:4.9", "--frame-accurate"],
                ["remux", "-i", source]
            ];
            for (var index = 0; index < commands.Length; index++)
            {
                var output = Path.Combine(directory.FullName, $"{index}.{container}");
                await RunAsync([.. commands[index], "-o", output]);
                AssertCover(output, kind, container, picture);
                // 输出的文件再剪一次，封面仍然保留。
                var again = Path.Combine(directory.FullName, $"{index}-again.mkv");
                await RunAsync(["cut", output, "--range", "0:1", "-o", again]);
                AssertCover(again, kind, "mkv", picture);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task RunAsync(string[] args) =>
        Assert.Equal(0, await CommandLine.RunAsync([.. args, "--format", "json"], CancellationToken.None));

    private static unsafe void AssertCover(string path, string kind, string container, byte[] picture)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        Assert.Single(input.Streams, stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO && !stream.IsAttachedPicture);
        // FFmpeg 读取 MKV 时不把 BMP 附件当作封面，图片在附件数据中。
        var attachment = container == "mkv" && kind == "bmp";
        AVStream* cover = Assert.Single(input.Streams, stream => attachment
            ? stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_ATTACHMENT : stream.IsAttachedPicture);
        Assert.Equal(picture, attachment
            ? new ReadOnlySpan<byte>(cover->codecpar->extradata, cover->codecpar->extradata_size).ToArray()
            : new ReadOnlySpan<byte>(cover->attached_pic.data, cover->attached_pic.size).ToArray());
        if (container != "mkv")
            return;
        MediaStream stream = input.Streams[cover->index];
        Assert.True(stream.Metadata.TryGetValue("filename", out var name));
        Assert.Equal("cover." + kind, name);
        Assert.True(stream.Metadata.TryGetValue("mimetype", out var mime));
        Assert.Equal(kind == "jpg" ? "image/jpeg" : "image/" + kind, mime);
    }

    /// <summary>把 cover.mp4 中的 JPEG 封面原位换成指定格式的图片，长度不足处补零；返回封面数据。</summary>
    private static async Task<byte[]> CreateSourceAsync(string path, string kind)
    {
        // 去掉字幕：mov_text 不能直接写入 MKV。
        await RunAsync(["remux", "-i", Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "cover.mp4"),
            "--track", "0:0", "--track", "0:1", "--track", "0:5", "-o", path]);
        var data = await File.ReadAllBytesAsync(path);
        // covr 中的 data：长度、类型名、图片类型、区域，之后是图片。
        var box = data.AsSpan().LastIndexOf("covr"u8) + 4;
        var size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(box)) - 16;
        var picture = data.AsSpan(box + 16, size);
        if (kind != "jpg")
        {
            var replacement = kind == "png" ? Png() : Bmp();
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(box + 8), kind == "png" ? 14 : 27);
            picture.Clear();
            replacement.CopyTo(picture);
        }
        var result = picture.ToArray();
        await File.WriteAllBytesAsync(path, data);
        return result;
    }

    private static byte[] Png()
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write([0, 255, 0, 0, 0, 255, 0, 0, 0, 0, 255, 255, 255, 255]);
        return [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10,
            .. Chunk("IHDR"u8, [0, 0, 0, 2, 0, 0, 0, 2, 8, 2, 0, 0, 0]), .. Chunk("IDAT"u8, compressed.ToArray()), .. Chunk("IEND"u8, [])];

        static byte[] Chunk(ReadOnlySpan<byte> type, byte[] content)
        {
            var chunk = new byte[12 + content.Length];
            BinaryPrimitives.WriteInt32BigEndian(chunk, content.Length);
            type.CopyTo(chunk.AsSpan(4));
            content.CopyTo(chunk, 8);
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + content.Length), Crc(chunk.AsSpan(4, 4 + content.Length)));
            return chunk;
        }

        static uint Crc(ReadOnlySpan<byte> bytes)
        {
            var crc = uint.MaxValue;
            foreach (var value in bytes)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++)
                    crc = crc >> 1 ^ ((crc & 1) == 0 ? 0 : 0xEDB88320);
            }
            return ~crc;
        }
    }

    private static byte[] Bmp()
    {
        var data = new byte[70];
        "BM"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(2), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), 2);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22), 2);
        data[26] = 1;
        data[28] = 24;
        data[54] = 255;
        return data;
    }
}
