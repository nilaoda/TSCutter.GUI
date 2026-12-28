using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ModelContextProtocol.Protocol;
using TSCutter.Core.IO;

namespace TSCutter.Mcp;

/// <summary>list_files 与读写范围：远程连接的服务只允许使用指定的两个目录，大模型先列出文件，再把列出的路径交给其他工具。</summary>
internal static partial class McpTools
{
    /// <summary>每个目录最多列出的条目数，超过时说明还有多少没有列出。</summary>
    private const int MaximumListedEntries = 500;

    private static readonly McpTextParameter ListedFolder = new("folder",
        "Absolute path of the folder to list. Optional only when this server is limited to some folders; then it lists those folders.");

    /// <summary>list_files：列出一个目录的子目录和文件。</summary>
    private static McpToolDefinition ListFilesTool => McpTool("list_files", "List files for TSCutter",
        "TSCutter: lists the subfolders and files of a folder with their sizes and modification times, to find recordings, projects (.tscut) and clip point files (.tscutpoints). When this server is limited to some folders, call it without folder to list them.",
        [ListedFolder],
        readOnly: true, (args, _) => McpListFiles(args));

    /// <summary>
    /// 有范围时 <paramref name="path"/> 必须是范围内的文件路径，否则说明允许的目录，提示用 list_files 查找。
    /// 在检查文件是否存在之前调用：范围外的路径一律只说明在范围外，不透露那里有没有文件。
    /// </summary>
    private static void RequireInScope(MediaWorkspace? scope, string path, string what)
    {
        if (scope is not null && !scope.AllowsInput(path))
            throw OutsideScope(scope, what, path);
    }

    /// <summary>
    /// 有范围时 <paramref name="path"/> 必须是允许的目录本身或其下的目录。先于存在检查调用；
    /// 目录存在后由 <paramref name="exists"/> 为 true 的第二次调用确认它和路径上的各级目录都不是符号链接或联接点。
    /// </summary>
    private static void RequireFolderInScope(MediaWorkspace? scope, string path, string what, bool exists = false)
    {
        if (scope is null)
            return;
        var folder = Path.TrimEndingDirectorySeparator(path);
        var allowed = exists ? scope.AllowsDirectory(folder)
            : folder == scope.InputDirectory || folder == scope.OutputDirectory || scope.AllowsInput(folder);
        if (!allowed)
            throw OutsideScope(scope, what, path);
    }

    private static McpToolException OutsideScope(MediaWorkspace scope, string what, string path) =>
        new($"{what} is outside the folders this server can use ({ScopeFolders(scope)}): {path}. " +
            "Call list_files and pass a path it lists.");

    /// <summary>允许的目录：输入、输出是同一个目录时只写一次。</summary>
    private static string ScopeFolders(MediaWorkspace scope) => scope.InputDirectory == scope.OutputDirectory
        ? scope.InputDirectory
        : $"{scope.InputDirectory} and {scope.OutputDirectory}";

    /// <summary>
    /// list_files：列出一个目录的子目录和文件（大小、修改时间）。有范围时不给出 folder 就列出允许的两个目录，
    /// 给出时必须在范围内，且不列出符号链接和联接点（范围内也不能经由它们访问）。隐藏和系统文件不列出。
    /// </summary>
    private static CallToolResult McpListFiles(McpArguments args)
    {
        var scope = args.Scope;
        IReadOnlyList<string> folders;
        if (args.Get(ListedFolder) is null)
        {
            if (scope is null)
                throw new McpToolException("folder is required.");
            folders = scope.InputDirectory == scope.OutputDirectory ? [scope.InputDirectory] : [scope.InputDirectory, scope.OutputDirectory];
        }
        else
        {
            var folder = args.AbsolutePath(ListedFolder);
            RequireFolderInScope(scope, folder, ListedFolder.Name);
            if (!Directory.Exists(folder))
                throw new McpToolException($"Folder not found: {folder}");
            RequireFolderInScope(scope, folder, ListedFolder.Name, exists: true);
            folders = [folder];
        }

        var text = new StringBuilder();
        foreach (var folder in folders)
        {
            if (text.Length > 0)
                text.AppendLine();
            text.AppendLine(CultureInfo.InvariantCulture, $"Folder: {folder}");
            var entries = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System |
                                       (scope is null ? 0 : FileAttributes.ReparsePoint)
                })
                .OrderBy(entry => entry is FileInfo)
                .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (entries.Count == 0)
                text.AppendLine("  (empty)");
            foreach (var entry in entries.Take(MaximumListedEntries))
            {
                var modified = entry.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                var line = entry is FileInfo file
                    ? $"  {file.FullName}  {SizeText(file.Length)}  {modified}"
                    : $"  {entry.FullName}{Path.DirectorySeparatorChar}  (folder)  {modified}";
                text.AppendLine(line);
            }
            if (entries.Count > MaximumListedEntries)
                text.AppendLine(CultureInfo.InvariantCulture,
                    $"  ... {entries.Count - MaximumListedEntries} more entries are not listed; list a subfolder instead.");
        }
        return McpText(text.ToString().TrimEnd());
    }

    private static string SizeText(long bytes) => bytes switch
    {
        >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.00} GiB"),
        >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.0} MiB"),
        >= 1L << 10 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 10):0.0} KiB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes")
    };
}
