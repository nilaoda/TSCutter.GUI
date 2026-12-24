using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// 文件中有两个节目、各有三条可以合并的立体声时，只写出一个节目的导出只按写出的音轨标记，也只留下写出的音轨的独立 FLAC 文件。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class RebuiltAudioMarkTests : IDisposable
{
    private const int Shift = 0x10;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-rebuilt-{Guid.NewGuid():N}");

    private string Source => Path.Combine(_directory, "two.ts");

    public RebuiltAudioMarkTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不覆盖测试断言。
        }
    }

    [ChannelMergeMediaTheory]
    [InlineData(false, 1, false, null)]
    [InlineData(false, 2, false, "out.51.flac")]
    [InlineData(false, null, false, "out.51.flac")]
    [InlineData(false, 1, true, "out.pid0101.51.flac")]
    [InlineData(true, 1, false, null)]
    [InlineData(true, 1, true, "out.pid0101.51.flac")]
    public async Task OnlyWrittenTracksAreMarkedAndSaved(bool frameAccurate, int? written, bool mergeFirst, string? flac)
    {
        var length = WriteTwoPrograms();
        var output = Path.Combine(_directory, "out.ts");
        var plan = AudioRebuildPlan.Create([], mergeFirst ? [Merge(1, 0), Merge(2, Shift)] : [Merge(2, Shift)]);
        var task = frameAccurate
            ? ClipExportTask.FrameAccurate("cut", new FrameAccurateExportRequest(output,
            [
                new FrameAccurateExportSegment(Source, VideoPts(0.25), VideoPts(0.75),
                    new FrameAccurateExportSettings { Container = "ts", VideoIndex = 0, StreamIndices = [0, 1, 2, 3] })
            ]), plan, null)
            : ClipExportTask.TsSingle("cut", Source, output, 0, length, written, 0, null, plan, null);

        var modifiers = await RunAsync(task, overwrite: false);

        Assert.Equal(flac is not null, modifiers.HasFlag(ExportModifiers.ChannelsMerged));
        Assert.Equal(flac is null ? ["out.ts", "two.ts"] : [flac, "out.ts", "two.ts"],
            Directory.GetFiles(_directory).Select(Path.GetFileName).Order());
    }

    /// <summary>不会写出的 FLAC 与已有文件同名时，导出照常进行，已有文件不变。</summary>
    [ChannelMergeMediaTheory]
    [InlineData(false, ".ts")]
    [InlineData(true, ".ts")]
    [InlineData(true, ".mkv")]
    public async Task ExistingFilesOfUnwrittenTracksAreKept(bool overwrite, string extension)
    {
        var length = WriteTwoPrograms();
        var existing = Path.Combine(_directory, "out.51.flac");
        File.WriteAllText(existing, "theirs");
        var output = Path.Combine(_directory, "out" + extension);
        var plan = AudioRebuildPlan.Create([], [Merge(2, Shift)]);
        var modifiers = await RunAsync(ClipExportTask.TsSingle("cut", Source, output, 0, length, 1, 0, null, plan, null,
            remuxContainer: extension == ".ts" ? null : extension[1..]), overwrite);

        Assert.False(modifiers.HasFlag(ExportModifiers.ChannelsMerged));
        Assert.True(new FileInfo(output).Length > 0);
        Assert.Equal("theirs", File.ReadAllText(existing));
    }

    /// <summary>
    /// 要写出的 FLAC 与已有文件同名而不替换时，导出失败：已有文件不变，不留下输出，也不留下先创建的另一份 FLAC。
    /// 很短的片段到收尾时才解码出声音。
    /// </summary>
    [ChannelMergeMediaTheory]
    [InlineData(1.0, "out.51.flac")]
    [InlineData(1.0, "out.51-2.flac")]
    [InlineData(0.006, "out.51.flac")]
    [InlineData(0.006, "out.51-2.flac")]
    public async Task ExistingFilesOfWrittenTracksStopTheExport(double portion, string name)
    {
        var length = (long)(WriteTwoPrograms() * portion) / 188 * 188;
        var existing = Path.Combine(_directory, name);
        File.WriteAllText(existing, "theirs");
        var merge = Merge(2, Shift);
        merge.Outputs.Add(new AudioOutput { Codec = AudioOutputCodec.Flac, Layout = AudioOutputLayout.Stereo });
        var task = ClipExportTask.TsSingle("cut", Source, Path.Combine(_directory, "out.ts"), 0, length, 2, 0, null,
            AudioRebuildPlan.Create([], [merge]), null);

        var conflict = await Assert.ThrowsAsync<MediaOutputConflictException>(() => RunAsync(task, overwrite: false));

        Assert.Equal(existing, conflict.Path);
        Assert.Equal("theirs", File.ReadAllText(existing));
        Assert.Equal([name, "two.ts"], Directory.GetFiles(_directory).Select(Path.GetFileName).Order());
    }

    private static ChannelMergeSettings Merge(int program, int shift) => new()
    {
        ProgramId = program, Merge = true,
        Sources = [new() { Pid = 0x101 + shift }, new() { Pid = 0x102 + shift }, new() { Pid = 0x103 + shift }],
        Outputs = [new AudioOutput { Codec = AudioOutputCodec.Ac3, BitrateKbps = 448 }, new AudioOutput { Codec = AudioOutputCodec.Flac }]
    };

    private static async Task<ExportModifiers> RunAsync(ClipExportTask task, bool overwrite)
    {
        var modifiers = ExportModifiers.None;
        Assert.Equal(1, await Commands.RunClipTasksAsync(CLIText.For(CLILanguage.English), [task], [],
            Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_ROOT"), false, json: null, CancellationToken.None,
            (done, _) => modifiers = done, overwrite));
        return modifiers;
    }

    /// <summary>把素材的每个包再写一份到错开的 PID，节目表列出两个节目。</summary>
    private long WriteTwoPrograms()
    {
        var data = File.ReadAllBytes(ChannelMergeMediaFactAttribute.Sample);
        using var output = File.Create(Source);
        var counter = 0;
        for (var offset = 0; offset < data.Length; offset += 188)
        {
            var packet = data.AsSpan(offset, 188);
            var pid = Pid(packet);
            if (pid == 0)
            {
                output.Write(FilterTestPackets.Section(0, FilterTestPackets.Pat((1, 0x1000), (2, 0x1001)), counter));
                foreach (var (program, shift) in new[] { (1, 0), (2, Shift) })
                    output.Write(FilterTestPackets.Section(0x0FFF + program, FilterTestPackets.Pmt(program, 0, 0x100 + shift,
                        (0x1B, 0x100 + shift), (0x03, 0x101 + shift), (0x03, 0x102 + shift), (0x03, 0x103 + shift)), counter));
                counter++;
            }
            if (pid is < 0x100 or > 0x103)
                continue;
            output.Write(packet);
            packet[2] += Shift;
            output.Write(packet);
        }
        return output.Length;
    }

    private static int Pid(ReadOnlySpan<byte> packet) => ((packet[1] & 0x1F) << 8) | packet[2];

    /// <summary>素材视频按显示顺序排在 <paramref name="position"/> 处的帧的 PTS；素材每个视频 PES 一帧。</summary>
    private static long VideoPts(double position)
    {
        var data = File.ReadAllBytes(ChannelMergeMediaFactAttribute.Sample);
        var values = Enumerable.Range(0, data.Length / 188).Select(index => data.AsMemory(index * 188, 188))
            .Where(packet => Pid(packet.Span) == 0x100 && (packet.Span[1] & 0x40) != 0)
            .Select(packet =>
            {
                var span = packet.Span;
                var stamp = span.Slice(4 + ((span[3] & 0x20) != 0 ? 1 + span[4] : 0) + 9, 5);
                return ((long)((stamp[0] >> 1) & 7) << 30) | ((long)stamp[1] << 22) | ((long)(stamp[2] >> 1) << 15) |
                       ((long)stamp[3] << 7) | (long)(stamp[4] >> 1);
            }).Order().ToArray();
        return values[(int)(values.Length * position)];
    }
}
