using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using TSCutter.Core.IO;

namespace TSCutter.Core.Discs;

/// <summary>
/// 确认光盘文件夹内容未变的指纹：按相对路径排序，结构文件（IFO、MPLS、CLPI 等）计入全部内容，VOB、M2TS 计入长度与首尾各一块。
/// 备份的结构文件和附加数据不影响标题内容，不参与计算；路径不区分大小写，复制到其他系统后仍然一致。
/// </summary>
public static class DiscFingerprint
{
    private const int ChunkSize = 8192;
    /// <summary>单个结构文件的读取上限；正常光盘远小于此值，更大的文件与视频文件一样只取首尾。</summary>
    private const long FullReadLimit = 16 * 1024 * 1024;

    /// <summary>返回参与计算的文件总长度与指纹。没有对应的光盘结构时抛出 <see cref="DirectoryNotFoundException"/>。</summary>
    public static (long Length, string Fingerprint) Compute(string root, DiscKind kind)
    {
        var structure = Path.Combine(root, kind == DiscKind.Dvd ? "VIDEO_TS" : "BDMV");
        var files = Directory.EnumerateFiles(structure, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
            })
            .Select(path => (Path: path, Name: Path.GetRelativePath(structure, path).Replace('\\', '/').ToUpperInvariant()))
            .Where(file => IsIncluded(file.Name))
            .OrderBy(file => file.Name, StringComparer.Ordinal);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number = stackalloc byte[8];
        var buffer = new byte[ChunkSize];
        long total = 0;
        foreach (var file in files)
        {
            using var stream = MediaFileUtil.OpenRead(file.Path, ChunkSize, FileOptions.RandomAccess);
            var length = stream.Length;
            total += length;
            hash.AppendData(Encoding.UTF8.GetBytes(file.Name + "\n"));
            BinaryPrimitives.WriteInt64LittleEndian(number, length);
            hash.AppendData(number);
            if (length <= FullReadLimit && !IsVideo(file.Name))
            {
                for (var remaining = length; remaining > 0;)
                    remaining -= Append(stream, (int)Math.Min(ChunkSize, remaining));
                continue;
            }
            var count = (int)Math.Min(ChunkSize, length);
            Append(stream, count);
            stream.Position = length - count;
            Append(stream, count);
        }
        return (total, Convert.ToHexString(hash.GetHashAndReset()));

        int Append(Stream stream, int count)
        {
            stream.ReadExactly(buffer.AsSpan(0, count));
            hash.AppendData(buffer.AsSpan(0, count));
            return count;
        }
    }

    private static bool IsIncluded(string name) => !name.StartsWith("BACKUP/", StringComparison.Ordinal) &&
        (IsVideo(name) || Path.GetExtension(name) is ".IFO" or ".BDMV" or ".MPLS" or ".CLPI");

    private static bool IsVideo(string name) => Path.GetExtension(name) is ".VOB" or ".M2TS";
}
