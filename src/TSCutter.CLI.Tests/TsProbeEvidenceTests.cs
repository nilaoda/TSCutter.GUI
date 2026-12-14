using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using Xunit;
using Xunit.Abstractions;
using static TSCutter.CLI.Tests.FilterTestPackets;

namespace TSCutter.CLI.Tests;

public sealed class TsProbeEvidenceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(188, 17, 40)]
    [InlineData(192, 4, 40)]
    [InlineData(192, 4, 3)]
    [InlineData(204, 65_217, 40)]
    public void SustainedHeadersConfirmContentAndPreserveOffsets(int size, int sync, int packetCount)
    {
        var bytes = new byte[sync + size * packetCount];
        if (sync > 65_000)
            for (var index = 0; index < 4; index++)
                Packet(300, false).CopyTo(bytes, index * 188);
        for (var index = 0; index < packetCount; index++)
            Packet(256, false).CopyTo(bytes, sync + index * size);
        // 损坏第一个包头不改变已确认步长对应的文件起点。
        bytes[sync + 3] = 0;
        using var input = new MemoryStream(bytes);
        input.Position = 3;
        var expected = new TsPacketLayout(size, sync);
        Assert.Equal(expected, TsScramblingDetector.ProbeLayout(input));
        Assert.Equal(3, input.Position);
        var evidence = TsScramblingDetector.ProbeDetails(input);
        Assert.True(evidence.IsTransportStream);
        Assert.Equal(expected, evidence.Summary.Layout);
        Assert.Equal(3, input.Position);
    }

    [Fact]
    public void LayoutProbeStopsAfterTheFirstBufferOfClearTransportStream()
    {
        var packetCount = TsScramblingDetector.MaximumProbeBytes / TsPacket.Size + 1;
        var bytes = new byte[packetCount * TsPacket.Size];
        Section(0, Pat((1, 4096)), 0).CopyTo(bytes, 0);
        Section(4096, Pmt(1, 0, 256, (0x1B, 256)), 0).CopyTo(bytes, TsPacket.Size);
        var packet = Packet(256, false);
        for (var index = 2; index < packetCount; index++)
            packet.CopyTo(bytes, index * TsPacket.Size);

        using var layoutInput = new CountedInput(bytes) { Position = 3 };
        using var detailsInput = new CountedInput(bytes) { Position = 3 };
        var layout = TsScramblingDetector.ProbeLayout(layoutInput);
        var details = TsScramblingDetector.ProbeDetails(detailsInput);
        output.WriteLine($"Layout probe: {layoutInput.BytesRead} bytes. Detailed probe: {detailsInput.BytesRead} bytes.");

        Assert.Equal(new TsPacketLayout(TsPacket.Size, 0), layout);
        Assert.Equal(layout, details.Summary.Layout);
        Assert.True(details.IsTransportStream);
        Assert.False(details.Summary.HasScrambledPackets);
        Assert.InRange(layoutInput.BytesRead, TsScramblingDetector.ProbeBufferBytes, TsScramblingDetector.ProbeBufferBytes + 16);
        Assert.InRange(detailsInput.BytesRead, TsScramblingDetector.MaximumProbeBytes, TsScramblingDetector.MaximumProbeBytes + 16);
        Assert.Equal(3, layoutInput.Position);
        Assert.Equal(3, detailsInput.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsolatedSyncRunsDoNotProveAContainerIsTs(bool validHeaders)
    {
        var bytes = new byte[65_536];
        for (var index = 0; index < 4; index++)
        {
            var packet = Packet(256, false);
            if (!validHeaders)
                packet[3] = 0;
            packet.CopyTo(bytes, 123 + index * 188);
        }
        using var input = new MemoryStream(bytes);
        Assert.Equal(default(TsPacketLayout), TsScramblingDetector.ProbeLayout(input));
        Assert.False(TsScramblingDetector.ProbeDetails(input).IsTransportStream);
    }

    [Fact]
    public void ContainerHeaderWinsOverEmbeddedValidTransportPackets()
    {
        var bytes = Enumerable.Range(0, 40).SelectMany(_ => Packet(256, false)).ToArray();
        byte[] header = [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', 0, 0, 0, 0, 0, 0, 0, 0];
        using var input = new MemoryStream([.. header, .. bytes]);
        Assert.Equal(default(TsPacketLayout), TsScramblingDetector.ProbeLayout(input));
        var evidence = TsScramblingDetector.ProbeDetails(input);
        Assert.True(evidence.HasContainerHeader);
        Assert.False(evidence.IsTransportStream);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PidEvidenceRequiresPayloadAndContinuesPastTheFirstScrambledStream(bool allScrambled)
    {
        var packets = new List<byte[]>
        {
            Section(0, Pat((1, 4096)), 0),
            Section(4096, Pmt(1, 0, 256, (0x1B, 256), (0x0F, 257), (0x0F, 258)), 0),
            Packet(257, true)
        };
        packets.AddRange(Enumerable.Repeat(Packet(256, allScrambled), TsScramblingDetector.ProbeBufferBytes / TsPacket.Size));
        // 此加扰包位于第一个探测缓冲区之后。
        packets.Add(Packet(259, true));
        // PID 258 仅出现在 PMT 中；不是可选明文轨道的证据。
        using var input = new MemoryStream(packets.SelectMany(packet => packet).ToArray());
        var evidence = TsScramblingDetector.ProbeDetails(input);
        Assert.True(evidence.IsTransportStream);
        Assert.True(evidence.Summary.HasScrambledPackets);
        Assert.True(evidence.Summary.HasScrambledPayload);
        Assert.Contains(259, evidence.ScrambledPids);
        Assert.False(evidence.HasClearPesFor(257));
        Assert.False(evidence.HasClearPesFor(258));
        Assert.Equal(!allScrambled, evidence.HasClearPesFor(256));
        Assert.Equal(!allScrambled, evidence.HasClearPes);
    }

    [Fact]
    public void FileScramblingFlagsKeepTheirMeaningForPacketsMarkedWithTransportErrors()
    {
        var packet = Packet(256, true);
        packet[1] |= 0x80;
        var bytes = Enumerable.Repeat(packet, 40).SelectMany(value => value).ToArray();
        using var input = new MemoryStream(bytes);
        var legacy = TsScramblingDetector.Probe(input);
        input.Position = 0;
        var evidence = TsScramblingDetector.ProbeDetails(input);
        Assert.True(evidence.IsTransportStream);
        Assert.True(evidence.Summary.HasScrambledPackets);
        Assert.Equal(legacy, evidence.Summary);
        Assert.False(evidence.HasClearPes);
    }

    [Fact]
    public void FullyScrambledProgramStopsAfterEnoughLayoutEvidence()
    {
        byte[] bytes = [.. Section(0, Pat((1, 4096)), 0),
            .. Section(4096, Pmt(1, 0, 256, (0x1B, 256)), 0),
            .. Enumerable.Range(0, 400).SelectMany(_ => Packet(256, true))];
        using var input = new CountedInput(bytes);
        var evidence = TsScramblingDetector.ProbeDetails(input);
        Assert.True(evidence.IsTransportStream);
        Assert.True(evidence.Summary.HasScrambledPayload);
        Assert.False(evidence.HasClearPes);
        Assert.True(input.BytesRead < bytes.Length);
        Assert.Equal(0, input.Position);
    }

    private sealed class CountedInput(byte[] bytes) : MemoryStream(bytes)
    {
        public int BytesRead { get; private set; }
        public override int Read(Span<byte> buffer)
        {
            var count = base.Read(buffer);
            BytesRead += count;
            return count;
        }
    }

    private static byte[] Packet(int pid, bool scrambled)
    {
        var bytes = new byte[188];
        bytes[0] = 0x47;
        bytes[1] = (byte)(0x40 | (pid >> 8));
        bytes[2] = (byte)pid;
        bytes[3] = scrambled ? (byte)0x90 : (byte)0x10;
        bytes[6] = 1;
        bytes[7] = 0xE0;
        return bytes;
    }
}
