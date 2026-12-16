using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using static TSCutter.FFmpeg.Editing.Export.ClipCutPlanning;
using TSCutter.FFmpeg.Media;

namespace TSCutter.CLI;

/// <summary>截图时刻：--at 给出的秒数，或 --count 张均匀分布，或每隔 --every 秒；都没有时取第一帧。</summary>
internal sealed record SnapshotRequest(IReadOnlyList<double> At, int? Count, double? Every, bool KeyFrame)
{
    /// <summary>写出多张图片，-o 是文件夹。由命令行决定，与视频长短无关。</summary>
    public bool Multiple => At.Count > 1 || Count is not null || Every is not null;
}

internal static partial class Commands
{
    /// <summary>
    /// 截取画面并保存为图片，与桌面端截图相同（HDR 映射为 SDR、校正为方形像素、不去隔行）。
    /// 时刻的含义与 cut 相同；默认取在该时刻或之后显示的第一帧，与帧精确剪辑的起点相同，--keyframe 时取不晚于该时刻的关键帧。
    /// 图片先写到目标目录的临时文件，全部截取成功后才发布；失败时删除本次的临时文件，已有文件保持不变。
    /// </summary>
    internal static async Task<int> SnapshotAsync(CLIText text, string inputPath, string outputPath, SnapshotRequest request,
        SnapshotImageFormat? format, int? quality, int? width, int? height, int? programId, int? videoPid, string? ffmpegRoot,
        JsonObject? json, CancellationToken token, bool overwrite = false)
    {
        inputPath = Path.GetFullPath(inputPath);
        outputPath = Path.GetFullPath(outputPath);
        await OpenSource(inputPath).DisposeAsync();

        var existingFolder = Directory.Exists(outputPath);
        var folder = request.Multiple || existingFolder;
        var extensionFormat = ImageFormatOf(outputPath);
        if (request.Multiple && !existingFolder && (extensionFormat is not null || File.Exists(outputPath)))
        {
            CLIConsole.Error(text.String_Snapshot_FolderRequired(outputPath));
            return ExitCodes.InvalidArguments;
        }
        if (!folder && extensionFormat is null)
        {
            CLIConsole.Error(text.String_Snapshot_UnsupportedOutput(outputPath));
            return ExitCodes.InvalidArguments;
        }
        if (!folder && format is { } requested && requested != extensionFormat)
        {
            CLIConsole.Error(text.String_Snapshot_FormatMismatch(Path.GetExtension(outputPath), FormatName(requested)));
            return ExitCodes.InvalidArguments;
        }
        var imageFormat = format ?? (folder ? null : extensionFormat) ?? SnapshotImageFormat.Png;
        if (quality is not null && imageFormat != SnapshotImageFormat.Jpeg)
        {
            CLIConsole.Error(text.String_Snapshot_QualityNeedsJpg);
            return ExitCodes.InvalidArguments;
        }

        var createdFolder = false;
        var temporary = new List<string>();
        try
        {
            if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
                return unavailable;
            using var index = OpenIndex(inputPath, null, videoPid, programId, token);
            var frames = ResolveSnapshotFrames(text, index, request);
            var paths = SnapshotPaths(index, frames, inputPath, outputPath, folder, imageFormat);

            if (folder && !existingFolder)
            {
                Directory.CreateDirectory(outputPath);
                createdFolder = true;
            }
            foreach (var path in paths)
                CheckOutput(path, [inputPath], overwrite);

            var options = new SnapshotImageOptions(imageFormat, quality ?? JpegFrameEncoder.DefaultQuality, width, height);
            var images = new List<SnapshotImage>(frames.Count);
            var status = new ProgressLine(text);
            try
            {
                using var reader = new FrameSnapshotReader(index, token);
                for (var i = 0; i < frames.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (status.Enabled)
                        status.Report("capture", text.String_Snapshot_Capturing, i * 100.0 / frames.Count);
                    SnapshotImage image;
                    try
                    {
                        image = reader.Capture(frames[i], options);
                    }
                    catch (Exception exception) when (exception is InvalidDataException or FFmpegException or InvalidOperationException
                                                          && !token.IsCancellationRequested)
                    {
                        throw new ClipPlanException(text.String_Snapshot_Failed(TsTime(index.Seconds(frames[i].Pts)),
                            exception.Message), ExitCodes.InvalidInput);
                    }
                    var temp = Path.Combine(Path.GetDirectoryName(paths[i])!, $".tscutter-snapshot-{Guid.NewGuid():N}.tmp");
                    temporary.Add(temp);
                    await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        await stream.WriteAsync(image.Data, token).ConfigureAwait(false);
                    // 图片已写入临时文件，汇总只用时间与尺寸，不保留图片内容。
                    images.Add(image with { Data = [] });
                }
            }
            finally
            {
                status.End();
            }

            token.ThrowIfCancellationRequested();
            var access = OutputAccess(overwrite);
            for (var i = 0; i < paths.Count; i++)
            {
                access.PublishOutput(temporary[i], paths[i], overwrite);
                temporary[i] = "";
            }
            WriteSnapshotSummary(index, images, paths, imageFormat, json);
            return ExitCodes.Success;
        }
        catch (Exception exception) when (DescribeClipFailure(text, exception) is { } failure)
        {
            if (failure.Message.Length > 0)
                CLIConsole.Error(failure.Message);
            return failure.ExitCode;
        }
        finally
        {
            foreach (var path in temporary.Where(path => path.Length > 0))
                TryDelete(path);
            // 本次新建、最后仍为空的文件夹一并删除。
            if (createdFolder && Directory.Exists(outputPath) && !Directory.EnumerateFileSystemEntries(outputPath).Any())
                TryDeleteFolder(outputPath);
        }
    }

