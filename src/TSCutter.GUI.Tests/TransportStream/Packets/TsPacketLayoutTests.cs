using Xunit;
using TSCutter.GUI.Models.TransportStream.Analysis;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Utils.TransportStream.Packets;

namespace TSCutter.GUI.Tests.TransportStream.Packets;

public sealed class TsPacketLayoutTests
{
    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 17)]
    [InlineData(8, 0)]
    [InlineData(8, 17)]
    public void RepeatedSyncBytesInArrivalHeadersDoNotChangePacketOffsets(int packetCount, int prefix)
    {
        var data = CreatePackets(packetCount, prefix);
        using var input = new MemoryStream(data);
        input.Position = 7;
        var layout = TsPacketLayout.Detect(input);
        Assert.True(layout.IsM2ts);
        Assert.Equal(prefix, layout.PacketOffset);
        Assert.Equal(7, input.Position);
        if (packetCount >= TsPacketLayout.SyncProbePacketCount)
            Assert.Equal(prefix, layout.FindPacketSync(data));
    }

    [Fact]
    public void InvalidStrideOrPrefixCannotProduceASyncPoint()
    {
        byte[] data = [TsPacket.SyncByte];
        Assert.Equal(-1, default(TsPacketLayout).FindPacketSync(data));
        Assert.Equal(-1, TsPacket.FindSync(data, 1 << 30));
        Assert.Equal(-1, TsPacket.FindSync(data, TsPacket.Size, -1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void DetectInsideFinalM2tsPacketKeepsItsFourBytePrefix(int packets)
    {
        using var input = new MemoryStream(CreatePackets(packets, 0));
        var lastSync = input.Length - TsPacket.Size;
        var layout = TsPacketLayout.Detect(input, startPosition: lastSync);
        Assert.True(layout.IsM2ts);
        Assert.False(layout.IsAligned(lastSync));
    }

    [Fact]
    public async Task DamagedFirstM2tsHeaderIsStillIncludedInDiagnostics()
    {
        var path = Path.Combine(Path.GetTempPath(), $"m2ts-header-{Guid.NewGuid():N}.m2ts");
        try
        {
            var data = CreatePackets(8, 0);
            for (var index = 0; index < 8; index++)
                data.AsSpan(index * TsPacketLayout.M2tsPacketSize, TsPacketLayout.M2tsHeaderSize).Clear();
            data[TsPacketLayout.M2tsHeaderSize + 3] = 0;
            await File.WriteAllBytesAsync(path, data);
            using var input = new MemoryStream(data);
            Assert.Equal(0, TsPacketLayout.Detect(input).PacketOffset);
            var result = await new TsStreamAnalyzer().AnalyzeAsync(path);
            Assert.Equal(8, result.PacketCount);
            Assert.Contains(result.Events, item => item.Type == TsCheckEventType.InvalidPacketHeader);
        }
        finally { File.Delete(path); }
    }

    /// <summary>MP4、MKV 的数据中碰巧有按 TS 包长重复的同步字节时，按文件头判断，不当作 TS。</summary>
    [Theory]
    [InlineData("1A45DFA3A342868101")]
    [InlineData("000000206674797069736F6D00000200")]
    public void SyncBytesInsideOtherContainersAreNotTransportStreams(string header)
    {
        foreach (var length in new[] { 2_000, 200_000 })
        {
            var data = new byte[length];
            // 文件末尾与中间各有一处。
            for (var index = 0; index < 4; index++)
                data[length - 1 - 188 - index * 188] = data[600 + index * 188] = 0x47;
            using var input = new MemoryStream(data);
            Assert.Equal(188, TsPacketLayout.Detect(input).PacketSize);
            Convert.FromHexString(header).CopyTo(data, 0);
            foreach (var start in new long[] { 0, 500 })
                Assert.Equal(default, TsPacketLayout.Detect(input, startPosition: start));
            Assert.Equal(0, input.Position);
        }
    }

    private static byte[] CreatePackets(int packetCount, int prefix)
    {
        var data = new byte[prefix + packetCount * TsPacketLayout.M2tsPacketSize];
        var layout = TsPacketLayout.FromPacketOffset(TsPacketLayout.M2tsPacketSize, prefix);
        for (var index = 0; index < packetCount; index++)
        {
            var offset = prefix + index * layout.PacketSize;
            data[offset] = 0xC0;
            data[offset + 1] = 0x47;
            data[offset + 2] = (byte)(0x73 + index);
            var packet = layout.GetPacketBody(data.AsSpan(), offset);
            packet.Fill(0xFF);
            packet[0] = 0x47;
            packet[1] = 0x01;
            packet[2] = 0x00;
            packet[3] = (byte)(0x10 | index);
        }
        return data;
    }
}
