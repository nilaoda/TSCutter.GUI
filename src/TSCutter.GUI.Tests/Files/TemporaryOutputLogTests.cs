using System;
using System.Diagnostics;
using System.IO;
using TSCutter.Core.IO;
using Xunit;

namespace TSCutter.GUI.Tests.Files;

public sealed class TemporaryOutputLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tscutter-outputs-" + Guid.NewGuid().ToString("N"));
    private readonly TemporaryOutputLog _log;

    public TemporaryOutputLogTests()
    {
        Directory.CreateDirectory(_root);
        _log = new TemporaryOutputLog(LogDirectory);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string LogDirectory => Path.Combine(_root, "log");

    private string Output(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "partial");
        return path;
    }

    private string[] Records => Directory.Exists(LogDirectory) ? Directory.GetFiles(LogDirectory) : [];

    [Fact]
    public void RecordsAreRemovedAsSoonAsTheOutputIsPublishedOrDiscarded()
    {
        var published = Output(".tscutter-published.tmp");
        var output = Path.Combine(_root, "clip.ts");
        using (_log.Add(published))
        {
            Assert.Single(Records);
            File.Move(published, output);
        }
        Assert.Empty(Records);

        var discarded = Output(".tscutter-discarded.tmp");
        using (_log.Add(discarded))
            File.Delete(discarded);
        Assert.Empty(Records);
        Assert.True(File.Exists(output));
    }

    [Fact]
    public void LeftoversAreRemovedOnlyAfterTheirProcessHasExited()
    {
        var file = Output(".tscutter-测试.tmp");
        var other = Output(".tscutter-other.tmp");
        // 记录仍被打开，相当于另一个程序正在导出；关闭时文件还在，相当于进程没有来得及清理。
        using (_log.Add(file))
        {
            _log.CleanUp();
            Assert.True(File.Exists(file));
        }
        Assert.Single(Records);

        _log.CleanUp();
        Assert.False(File.Exists(file));
        // 没有登记的文件不删除。
        Assert.True(File.Exists(other));
        Assert.Empty(Records);
    }

    [Fact]
    public void FilesOfARunningProcessAreKeptEvenWithoutAFileLock()
    {
        var file = Output(".tscutter-running.tmp");
        using var process = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") { RedirectStandardOutput = true, InheritedHandles = [] }
            : new ProcessStartInfo("sleep", "60") { InheritedHandles = [] })!;
        try
        {
            // 记录没有被占用，相当于文件锁不起作用。
            Directory.CreateDirectory(LogDirectory);
            File.WriteAllText(Path.Combine(LogDirectory, "running.output"), $"{Environment.MachineName}\0{process.Id}\0{file}\0");
            _log.CleanUp();
            Assert.True(File.Exists(file));
            Assert.Single(Records);
        }
        finally
        {
            process.Kill();
            process.WaitForExit();
        }

        _log.CleanUp();
        Assert.False(File.Exists(file));
        Assert.Empty(Records);
    }

    [Fact]
    public void RecordsOfAnotherMachineAreLeftAlone()
    {
        // 多台机器或多个容器共用应用数据目录时，另一方的进程号在本机没有意义。
        var file = Output(".tscutter-remote.tmp");
        Directory.CreateDirectory(LogDirectory);
        File.WriteAllText(Path.Combine(LogDirectory, "remote.output"), $"another-{Environment.MachineName}\0999999\0{file}\0");
        _log.CleanUp();
        Assert.True(File.Exists(file));
        Assert.Single(Records);
    }

    [Fact]
    public void AnIncompleteRecordDeletesNothing()
    {
        var file = Output(".tscutter-partial.tmp");
        Directory.CreateDirectory(LogDirectory);
        File.WriteAllText(Path.Combine(LogDirectory, "partial.output"), $"{Environment.MachineName}\01\0{file}");
        File.WriteAllText(Path.Combine(LogDirectory, "empty.output"), "");
        _log.CleanUp();
        Assert.True(File.Exists(file));
        Assert.Empty(Records);
    }

    [Fact]
    public void OnlyTemporaryFilesAreRemovedFromAWorkFolder()
    {
        var empty = Path.Combine(_root, ".tscutter-cut-empty");
        var used = Path.Combine(_root, ".tscutter-cut-used");
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(used);
        Output(Path.Combine(".tscutter-cut-empty", ".tscutter-audio.flac.tmp"));
        var audio = Output(Path.Combine(".tscutter-cut-used", ".tscutter-audio.flac.tmp"));
        var notes = Output(Path.Combine(".tscutter-cut-used", "notes.txt"));
        var media = Output("clip.ts");
        _log.Add(empty)!.Dispose();
        _log.Add(used)!.Dispose();
        _log.Add(media)!.Dispose();

        _log.CleanUp();
        Assert.False(Directory.Exists(empty));
        Assert.False(File.Exists(audio));
        Assert.True(File.Exists(notes));
        Assert.True(File.Exists(media));
        Assert.Empty(Records);
    }

    /// <summary>名称不带临时前缀的文件，用户可能已经改动或换成别的内容，只删除登记后没有变化的。</summary>
    [Fact]
    public void NamedFilesAreRemovedOnlyWhenUnchanged()
    {
        var unchanged = Output("unchanged_trial.mp4");
        var resized = Output("resized_trial.mp4");
        var replaced = Output("replaced_trial.mp4");
        var renamed = Output("renamed_trial.mp4");
        foreach (var file in new[] { unchanged, resized, replaced, renamed })
            _log.Add(file, isNamed: true)!.Dispose();
        Assert.Equal(4, Records.Length);
        File.AppendAllText(resized, "more");
        File.SetLastWriteTimeUtc(replaced, File.GetLastWriteTimeUtc(replaced).AddMinutes(1));
        var kept = Path.Combine(_root, "kept.mp4");
        File.Move(renamed, kept);

        _log.CleanUp();
        Assert.False(File.Exists(unchanged));
        Assert.True(File.Exists(resized));
        Assert.True(File.Exists(replaced));
        Assert.True(File.Exists(kept));
        Assert.Empty(Records);
    }

    [Fact]
    public void AFileThatCannotBeRemovedYetIsRemovedNextTime()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var file = Output(".tscutter-busy.tmp");
        _log.Add(file)!.Dispose();
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _log.CleanUp();
            Assert.True(File.Exists(file));
            Assert.Single(Records);
        }
        _log.CleanUp();
        Assert.False(File.Exists(file));
        Assert.Empty(Records);
    }
}
