using System;
using System.IO;
using System.Threading;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.Core.TransportStream.Analysis;

/// <summary>按扩展名决定是否在打开前探测加扰，并经 <see cref="MediaFileUtil.OpenRead"/> 读取文件。</summary>
internal static class TsScramblingProbe
{
    internal const int MaximumProbeBytes = TsScramblingDetector.MaximumProbeBytes;
    internal const int ProbeBufferBytes = TsScramblingDetector.ProbeBufferBytes;

    internal static bool ShouldProbeBeforeOpening(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".ts", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".m2ts", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".mts", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".m2t", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".mpegts", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".tp", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".trp", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasScrambledPayload(string path) =>
        ShouldProbeBeforeOpening(path) && Probe(path).HasScrambledPayload;

    internal static TsScramblingResult Probe(
        string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var input = MediaFileUtil.OpenRead(path);
        return TsScramblingDetector.Probe(input, cancellationToken);
    }

    internal static TsProbeEvidence ProbeDetails(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var input = MediaFileUtil.OpenRead(path);
        return TsScramblingDetector.ProbeDetails(input, cancellationToken);
    }

    internal static (int PacketSize, int SyncOffset) FindPacketLayout(ReadOnlySpan<byte> data, bool validateHeaders = true) =>
        TsPacketLayout.FindLayout(data, validateHeaders);

    internal static bool HasScrambledPayload(ReadOnlySpan<byte> data) => TsScramblingDetector.HasScrambledPackets(data);
}
