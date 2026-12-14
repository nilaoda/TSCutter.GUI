using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// TS 剪辑后再封装为 MKV/MP4 时中间 TS 文件的所有权：用固定的中间路径运行转封装任务，内层由测试按导出服务的两种写法
/// 写出（直接以新建方式写到中间路径；先写私有临时文件再发布到中间路径），据此制造路径占用、写到一半失败、取消、
/// 外层探测失败与最终目标被抢先创建。只有本次运行创建或发布的中间文件会被删除，其他程序的同名文件保持原样。
/// 任务运行期间替换进程级的读写规则，因此本组测试不与其他控制台测试并行。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class IntermediateOwnershipTests : IDisposable
{
    private static readonly CLIText Text = CLIText.For(CLILanguage.English);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-owner-{Guid.NewGuid():N}");

    public IntermediateOwnershipTests() => Directory.CreateDirectory(_directory);

    private string IntermediateDirectory => Path.Combine(_directory, "cut");
    private string Intermediate => Path.Combine(IntermediateDirectory, "intermediate.ts");
    private string Final => Path.Combine(_directory, "out.mkv");
    private string Source => Path.Combine(_directory, "source.ts");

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOccupiedIntermediatePathIsLeftUntouched(bool publish)
    {
        var task = Remuxed(async (_, _) =>
        {
            File.WriteAllText(Intermediate, "theirs");
            await WriteIntermediateAsync(Intermediate, [1, 2, 3], publish);
            return ExportModifiers.None;
        });
        var conflict = await Assert.ThrowsAsync<MediaOutputConflictException>(() => RunAsync(task, ffmpegLoaded: true));
        Assert.Equal(Intermediate, conflict.Path);
        Assert.Equal("theirs", File.ReadAllText(Intermediate));
        AssertOnlyFiles("cut");
        Assert.Single(Directory.EnumerateFileSystemEntries(IntermediateDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnIntermediateCanBePublishedWithoutNativeMoveOrHardLinks(bool occupied)
    {
        using var access = new Commands.OwnedOutputAccess(Text);
        access.EnsureIntermediateDirectory(IntermediateDirectory);
        var temporary = Path.Combine(IntermediateDirectory, "staged.tmp");
        using (var stream = ((IMediaFileAccess)access).OpenOutput(temporary, FileMode.CreateNew))
            stream.Write("ours"u8);

        // 模拟卷没有原子的无覆盖移动，并在尝试移动时由另一写入方占用目标。
        bool TryMove(string source, string target)
        {
            if (occupied)
            {
                using var stream = new FileStream(target, FileMode.CreateNew);
                stream.Write("theirs"u8);
            }
            return false;
        }

        try
        {
            if (occupied)
            {
                var conflict = Assert.Throws<MediaOutputConflictException>(() =>
                    access.PublishIntermediate(temporary, Intermediate, TryMove));
                Assert.Equal(Intermediate, conflict.Path);
            }
            else
            {
                access.PublishIntermediate(temporary, Intermediate, TryMove);
                Assert.False(File.Exists(temporary));
                Assert.Equal("ours", File.ReadAllText(Intermediate));
            }
        }
        finally
        {
            access.EndIntermediateDirectory();
        }

        if (occupied)
        {
            Assert.Equal("theirs", File.ReadAllText(Intermediate));
            Assert.Equal(Intermediate, Assert.Single(Directory.EnumerateFileSystemEntries(IntermediateDirectory)));
        }
        else
            AssertOnlyFiles();
    }

    [Fact]
    public async Task AnOccupiedIntermediateDirectoryIsNotAdopted()
    {
        Directory.CreateDirectory(IntermediateDirectory);
        File.WriteAllText(Intermediate, "theirs");
        var task = Remuxed((_, _) => throw new InvalidOperationException("The file-based cut must not run."));

        var conflict = await Assert.ThrowsAsync<MediaOutputConflictException>(() => RunAsync(task, ffmpegLoaded: true));

        Assert.Equal(IntermediateDirectory, conflict.Path);
        Assert.Equal("theirs", File.ReadAllText(Intermediate));
        AssertOnlyFiles("cut");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIntermediateCreatedBeforeAFailureIsRemoved(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var task = Remuxed(async (_, token) =>
        {
            // 直接写到中间路径，写到一半时出错或被取消；写出方自身不清理。
            await using var stream = TsOutputFiles.Create(Intermediate, FileMode.Create, FileAccess.Write, FileShare.Read, 4096,
                FileOptions.None);
            await stream.WriteAsync(new byte[188 * 10], token);
            await stream.FlushAsync(token);
            Assert.True(File.Exists(Intermediate));
            if (cancel)
            {
                await cancellation.CancelAsync();
                token.ThrowIfCancellationRequested();
            }
            throw new IOException("simulated write failure");
        });
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(task, ffmpegLoaded: true, cancellation.Token));
        else
            Assert.Equal("simulated write failure",
                (await Assert.ThrowsAsync<IOException>(() => RunAsync(task, ffmpegLoaded: true))).Message);
        AssertOnlyFiles();
    }

    /// <summary>
    /// 普通单段 TS 导出（任务输出就是最终目标）：真实复制在写出途中取消。内层异常传到外层之前，另一方（B）以 CreateNew
    /// 在同一路径写入；A 的调用链全部退出后，B 的文件与内容必须完整。半成品只由外层删除一次：内层返回时路径仍被 A 的半成品占用，
    /// B 只能在外层清理之后创建。
    /// </summary>
    [Fact]
    public async Task ACancelledSingleTsExportNeverDeletesAFileCreatedLaterAtTheSamePath()
    {
        var output = Path.Combine(_directory, "single.ts");
        var later = new LaterWriter(output);
        using var cancellation = new CancellationTokenSource();
        var task = CancelledCopy(output, later, cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(task, ffmpegLoaded: true, cancellation.Token));

        if (!OperatingSystem.IsWindows())
        {
            Assert.True(later.HeldByPartialWhenInnerReturned);
            Assert.True(File.Exists(output));
            return;
        }
        later.WriteIfBlocked();
        Assert.Equal("B", File.ReadAllText(output));
        Assert.True(later.HeldByPartialWhenInnerReturned);
        AssertOnlyFiles("single.ts", "source.ts");
    }

    /// <summary>
    /// TS 剪辑后转封装：写出的中间 TS 被移走，同一位置出现替换文件，随后任务取消。
    /// </summary>
    [Fact]
    public async Task ACancelledCutKeepsAReplacementAtTheIntermediatePath()
    {
        byte[] replacement = [0x42, 0x00, 0xFF];
        var moved = Path.Combine(_directory, "moved.ts");
        var staging = Path.Combine(IntermediateDirectory, "staging.tmp");
        var unrelated = Path.Combine(IntermediateDirectory, "unrelated.txt");
        using var cancellation = new CancellationTokenSource();
        var task = Remuxed(async (_, token) =>
        {
            await WriteIntermediateAsync(Intermediate, [1, 2, 3], publish: true);
            await WriteIntermediateAsync(staging, [7, 8], publish: false);
            File.Move(Intermediate, moved);
            await using (var stream = new FileStream(Intermediate, FileMode.CreateNew))
                await stream.WriteAsync(replacement, token);
            await File.WriteAllTextAsync(unrelated, "keep", token);
            await cancellation.CancelAsync();
            token.ThrowIfCancellationRequested();
            return ExportModifiers.None;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(task, ffmpegLoaded: true, cancellation.Token));

        Assert.Equal(replacement, File.ReadAllBytes(Intermediate));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(moved));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        Assert.False(File.Exists(staging));
        AssertOnlyFiles("cut", "moved.ts");
    }

    [FFmpegMediaFact]
    public async Task APublishedIntermediateIsRemovedWhenProbingFails()
    {
        var task = Remuxed(async (_, _) =>
        {
            await WriteIntermediateAsync(Intermediate, new byte[188 * 10], publish: true);
            return ExportModifiers.None;
        });
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(task));
        AssertOnlyFiles();
    }

    [FFmpegMediaFact]
    public async Task KeyframeRemuxReadsTheTransportWithoutRunningTheFileTask()
    {
        var source = FFmpegMediaFactAttribute.Sample;
        var copy = Commands.TsSingleTask("cut", source, Intermediate, 0, -1, null, 0, null, null, null);
        var task = Commands.RemuxedTask(Text, copy with
        {
            WriteTransport = async (transport, sideFiles, progress, token) =>
            {
                var modifiers = await copy.WriteTransport!(transport, sideFiles, progress, token);
                Assert.False(Directory.Exists(IntermediateDirectory));
                return modifiers;
            },
            Run = (_, _, _) => throw new InvalidOperationException("The file-based cut must not run.")
        }, Final, "mkv");

        Assert.Equal(1, await RunAsync(task));
        AssertOnlyFiles("out.mkv");
    }

    /// <summary>
    /// 排除了 PID 的关键帧剪辑同样直接读取剪辑字节流：写文件的任务一旦运行就失败，因此成功即说明走了管道；
    /// 输出中没有被排除的轨道，导出结果标记为已选择轨道。
    /// </summary>
    [FFmpegMediaFact]
    public async Task KeyframeRemuxExcludesPidsWhileReadingTheTransport()
    {
        var copy = Commands.TsSingleTask("cut", FFmpegMediaFactAttribute.Sample, Intermediate, 0, -1, null, 0, null, null,
            [FFmpegMediaFactAttribute.AudioPid]);
        Assert.NotNull(copy.WriteTransport);
        var task = Commands.RemuxedTask(Text, copy with
        {
            Run = (_, _, _) => throw new InvalidOperationException("The file-based cut must not run.")
        }, Final, "mkv");

        var modifiers = await RunCollectingAsync(task);

        Assert.True(modifiers.HasFlag(ExportModifiers.TracksSelected));
        Assert.Equal(["H264"], await CodecsAsync(Final));
        AssertOnlyFiles("out.mkv");
    }

    /// <summary>
    /// TS 帧精确剪辑写成 MKV 时同样直接读取剪辑字节流：写文件的任务一旦运行就失败，因此成功即说明走了管道；
    /// 排除的音轨不在输出中，导出结果标记为已选择轨道。
    /// </summary>
    [FFmpegMediaFact]
    public async Task FrameAccurateRemuxExcludesPidsWhileReadingTheTransport()
    {
        var pts = VideoPts(File.ReadAllBytes(FFmpegMediaFactAttribute.Sample));
        var request = new FrameAccurateExportRequest(Intermediate,
        [
            new FrameAccurateExportSegment(FFmpegMediaFactAttribute.Sample, pts[40], pts[100],
                new FrameAccurateExportSettings { Container = "ts", VideoIndex = 0, StreamIndices = [0] })
        ]);
        var exact = Commands.FrameAccurateTask("cut", request, null, [FFmpegMediaFactAttribute.AudioPid]);
        Assert.NotNull(exact.WriteTransport);
        var task = Commands.RemuxedTask(Text, exact with
        {
            Run = (_, _, _) => throw new InvalidOperationException("The file-based cut must not run.")
        }, Final, "mkv");

        var modifiers = await RunCollectingAsync(task);

        Assert.True(modifiers.HasFlag(ExportModifiers.TracksSelected));
        Assert.Equal(["H264"], await CodecsAsync(Final));
        AssertOnlyFiles("out.mkv");
    }

    /// <summary>
    /// 合并三条立体声的关键帧剪辑写成 MKV 时，剪辑字节流经重组后直接交给封装器：写文件的任务一旦运行就失败，
    /// 因此成功即说明重组与封装都在管道上完成。合并后的 5.1 取代三条来源，独立 FLAC 文件按最终文件名发布。
    /// </summary>
    [ChannelMergeMediaFact]
    public async Task KeyframeMergeRemuxRebuildsAudioWhileReadingTheTransport()
    {
        var copy = Commands.TsSingleTask("cut", ChannelMergeMediaFactAttribute.Sample, Intermediate, 0, -1, null, 0, null,
            MergePlan(), null);
        Assert.NotNull(copy.WriteTransport);
        var task = Commands.RemuxedTask(Text, copy with
        {
            Run = (_, _, _) => throw new InvalidOperationException("The file-based cut must not run.")
        }, Final, "mkv");

        var modifiers = await RunCollectingAsync(task);

        Assert.True(modifiers.HasFlag(ExportModifiers.ChannelsMerged));
        Assert.Equal(["H264", "AC3"], await CodecsAsync(Final));
        AssertOnlyFiles(MergedFlac, "out.mkv");
        Assert.Equal("fLaC"u8.ToArray(), File.ReadAllBytes(Path.Combine(_directory, MergedFlac))[..4]);
    }

    /// <summary>帧精确剪辑合并立体声后写成 MP4，同样经重组后直接交给封装器，不写中间 TS。</summary>
    [ChannelMergeMediaFact]
    public async Task FrameAccurateMergeRemuxRebuildsAudioWhileReadingTheTransport()
    {
        var pts = VideoPts(File.ReadAllBytes(ChannelMergeMediaFactAttribute.Sample));
        var request = new FrameAccurateExportRequest(Intermediate,
        [
            new FrameAccurateExportSegment(ChannelMergeMediaFactAttribute.Sample, pts[pts.Length / 4], pts[pts.Length * 3 / 4],
                new FrameAccurateExportSettings { Container = "ts", VideoIndex = 0, StreamIndices = [0, 1, 2, 3] })
        ]);
        var exact = Commands.FrameAccurateTask("cut", request, MergePlan(), null);
        Assert.NotNull(exact.WriteTransport);
        var output = Path.Combine(_directory, "out.mp4");
        var task = Commands.RemuxedTask(Text, exact with
        {
            Run = (_, _, _) => throw new InvalidOperationException("The file-based cut must not run.")
        }, output, "mp4");

        var modifiers = await RunCollectingAsync(task);

        Assert.True(modifiers.HasFlag(ExportModifiers.ChannelsMerged));
        Assert.Equal(["H264", "AC3"], await CodecsAsync(output));
        AssertOnlyFiles(MergedFlac.Replace(".mkv", ".mp4"), "out.mp4");
    }

    /// <summary>
    /// 直通重组时独立 FLAC 文件已经开始写出，随后流式预读超出上限改为重放：先撤回直通时的 FLAC，
    /// 重放重新生成并发布同名文件，不会因为同名的待发布文件冲突。
    /// </summary>
    [ChannelMergeMediaFact]
    public async Task AReplayedMergeRemuxDiscardsTheStreamedSideFiles()
    {
        var copy = Commands.TsSingleTask("cut", ChannelMergeMediaFactAttribute.Sample, Intermediate, 0, -1, null, 0, null,
            MergePlan(), null);
        string? streamedFlac = null;
        var task = Commands.RemuxedTask(Text, copy with
        {
            WriteTransport = async (_, sideFiles, _, token) =>
            {
                var flac = Path.Combine(_directory, MergedFlac);
                streamedFlac = sideFiles.CreateTemporary(flac, ChannelMergeMediaFactAttribute.Sample);
                Assert.Equal(IntermediateDirectory, Path.GetDirectoryName(streamedFlac));
                await File.WriteAllTextAsync(streamedFlac, "partial", token);
                throw new Av3aPrefixLimitException();
            },
            Run = (sideFiles, progress, token) =>
            {
                Assert.NotNull(streamedFlac);
                Assert.True(Directory.Exists(IntermediateDirectory));
                Assert.Empty(Directory.EnumerateFileSystemEntries(IntermediateDirectory));
                return copy.Run(sideFiles, progress, token);
            }
        }, Final, "mkv");

        var modifiers = await RunCollectingAsync(task);

        Assert.True(modifiers.HasFlag(ExportModifiers.ChannelsMerged));
        Assert.Equal(["H264", "AC3"], await CodecsAsync(Final));
        AssertOnlyFiles(MergedFlac, "out.mkv");
        var flac = await new MediaMuxService().ProbeAsync(Path.Combine(_directory, MergedFlac));
        Assert.Equal("FLAC", Assert.Single(flac.Streams).Codec);
        Assert.InRange(flac.Duration, 19, 21);
    }

    /// <summary>合并结果的独立 FLAC 文件名（按最终输出 out.mkv 命名）。</summary>
    private const string MergedFlac = "out.51.flac";

    /// <summary>把素材的三条 MP2 立体声（0x0101–0x0103）合并为一条 5.1：TS 中为 AC-3，另写一份独立 FLAC。</summary>
    private static AudioRebuildPlan MergePlan() => AudioRebuildPlan.Create([],
    [
        new ChannelMergeSettings
        {
            ProgramId = 1, Merge = true,
            Sources = [new() { Pid = 0x101 }, new() { Pid = 0x102 }, new() { Pid = 0x103 }],
            Outputs =
            [
                new AudioOutput { Codec = AudioOutputCodec.Ac3, BitrateKbps = 448 },
                new AudioOutput { Codec = AudioOutputCodec.Flac }
            ]
        }
    ])!;

    /// <summary>素材中视频（PID 0x0100）每个 PES 的 PTS，按显示顺序排列；素材每个视频 PES 一帧。</summary>
    private static long[] VideoPts(byte[] data) => Enumerable.Range(0, data.Length / 188).Select(index => index * 188)
        .Where(offset => (((data[offset + 1] & 0x1F) << 8) | data[offset + 2]) == 0x100 && (data[offset + 1] & 0x40) != 0)
        .Select(offset =>
        {
            var payload = offset + 4 + ((data[offset + 3] & 0x20) != 0 ? 1 + data[offset + 4] : 0);
            var stamp = data.AsSpan(payload + 9, 5);
            return ((long)((stamp[0] >> 1) & 7) << 30) | ((long)stamp[1] << 22) | ((long)(stamp[2] >> 1) << 15) |
                   ((long)stamp[3] << 7) | (long)(stamp[4] >> 1);
        }).Order().ToArray();

    /// <summary>
    /// 节目表中途变化：所选片段开头的 PMT 只列视频，被排除的音频随新版 PMT 在后段出现。封装时跳过它，导出结果仍标记为已选择轨道。
    /// </summary>
    [FFmpegMediaFact]
    public async Task AnExcludedPidThatAppearsLaterInTheClipIsSkipped()
    {
        var data = File.ReadAllBytes(FFmpegMediaFactAttribute.Sample);
        var keyframes = Enumerable.Range(0, data.Length / 188).Select(index => index * 188).Where(offset =>
            Pid(data, offset) == 0x100 && (data[offset + 1] & 0x40) != 0 && (data[offset + 3] & 0x20) != 0 &&
            data[offset + 4] > 0 && (data[offset + 5] & 0x40) != 0).ToArray();
        var (start, resume) = (keyframes[3], keyframes[7]);
        var video = new TsPsiSectionBuilder.PmtStream(0x100, new TsStreamDefinition { StreamType = 0x1B });
        var audio = new TsPsiSectionBuilder.PmtStream(FFmpegMediaFactAttribute.AudioPid, new TsStreamDefinition { StreamType = 0x0F });
        using (var late = File.Create(Source))
        {
            for (var offset = 0; offset < data.Length; offset += 188)
            {
                var packet = data.AsSpan(offset, 188);
                var pid = Pid(data, offset);
                if (offset >= start && offset < resume && pid == FFmpegMediaFactAttribute.AudioPid)
                    continue;
                if (offset >= start && pid == 0x1000)
                {
                    var section = offset < resume
                        ? TsPsiSectionBuilder.BuildPmt(1, 1, 0x100, [], [video])
                        : TsPsiSectionBuilder.BuildPmt(1, 2, 0x100, [], [video, audio]);
                    var rewritten = new byte[188];
                    Array.Fill(rewritten, (byte)0xFF);
                    packet[..3].CopyTo(rewritten);
                    rewritten[3] = (byte)(0x10 | (packet[3] & 0x0F));
                    rewritten[4] = 0;
                    section.CopyTo(rewritten, 5);
                    late.Write(rewritten);
                }
                else
                    late.Write(packet);
            }
        }
        var copy = Commands.TsSingleTask("cut", Source, Intermediate, start, -1, null, 0, null, null,
            [FFmpegMediaFactAttribute.AudioPid]);
        var output = Path.Combine(_directory, "out.mp4");
        var task = Commands.RemuxedTask(Text, copy with
        {
            Run = (_, _, _) => throw new InvalidOperationException("The file-based cut must not run.")
        }, output, "mp4");

        var modifiers = await RunCollectingAsync(task);

        Assert.True(modifiers.HasFlag(ExportModifiers.TracksSelected));
        Assert.Equal(["H264"], await CodecsAsync(output));
        AssertOnlyFiles("out.mp4", "source.ts");

        static int Pid(byte[] data, int offset) => ((data[offset + 1] & 0x1F) << 8) | data[offset + 2];
    }

    /// <summary>
    /// 流式预读超出上限后改用剪辑文件重放：重放写出的剪辑 TS 与封装都沿用同一组排除的 PID，被排除的轨道不会重新出现。
    /// </summary>
    [FFmpegMediaFact]
    public async Task AReplayedKeyframeRemuxKeepsTheExcludedPidsOut()
    {
        var copy = Commands.TsSingleTask("cut", FFmpegMediaFactAttribute.Sample, Intermediate, 0, -1, null, 0, null, null,
            [FFmpegMediaFactAttribute.AudioPid]);
        var task = Commands.RemuxedTask(Text, copy with
        {
            WriteTransport = (_, _, _, _) => throw new Av3aPrefixLimitException()
        }, Final, "mkv");

        var modifiers = await RunCollectingAsync(task);

        Assert.True(modifiers.HasFlag(ExportModifiers.TracksSelected));
        Assert.Equal(["H264"], await CodecsAsync(Final));
        AssertOnlyFiles("out.mkv");
    }

    [FFmpegMediaFact]
    public async Task ASuccessfulRemuxLeavesOnlyTheTarget()
    {
        var task = Remuxed(async (_, _) =>
        {
            await WriteIntermediateAsync(Intermediate, await File.ReadAllBytesAsync(FFmpegMediaFactAttribute.Sample), publish: false);
            return ExportModifiers.None;
        });
        Assert.Equal(1, await RunAsync(task));
        Assert.True(new FileInfo(Final).Length > 0);
        AssertOnlyFiles("out.mkv");
    }

    [FFmpegMediaFact]
    public async Task ATargetCreatedBeforePublishingIsKeptAndTheIntermediateRemoved()
    {
        var task = Remuxed(async (_, _) =>
        {
            await WriteIntermediateAsync(Intermediate, await File.ReadAllBytesAsync(FFmpegMediaFactAttribute.Sample), publish: true);
            // 预检之后、发布之前，其他程序占用了最终目标。
            await File.WriteAllTextAsync(Final, "theirs");
            return ExportModifiers.None;
        });
        await Assert.ThrowsAsync<MediaOutputConflictException>(() => RunAsync(task));
        Assert.Equal("theirs", File.ReadAllText(Final));
        AssertOnlyFiles("out.mkv");
    }

    [FFmpegMediaFact]
    public async Task ASideFileConflictRollsBackTheMainOutputAndEarlierSideFile()
    {
        var source = FFmpegMediaFactAttribute.Sample;
        var first = Path.Combine(_directory, "out.51.flac");
        var second = Path.Combine(_directory, "out.51-2.flac");
        var cut = new ClipTask("cut", source, Intermediate, false, async (sideFiles, _, token) =>
        {
            Assert.Equal(Final, sideFiles.OutputPath);
            foreach (var path in new[] { first, second })
                await File.WriteAllTextAsync(sideFiles.CreateTemporary(path, source), "ours", token);
            await WriteIntermediateAsync(Intermediate, await File.ReadAllBytesAsync(source, token), publish: true);
            Assert.False(File.Exists(first));
            await using var occupied = new FileStream(second, FileMode.CreateNew);
            await occupied.WriteAsync("theirs"u8.ToArray(), token);
            return ExportModifiers.None;
        });
        var task = Commands.RemuxedTask(Text, cut, Final, "mkv");

        var conflict = await Assert.ThrowsAsync<MediaOutputConflictException>(() => RunAsync(task));

        Assert.Equal(second, conflict.Path);
        Assert.Equal("theirs", File.ReadAllText(second));
        if (OperatingSystem.IsWindows())
            AssertOnlyFiles("out.51-2.flac");
        else
            Assert.True(File.Exists(first) && File.Exists(Final));
        Assert.False(Directory.Exists(IntermediateDirectory));
    }

    [Fact]
    public async Task RollbackKeepsReplacementsAtPublishedPaths()
    {
        var first = Path.Combine(_directory, "out.51.flac");
        var other = Path.Combine(_directory, "out.P2.flac");
        var conflict = Path.Combine(_directory, "out.P3.flac");
        var movedMain = Path.Combine(_directory, "moved.mkv");
        var movedFlac = Path.Combine(_directory, "moved.flac");
        byte[] replacement = [0x42, 0x00, 0xFF];
        var task = new ClipTask("cut", Source, Final, false, async (sideFiles, _, token) =>
        {
            await WriteIntermediateAsync(Final, [1, 2, 3], publish: true);
            foreach (var path in new[] { first, other })
                await File.WriteAllTextAsync(sideFiles.CreateTemporary(path, Source), "ours", token);
            sideFiles.Publish();
            File.Move(first, movedFlac);
            File.Move(Final, movedMain);
            await File.WriteAllBytesAsync(first, replacement, token);
            await File.WriteAllBytesAsync(Final, replacement, token);
            await File.WriteAllTextAsync(sideFiles.CreateTemporary(conflict, Source), "pending", token);
            await File.WriteAllBytesAsync(conflict, replacement, token);
            return ExportModifiers.None;
        }) { IntermediateDirectory = IntermediateDirectory };

        var failure = await Assert.ThrowsAsync<MediaOutputConflictException>(() => RunAsync(task, ffmpegLoaded: true));

        Assert.False(Directory.Exists(IntermediateDirectory));

        Assert.Equal(conflict, failure.Path);
        foreach (var path in new[] { first, Final, conflict })
            Assert.Equal(replacement, File.ReadAllBytes(path));
        Assert.Equal("ours", File.ReadAllText(movedFlac));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(movedMain));
        if (OperatingSystem.IsWindows())
            AssertOnlyFiles("out.51.flac", "out.P3.flac", "out.mkv", "moved.mkv", "moved.flac");
        else
            Assert.True(File.Exists(other));
    }

    /// <summary>
    /// 命令行的单段 TS 导出任务（经 TsClipCopyService 复制整个来源到 <paramref name="output"/>），第一次报告进度时取消；
    /// 取消异常离开导出服务、尚未交给外层时，让 <paramref name="later"/> 尝试在同一路径新建文件。
    /// </summary>
    private ClipTask CancelledCopy(string output, LaterWriter later, CancellationTokenSource cancellation)
    {
        // 来源足够长，第一次报告进度后复制仍在进行。
        RepairCommandTests.WriteStream(Source, 100_000, _ => true);
        var copy = Commands.TsSingleTask("cut", Source, output, 0, -1, null, 0, null, null, null);
        return copy with
        {
            WriteTransport = null,
            Run = async (sideFiles, _, token) =>
            {
                try
                {
                    var flac = Path.ChangeExtension(sideFiles.OutputPath, ".51.flac");
                    await File.WriteAllTextAsync(sideFiles.CreateTemporary(flac, Source), "pending", token);
                    return await copy.Run(sideFiles, new CancelOnFirstReport(cancellation), token);
                }
                catch (OperationCanceledException)
                {
                    later.TryWrite();
                    throw;
                }
            }
        };
    }

    private ClipTask Remuxed(Func<IProgress<double>?, CancellationToken, Task<ExportModifiers>> run) =>
        Commands.RemuxedTask(Text, new ClipTask("cut", Source, Intermediate, false, (_, progress, token) => run(progress, token)), Final, "mkv");

    private static Task<int> RunAsync(ClipTask task, bool ffmpegLoaded = false, CancellationToken token = default) =>
        Commands.RunClipTasksAsync(Text, [task], [], Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_ROOT"), ffmpegLoaded,
            json: null, token);

    private static async Task<ExportModifiers> RunCollectingAsync(ClipTask task)
    {
        var modifiers = ExportModifiers.None;
        Assert.Equal(1, await Commands.RunClipTasksAsync(Text, [task], [], Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_ROOT"),
            false, json: null, CancellationToken.None, (done, _) => modifiers = done));
        return modifiers;
    }

    private static async Task<string[]> CodecsAsync(string path) =>
        (await new MediaMuxService().ProbeAsync(path)).Streams.Select(stream => stream.Codec).ToArray();

    /// <summary>按导出服务的写法写出中间文件：直接以新建方式写入，或写到同目录的私有临时文件后发布（临时文件由写出方负责）。</summary>
    private async Task WriteIntermediateAsync(string path, byte[] data, bool publish)
    {
        if (!publish)
        {
            await using var stream = TsOutputFiles.Create(path, FileMode.Create, FileAccess.Write, FileShare.Read, 4096,
                FileOptions.None);
            await stream.WriteAsync(data);
            return;
        }
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".writer-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = MediaFileAccessHost.Current.OpenOutput(temporary, FileMode.CreateNew))
                await stream.WriteAsync(data);
            MediaFileAccessHost.Current.PublishOutput(temporary, path, overwrite: false);
        }
        finally
        {
            MediaFileAccessHost.Current.DiscardOutput(temporary);
        }
    }

    private void AssertOnlyFiles(params string[] names) =>
        Assert.Equal(names.Order(StringComparer.Ordinal),
            Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private sealed class CancelOnFirstReport(CancellationTokenSource cancellation) : IProgress<double>
    {
        public void Report(double value) => cancellation.Cancel();
    }

    /// <summary>
    /// 另一个写出方 B：在 A 的内层取消返回时尝试以 CreateNew 写入 "B"。路径仍被 A 的半成品占用时创建失败，
    /// 记为被占用，等 A 的调用链全部退出后再写入。
    /// </summary>
    private sealed class LaterWriter(string path)
    {
        private bool _blocked;

        public bool HeldByPartialWhenInnerReturned { get; private set; }

        public void TryWrite()
        {
            HeldByPartialWhenInnerReturned = File.Exists(path);
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write("B"u8);
            }
            catch (IOException) when (File.Exists(path))
            {
                _blocked = true;
            }
        }

        public void WriteIfBlocked()
        {
            if (!_blocked)
                return;
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write("B"u8);
        }
    }
}

