using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.FFmpeg.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>正在录制的文件：录制程序持有写句柄、只允许他人读取，并不断在末尾追加。</summary>
[Collection("Media file access")]
public sealed class GrowingRecordingExportTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"growing-recording-{Guid.NewGuid():N}");

    public GrowingRecordingExportTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void SourceCanBeOpenedWhileTheRecorderIsWriting()
    {
        var path = Path.Combine(_directory, "recording.ts");
        using var recorder = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        recorder.Write([0x47, 0x1F, 0xFF, 0x10]);
        recorder.Flush();

        using var source = MediaFileUtil.OpenRead(path);
        recorder.Write([0x47]);
        recorder.Flush();

        Assert.Equal(5, source.Length);
        Assert.Equal(0x47, source.ReadByte());
    }

    [NativeMediaFact("frameaccurate")]
    public async Task MergeFinishesWhileTheRecordingKeepsGrowing()
    {
        var fixture = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts");
        var sample = await TsClipMergeCLIParityTests.Sample.ReadAsync(fixture);
        var ranges = sample.Ranges((1, 3), (6, 8));
        var expected = Path.Combine(_directory, "expected.ts");
        await new TsClipMergeService().MergeAsync(Request(fixture, expected, sample.VideoPid, ranges));

        var recording = Path.Combine(_directory, "recording.ts");
        File.Copy(fixture, recording);
        var output = Path.Combine(_directory, "output.ts");
        await using (var recorder = new FileStream(recording, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            // 每次报告进度时追加一批空包，模拟录制继续写入。
            var appended = 0;
            var progress = new SynchronousProgress<TsClipMergeProgress>(_ =>
            {
                recorder.Write(NullPackets);
                recorder.Flush();
                appended++;
            });

            await new TsClipMergeService().MergeAsync(Request(recording, output, sample.VideoPid, ranges), progress);
            Assert.True(appended > 0);
        }

        Assert.True(new FileInfo(recording).Length > new FileInfo(fixture).Length);
        Assert.Equal(await File.ReadAllBytesAsync(expected), await File.ReadAllBytesAsync(output));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task JoinerKeepsItsInspectionWhileARecordingGrows()
    {
        var fixture = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts");
        var recording = Path.Combine(_directory, "recording.ts");
        File.Copy(fixture, recording);
        var entry = new JoinerEntry(recording, [new(new(0, long.MinValue, -1), null)]);
        const JoinerPrecision precision = JoinerPrecision.KeyFrame;
        var inspection = await JoinerExportService.InspectAsync([entry], precision, "ts");

        var output = Path.Combine(_directory, "output.ts");
        await using (var recorder = new FileStream(recording, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            recorder.Write(NullPackets);
            recorder.Flush();
            Assert.True(JoinerExportService.CanReuseInspection(inspection, [entry], precision, "ts"));
            var appended = 0;
            var progress = new SynchronousProgress<double>(_ =>
            {
                recorder.Write(NullPackets);
                recorder.Flush();
                appended++;
            });
            await JoinerExportService.ExportAsync(output, [entry], precision, allowTranscode: false, progress,
                approvedInspection: inspection);
            Assert.True(appended > 0);
        }
        Assert.True(new FileInfo(output).Length > 0);

        // 换成另一个更长的文件不算录制追加。
        var replaced = Path.Combine(_directory, "replaced.ts");
        File.Copy(recording, replaced);
        await using (var extra = new FileStream(replaced, FileMode.Append, FileAccess.Write))
            extra.Write(NullPackets);
        File.Move(replaced, recording, overwrite: true);
        Assert.False(JoinerExportService.CanReuseInspection(inspection, [entry], precision, "ts"));
    }

    private static readonly byte[] NullPackets = CreateNullPackets(64);

    private static byte[] CreateNullPackets(int count)
    {
        var packets = new byte[188 * count];
        for (var offset = 0; offset < packets.Length; offset += 188)
            new byte[] { 0x47, 0x1F, 0xFF, 0x10 }.CopyTo(packets, offset);
        return packets;
    }

    // 带音频延迟的合并逐段改写时间戳，走与普通合并相同的结尾检查。
    private static TsClipMergeRequest Request(string source, string output, int videoPid, TsClipMergeRange[] ranges) => new()
    {
        SourcePath = source, OutputPath = output, VideoPid = videoPid, Ranges = ranges, AudioOffset90k = 120 * 90
    };

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
