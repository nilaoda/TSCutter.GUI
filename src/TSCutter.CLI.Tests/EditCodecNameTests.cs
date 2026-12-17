using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// edit --detect-codecs / --fix-codecs 的文字报告：MPEG 音频以层名开头，括号里写出 MPEG-1 或 MPEG-2，
/// 与输出声明的名称对应。素材是测试中生成的 TS，MPEG-1 Layer II 音频在节目表中被声明为 AC-3。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class EditCodecNameTests : IDisposable
{
    private const int AudioPid = 0x101;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-codec-names-{Guid.NewGuid():N}");

    public EditCodecNameTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task MpegAudioNamesTheLayerAndTheMpegVersion()
    {
        var source = Path.Combine(_directory, "wrong.ts");
        await File.WriteAllBytesAsync(source, BuildMislabelledMp2());

        var detected = await RunTextAsync("edit", source, "--detect-codecs");
        Assert.Contains("AC-3 → MP2 (MPEG-1 Audio Layer II)", detected);

        var fixedPath = Path.Combine(_directory, "fixed.ts");
        var report = await RunTextAsync("edit", source, "--fix-codecs", "-o", fixedPath);
        Assert.Contains("AC-3 → MP2 (MPEG-1 Audio Layer II)", report);
        Assert.Contains("MPEG-1 Audio", report[report.IndexOf("Layer II)", StringComparison.Ordinal)..]);

        detected = await RunTextAsync("edit", fixedPath, "--detect-codecs");
        Assert.Contains("MP2 (MPEG-1 Audio Layer II)", detected);
        Assert.DoesNotContain("→", detected);
    }

    private static async Task<string> RunTextAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var previous = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var code = await CommandLine.RunAsync([.. args, "--lang", "en-US"], CancellationToken.None);
            Assert.True(code == 0, $"exit {code}: {error} {output}");
            return output + Environment.NewLine + error;
        }
        finally
        {
            Console.SetOut(previous.Out);
            Console.SetError(previous.Error);
        }
    }

    private static byte[] BuildMislabelledMp2()
    {
        var tables = TsProgramTablePacketizer.Create(
            [(0, TsPsiSectionBuilder.BuildPat(1, 0, [new(1, 0x100)])),
             (0x100, TsPsiSectionBuilder.BuildPmt(1, 0, AudioPid, [],
                 [new(AudioPid, new TsStreamDefinition { StreamType = TsStreamTypes.Ac3 })]))],
            TsPacketLayout.FromPacketOffset(188, 0), 0, new int[8192]);
        // MPEG-1 Layer II，128 kb/s、48 kHz，每帧 384 字节；只用帧结构测试探测，不需要解码。
        var frame = new byte[384];
        new byte[] { 0xFF, 0xFD, 0x84, 0 }.CopyTo(frame, 0);
        var body = Enumerable.Repeat(frame, 64).SelectMany(value => value).ToArray();
        var packets = new List<byte[]>();
        var counter = 0;
        for (var start = 0; start < body.Length; start += 1000)
        {
            var length = Math.Min(1000, body.Length - start);
            byte[] pes = [0, 0, 1, 0xC0, (byte)((length + 3) >> 8), (byte)(length + 3), 0x80, 0, 0,
                .. body.AsSpan(start, length)];
            for (var offset = 0; offset < pes.Length;)
            {
                var count = Math.Min(184, pes.Length - offset);
                var packet = new byte[188];
                Array.Fill(packet, (byte)0xFF);
                packet[0] = 0x47;
                packet[1] = (byte)((AudioPid >> 8) | (offset == 0 ? 0x40 : 0));
                packet[2] = AudioPid & 0xFF;
                packet[3] = (byte)((count < 184 ? 0x30 : 0x10) | counter);
                counter = (counter + 1) & 15;
                if (count < 184)
                {
                    packet[4] = (byte)(183 - count);
                    if (packet[4] > 0)
                        packet[5] = 0;
                }
                pes.AsSpan(offset, count).CopyTo(packet.AsSpan(188 - count));
                packets.Add(packet);
                offset += count;
            }
        }
        return [.. tables, .. packets.SelectMany(packet => packet)];
    }
}
