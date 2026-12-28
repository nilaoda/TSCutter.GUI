using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.Utils;

public static partial class CommonUtil
{
    [GeneratedRegex(@"^\d+:\d+:\d+\.\d+$")]
    private static partial Regex TimeStrRegex();

    public static string FormatSeconds(double seconds, bool forFile = false)
    {
        var timeSpan = TimeSpan.FromSeconds(seconds);
        var ch = forFile ? '.' : ':';
        return $"{(int)timeSpan.TotalHours:D2}{ch}{timeSpan.Minutes:D2}{ch}{timeSpan.Seconds:D2}.{timeSpan.Milliseconds:D3}";
    }

    public static bool TryParseFormattedTime(string input, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(input) || !TimeStrRegex().IsMatch(input))
            return false;

        char ch = input.Contains('.') && !input.Contains(':') ? '.' : ':';
        var parts = input.Split(ch);

        if (parts.Length != 3 || !parts[2].Contains('.'))
            return false;

        var lastParts = parts[2].Split('.');
        if (lastParts.Length != 2)
            return false;

        if (int.TryParse(parts[0], out int hours) &&
            int.TryParse(parts[1], out int minutes) &&
            int.TryParse(lastParts[0], out int secondsPart) &&
            int.TryParse(lastParts[1], out int milliseconds))
        {
            seconds = new TimeSpan(0, hours, minutes, secondsPart, milliseconds).TotalSeconds;
            return true;
        }

        return false;
    }

    public static Task CopyFileAsync(FileInfo startFile, string destinationFile, long start = 0, long end = -1, Action<double, long>? progress = null, CancellationToken cancellationToken = default, ExportTsCheckSession? checkSession = null) =>
        TsClipCopyService.CopyRangeAsync(startFile.FullName, destinationFile, start, end, progress, cancellationToken, checkSession);

    public static string FormatFileSize(double fileSize)
    {
        return fileSize switch
        {
            < 0 => throw new ArgumentOutOfRangeException(nameof(fileSize)),
            >= 1024 * 1024 * 1024 => $"{fileSize / (1024 * 1024 * 1024):########0.00}GB",
            >= 1024 * 1024 => $"{fileSize / (1024 * 1024):####0.00}MB",
            >= 1024 => $"{fileSize / 1024:####0.00}KB",
            _ => $"{fileSize:####0.00}B"
        };
    }

    public static string FormatBitrate(double bitsPerSecond)
    {
        if (bitsPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(bitsPerSecond));
        return bitsPerSecond >= 1_000_000
            ? $"{bitsPerSecond / 1_000_000:0.##} Mb/s"
            : $"{bitsPerSecond / 1_000:0.##} kb/s";
    }

    public static string FormatOptionalBitrate(double bitsPerSecond) => bitsPerSecond > 0
        ? FormatBitrate(bitsPerSecond)
        : "-";

    /// <summary>用系统默认程序打开文件；路径作为单独参数传递，含空格或引号的文件名无需转义。</summary>
    public static void OpenFile(string filePath)
    {
        if (WebUiSession.Current is not null)
            return;
        ProcessStartInfo startInfo;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            startInfo = new ProcessStartInfo(filePath) { UseShellExecute = true };
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            startInfo = new ProcessStartInfo("open") { ArgumentList = { filePath } };
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            startInfo = new ProcessStartInfo("xdg-open") { ArgumentList = { filePath } };
        else
            throw new PlatformNotSupportedException("Not supported");
        using var process = Process.Start(startInfo);
    }

    public static void OpenFileLocation(string filePath)
    {
        if (WebUiSession.Current is not null)
            return;
        if (!File.Exists(filePath))
        {
            return;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Win32Util.OpenFolderInExplorer(filePath);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            // macOS
            Process.Start("open", $"-R \"{filePath}\"");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            // Linux
            Process.Start("xdg-open", $"\"{Path.GetDirectoryName(filePath)}\"");
        }
        else
        {
            throw new PlatformNotSupportedException("Not supported");
        }
    }

    /// <summary>Opens a folder in the platform file manager (no file needs to exist inside it).</summary>
    public static void OpenDirectory(string directory)
    {
        if (WebUiSession.Current is not null || !Directory.Exists(directory))
            return;
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                Win32Util.OpenFolderInExplorer(directory);
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                Process.Start("open", $"\"{directory}\"");
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                Process.Start("xdg-open", $"\"{directory}\"");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"Could not open {directory}: {ex.Message}");
        }
    }
}
