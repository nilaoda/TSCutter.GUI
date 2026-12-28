using System.Diagnostics;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Files;
using Xunit;

namespace TSCutter.GUI.Tests.Files;

public sealed class MediaFileUtilTests
{
    [Fact]
    public void RootLevelOutputDoesNotResolveTheVolumeRootAsALink()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var path = Path.Combine(root, "tscutter-" + Guid.NewGuid().ToString("N") + ".mp4");
        Assert.Equal(Path.GetFullPath(path), MediaFileUtil.CanonicalPath(path));
        Assert.Equal(Path.GetFullPath(root), MediaFileUtil.CanonicalPath(root));
        Assert.True(MediaFileUtil.IsWithinDirectory(path, root));
    }

    [Fact]
    public void LinksReachedThroughANetworkShareResolveToTheSharePath()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var directory = Directory.CreateTempSubdirectory("tscutter-link-").FullName;
        var link = Path.Combine(directory, "linked");
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(directory, "target")).FullName;
            File.WriteAllText(Path.Combine(target, "source.ts"), "");
            using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                       { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
                process.WaitForExit();
            Assert.True(Directory.Exists(link));
            Assert.True(MediaFileUtil.PathsEqual(Path.Combine(link, "source.ts"), Path.Combine(target, "source.ts")));

            // 本机的管理共享不可用时，不检查经网络路径访问的情况。
            var share = $@"\\localhost\{directory[0]}$";
            if (!Directory.Exists(share + directory[2..]))
                return;
            var source = share + Path.Combine(link, "source.ts")[2..];
            var expected = share + Path.Combine(target, "source.ts")[2..];
            Assert.Equal(expected, MediaFileUtil.CanonicalPath(source), ignoreCase: true);
            Assert.Equal(share + Path.Combine(target, "output.ts")[2..],
                MediaFileUtil.CanonicalPath(share + Path.Combine(link, "output.ts")[2..]), ignoreCase: true);
            Assert.True(MediaFileUtil.ConflictsWithSource(source, expected));
            Assert.True(MediaFileUtil.IsWithinDirectory(source, share + target[2..]));
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ExportValidationAcceptsDifferentRootLevelPathsAndStillProtectsTheSource()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var source = Path.Combine(root, "tscutter-source-" + Guid.NewGuid().ToString("N") + ".mp4");
        var output = Path.Combine(root, "tscutter-output-" + Guid.NewGuid().ToString("N") + ".mp4");
        var settings = new RemuxExportSettings { Container = "mp4", ReferenceVideoIndex = 0, StreamIndices = [0] };
        var segment = new RemuxExportSegment(source, 0, 1, settings);
        RemuxExportService.Validate(new RemuxExportRequest(output, [segment]));
        Assert.Equal(RemuxExportError.SameFile, Assert.Throws<RemuxExportException>(() =>
            RemuxExportService.Validate(new RemuxExportRequest(source, [segment]))).Code);
    }
}