    /// <summary>
    /// 把截图时刻换成实际的画面，按显示时间排序并去掉重复的画面。晚于视频结尾的时刻按 cut 的起点规则报告；
    /// 时刻在最后一帧之后、时长之内时取最后一帧；视频太短、按张数或间隔取不到时刻时取第一帧。
    /// </summary>
    internal static IReadOnlyList<ClipFrame> ResolveSnapshotFrames(CLIText text, MediaClipIndex index, SnapshotRequest request)
    {
        List<double> times = request.At.Count > 0 ? [.. request.At]
            : request.Count is { } count ? SamplingPoints.Uniform(index.Duration, count)
            : request.Every is { } every ? SamplingPoints.Interval(index.Duration, every)
            : [0];
        if (times.Count == 0)
            times.Add(0);
        var frames = new List<ClipFrame>(times.Count);
        foreach (var seconds in times)
        {
            if (seconds >= index.Duration + ClipRangePlanner.BoundaryTolerance)
                throw new ClipPlanException(text.String_Snapshot_TimeBeyondEnd(TsTime(seconds), TsTime(index.Duration)),
                    ExitCodes.InvalidInput);
            var pts = index.ToPts(seconds);
            frames.Add(request.KeyFrame ? index.KeyFrameAtOrBefore(pts)
                : index.FrameAtOrAfter(pts) ?? index.FrameAtOrBefore(pts) ?? index.KeyFrameAtOrBefore(pts));
        }
        return frames.DistinctBy(frame => frame.Pts).OrderBy(frame => frame.Pts).ToArray();
    }

    /// <summary>
    /// 输出路径：单张且 -o 不是文件夹时就是 -o；否则在文件夹中按“来源名_时.分.秒.毫秒”命名，与桌面端截图的默认文件名相同。
    /// 同一毫秒内的不同画面依次加 _2、_3 区分。
    /// </summary>
    private static IReadOnlyList<string> SnapshotPaths(MediaClipIndex index, IReadOnlyList<ClipFrame> frames, string inputPath,
        string outputPath, bool folder, SnapshotImageFormat format)
    {
        if (!folder)
            return [outputPath];
        var source = Path.GetFileNameWithoutExtension(inputPath);
        var extension = FormatName(format);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new List<string>(frames.Count);
        foreach (var frame in frames)
        {
            var stem = $"{source}_{FileTime(index.Seconds(frame.Pts))}";
            var name = $"{stem}.{extension}";
            for (var n = 2; !used.Add(name); n++)
                name = $"{stem}_{n}.{extension}";
            paths.Add(Path.Combine(outputPath, name));
        }
        return paths;
    }

    private static void WriteSnapshotSummary(MediaClipIndex index, IReadOnlyList<SnapshotImage> images,
        IReadOnlyList<string> paths, SnapshotImageFormat format, JsonObject? json)
    {
        if (json is not null)
        {
            json["format"] = FormatName(format);
            json["images"] = JsonRows(images.Select((image, i) => (image, path: paths[i])), entry => new JsonObject
            {
                ["time"] = JsonSeconds(index.Seconds(entry.image.Pts)),
                ["pts"] = entry.image.Pts,
                ["keyframe"] = entry.image.KeyFrame,
                ["width"] = entry.image.Width,
                ["height"] = entry.image.Height,
                ["output"] = entry.path
            });
            return;
        }
        for (var i = 0; i < images.Count; i++)
            WriteTextField(TsTime(index.Seconds(images[i].Pts)),
                string.Create(CultureInfo.InvariantCulture, $"{images[i].Width}x{images[i].Height}  {paths[i]}"));
    }

    private static SnapshotImageFormat? ImageFormatOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => SnapshotImageFormat.Png,
        ".jpg" or ".jpeg" => SnapshotImageFormat.Jpeg,
        _ => null
    };

    private static string FormatName(SnapshotImageFormat format) => format == SnapshotImageFormat.Jpeg ? "jpg" : "png";

    /// <summary>
    /// 文件名中的时间：时.分.秒.毫秒，与桌面端截图的默认文件名相同，不足一毫秒的部分舍去。
    /// 舍去前留出极小的余量，避免 1.001 秒这类时间因二进制小数略小而写成 1.000。
    /// </summary>
    internal static string FileTime(double seconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Floor(Math.Max(0, seconds) * 1000 + 1e-6));
        return string.Create(CultureInfo.InvariantCulture,
            $"{(int)time.TotalHours:00}.{time.Minutes:00}.{time.Seconds:00}.{time.Milliseconds:000}");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFolder(string path)
    {
        try
        {
            Directory.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
