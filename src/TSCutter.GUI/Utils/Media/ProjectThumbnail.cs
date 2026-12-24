using System;
using System.IO;
using Avalonia.Media.Imaging;

namespace TSCutter.GUI.Utils.Media;

/// <summary>工程与剪辑点文件中的片段缩略图，以 JPEG 保存。</summary>
internal static class ProjectThumbnail
{
    /// <summary>复制位图，供后台编码；编辑器可随时释放原位图。</summary>
    public static Bitmap? Copy(Bitmap? bitmap) => bitmap is null ? null :
        ImageUtil.CreateThumbnail(bitmap, bitmap.PixelSize.Width, bitmap.PixelSize.Height);

    public static byte[]? Encode(Bitmap? bitmap)
    {
        if (bitmap is null)
            return null;
        using var stream = new MemoryStream();
        ImageUtil.SaveAsJpeg(bitmap, stream, quality: 80);
        return stream.ToArray();
    }

    public static Bitmap? Decode(byte[]? jpeg)
    {
        if (jpeg is null)
            return null;
        try
        {
            using var stream = new MemoryStream(jpeg, writable: false);
            return new Bitmap(stream);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Unable to restore project thumbnail: {exception.Message}");
            return null;
        }
    }
}
