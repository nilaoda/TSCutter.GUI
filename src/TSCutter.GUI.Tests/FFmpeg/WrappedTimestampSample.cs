namespace TSCutter.GUI.Tests.FFmpeg;

/// <summary>
/// 由 TS 素材生成时间戳跨过 33 位回绕的副本：全部 PTS、DTS 与 PCR 平移同一个值（按 33 位取模），
/// 字节位置、画面与相对时间都不变，只有回绕点落在指定位置。
/// </summary>
internal static class WrappedTimestampSample
{
    private const long Wrap = 1L << 33;

    /// <summary>
    /// 写出 <paramref name="source"/> 的副本，使其时间轴原点（首个关键包的 PTS）距回绕点 <paramref name="beforeWrap"/>
    /// 个 90 kHz 单位：原点之后 <paramref name="beforeWrap"/> 处的时间戳回到 0。
    /// </summary>
    internal static void Write(string source, string output, long beforeWrap)
    {
        long origin;
        using (var index = MediaClipIndex.Open(source))
            origin = index.OriginPts;
        var shift = Wrap - beforeWrap - origin;
        var data = File.ReadAllBytes(source);
        for (var position = 0; position + TsPacket.Size <= data.Length; position += TsPacket.Size)
        {
            var packet = data.AsSpan(position, TsPacket.Size);
            TsTimestampFieldCodec.RewritePcr(packet, shift);
            TsTimestampFieldCodec.RewritePesTimestamps(packet, shift);
        }
        File.WriteAllBytes(output, data);
    }
}