/// <summary>需要 FFmpeg 9 运行库（TSCUTTER_FFMPEG_ROOT）与带帧号的 H.264 TS 素材；缺少时跳过并说明原因。</summary>
public sealed class FFmpegMediaFactAttribute : FactAttribute
{
    /// <summary>tools/prepare-test-media.py --group frameaccurate 生成的 H.264 TS；找不到时为空字符串。</summary>
    public static string Sample { get; } = FindSample();

    /// <summary>素材中 AAC 音轨的 PID（视频为 0x0100）。</summary>
    public const int AudioPid = 0x0101;

    public FFmpegMediaFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_ROOT")))
            Skip = "Set TSCUTTER_FFMPEG_ROOT to the FFmpeg 9 runtime directory.";
        else if (Sample.Length == 0)
            Skip = "artifacts/test-media/frameaccurate/h264.ts is generated by tools/prepare-test-media.py --group frameaccurate.";
    }

    private static string FindSample()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "artifacts", "test-media", "frameaccurate", "h264.ts");
            if (File.Exists(path))
                return path;
        }
        return "";
    }
}

/// <summary>需要 FFmpeg 9 运行库（TSCUTTER_FFMPEG_ROOT）与三条 MP2 立体声的 TS 素材；缺少时跳过并说明原因。</summary>
public sealed class ChannelMergeMediaFactAttribute : FactAttribute
{
    /// <summary>tools/prepare-test-media.py --group remux 生成的 channel-merge.ts（H.264 0x0100，MP2 0x0101–0x0103）；找不到时为空字符串。</summary>
    public static string Sample { get; } = FindSample();

    public ChannelMergeMediaFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_ROOT")))
            Skip = "Set TSCUTTER_FFMPEG_ROOT to the FFmpeg 9 runtime directory.";
        else if (Sample.Length == 0)
            Skip = "artifacts/test-media/remux/channel-merge.ts is generated by tools/prepare-test-media.py --group remux.";
    }

    private static string FindSample()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "artifacts", "test-media", "remux", "channel-merge.ts");
            if (File.Exists(path))
                return path;
        }
        return "";
    }
}
