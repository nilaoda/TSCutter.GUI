using System.Buffers.Binary;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Media;
using Xunit;

namespace TSCutter.GUI.Tests.FFmpeg;

public sealed class MatroskaHeaderProbeTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ChecksDeclaredSegmentLength(bool truncated, bool expected)
    {
        byte[] payload = [0];
        using var input = new MemoryStream(Header(payload, truncated ? 4096UL : 1));
        Assert.Equal(expected, MatroskaHeaderProbe.IsIncomplete(input, () => { }));
    }

    [Theory]
    [InlineData(0x1c53bb6bu, ulong.MaxValue, true)]
    [InlineData(0x1c53bb6bu, 0UL, false)]
    [InlineData(0x1254c367u, ulong.MaxValue, false)]
    public void OnlyOutOfFileCuesAreReported(uint id, ulong position, bool expected)
    {
        var target = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(target, position);
        var name = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(name, id);
        var seek = Element(0x114d9b74, Element(0x4dbb,
            [.. Element(0x53ab, name), .. Element(0x53ac, target)]));
        using var input = new MemoryStream(Header(seek, (ulong)seek.Length));
        Assert.Equal(expected, MatroskaHeaderProbe.IsIncomplete(input, () => { }));
    }

    [Fact]
    public void UnknownSegmentSizeAndLargeFilesStayWithinTheHeadReadBudget()
    {
        var header = Header(Element(0x1f43b675, [], 1UL << 30), (1UL << 56) - 1);
        Array.Resize(ref header, MatroskaHeaderProbe.MaximumHeaderBytes + 1024);
        using var input = new TrackingStream(header);
        Assert.False(MatroskaHeaderProbe.IsIncomplete(input, () => { }));
        Assert.Equal(MatroskaHeaderProbe.MaximumHeaderBytes, input.BytesRead);
        Assert.Equal(0, input.SeekCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1A45DFA300")]
    [InlineData("1A45DFA3801853806701")]
    [InlineData("1A45DFA3801853806700")]
    public void InconclusiveHeadersDoNotReportDamage(string hex)
    {
        using var input = new MemoryStream(Convert.FromHexString(hex));
        Assert.False(MatroskaHeaderProbe.IsIncomplete(input, () => { }));
    }

    [Fact]
    public void CancellationStopsBeforeReading()
    {
        using var input = new MemoryStream(Header([], 0));
        Assert.Throws<OperationCanceledException>(() =>
            MatroskaHeaderProbe.IsIncomplete(input, () => throw new OperationCanceledException()));
        Assert.Equal(0, input.Position);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MainPreviewDetectsTruncationAndExplainsFailedSeeks(bool truncated)
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mkv");
        var path = Path.Combine(Path.GetTempPath(), $"mkv-header-{Guid.NewGuid():N}.mkv");
        try
        {
            File.Copy(source, path);
            if (truncated)
            {
                using var file = File.OpenWrite(path);
                file.SetLength(file.Length * 2 / 3);
            }
            using var video = new VideoInstance(path) { IsMainPreview = true };
            await video.InitVideoAsync();
            Assert.Equal(truncated, video.HasIncompleteMatroska);
            await video.SeekToTimeAsync(TimeSpan.Zero);
            if (truncated)
                await Assert.ThrowsAsync<IncompleteMatroskaSeekException>(() =>
                    video.SeekToTimeAsync(TimeSpan.FromSeconds(video.GetVideoDurationInSeconds())));
            else
                await video.SeekToTimeAsync(TimeSpan.FromSeconds(4));
        }
        finally { File.Delete(path); }
    }

    private static byte[] Header(byte[] body, ulong size) =>
        [.. Element(0x1a45dfa3, []), .. Element(0x18538067, body, size)];

    private static byte[] Element(uint id, byte[] body, ulong? size = null)
    {
        var idBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(idBytes, id);
        var first = Array.FindIndex(idBytes, value => value != 0);
        var length = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(length, (1UL << 56) | (size ?? (ulong)body.Length));
        return [.. idBytes.AsSpan(first).ToArray(), .. length, .. body];
    }

    private sealed class TrackingStream(byte[] content) : MemoryStream(content)
    {
        public override long Length => 500L * 1024 * 1024 * 1024;
        public int BytesRead { get; private set; }
        public int SeekCount { get; private set; }
        public override int Read(Span<byte> buffer)
        {
            var count = base.Read(buffer);
            BytesRead += count;
            return count;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            SeekCount++;
            return base.Seek(offset, origin);
        }
    }
}
