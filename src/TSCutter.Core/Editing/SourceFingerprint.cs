using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace TSCutter.Core.Editing;

/// <summary>
/// 工程与剪辑点文件用来确认素材未变的指纹：对前 <c>prefixLength</c> 字节抽样（16 MiB 以内全读，否则均匀取 32 块），
/// 再加上各锚点附近的一块，连同偏移一起计算 SHA-256，返回大写十六进制。
/// </summary>
public static class SourceFingerprint
{
    private const int ChunkSize = 8192;
    private const int SampleCount = 32;
    private const long FullReadLimit = 16 * 1024 * 1024;

    /// <summary><paramref name="stream"/> 须可定位且不短于 <paramref name="prefixLength"/>。</summary>
    public static string Compute(Stream stream, long prefixLength, IReadOnlyList<long> anchors)
    {
        if (stream.Length < prefixLength)
            throw new InvalidDataException("The source file is shorter than the recorded length.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(number, prefixLength);
        hash.AppendData(number);
        var buffer = new byte[ChunkSize];
        var availableChunks = Math.Max(1,
            prefixLength == 0 ? 0 : 1 + (prefixLength - 1) / ChunkSize);
        var chunkCount = prefixLength <= FullReadLimit
            ? availableChunks : Math.Min(SampleCount, availableChunks);
        for (var index = 0; index < chunkCount; index++)
        {
            var offset = prefixLength <= FullReadLimit
                ? (long)index * ChunkSize : chunkCount == 1 ? 0 :
                (prefixLength - Math.Min(ChunkSize, prefixLength)) * index / (chunkCount - 1);
            var count = (int)Math.Min(ChunkSize, prefixLength - offset);
            BinaryPrimitives.WriteInt64LittleEndian(number, offset);
            hash.AppendData(number);
            stream.Position = offset;
            stream.ReadExactly(buffer.AsSpan(0, count));
            hash.AppendData(buffer.AsSpan(0, count));
        }
        foreach (var anchor in anchors)
        {
            var count = (int)Math.Min(ChunkSize, prefixLength);
            var offset = Math.Clamp(anchor - count / 2, 0, prefixLength - count);
            BinaryPrimitives.WriteInt64LittleEndian(number, offset);
            hash.AppendData(number);
            stream.Position = offset;
            stream.ReadExactly(buffer.AsSpan(0, count));
            hash.AppendData(buffer.AsSpan(0, count));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
