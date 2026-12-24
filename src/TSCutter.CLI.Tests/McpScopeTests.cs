using System.Text.Json;
using ModelContextProtocol.Protocol;
using TSCutter.Core.IO;
using TSCutter.FFmpeg;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// 限定读写范围的 MCP 工具：路径参数、剪辑点文件和工程引用的来源都必须在输入、输出两个目录内，list_files 列出允许的目录，
/// 范围随请求交给子进程。不给范围时（本机命令行）不受限制。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class McpScopeTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        MediaFileUtil.CanonicalDirectory(Path.GetTempPath()), $"tscutter-mcp-scope-{Guid.NewGuid():N}");
    private readonly string _input;
    private readonly string _output;
    private readonly string _outside;

    public McpScopeTests()
    {
        _input = Directory.CreateDirectory(Path.Combine(_directory, "input")).FullName;
        _output = Directory.CreateDirectory(Path.Combine(_directory, "output")).FullName;
        _outside = Directory.CreateDirectory(Path.Combine(_directory, "outside")).FullName;
    }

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

    [FFmpegMediaFact]
    public async Task PathsMustStayInsideTheFolders()
    {
        LoadFFmpeg();
        var scope = new MediaWorkspace(_input, _output);
        var inside = Path.Combine(_input, "inside.ts");
        var outside = Path.Combine(_outside, "outside.ts");
        File.Copy(FFmpegMediaFactAttribute.Sample, inside);
        File.Copy(FFmpegMediaFactAttribute.Sample, outside);
        var clips = new[] { new { start = 1.5, end = 4.2, name = "Episode 1" } };

        Assert.NotEqual(true, (await CallAsync("media_info", new { path = inside }, scope)).IsError);
        await AssertOutside("media_info", new { path = outside }, scope, "path is outside");
        // 范围外的路径不论有没有文件都只说明在范围外。
        await AssertOutside("media_info", new { path = Path.Combine(_outside, "missing.ts") }, scope, "path is outside");
        await AssertOutside("list_files", new { folder = Path.Combine(_outside, "missing") }, scope, "folder is outside");
        await AssertOutside("write_clip_points", new { path = inside, output = Path.Combine(_outside, "a.tscutpoints"), clips },
            scope, "output is outside");
        // 范围的目录本身不是可写出的文件位置。
        await AssertOutside("write_project", new { path = inside, output = _output + ".tscut", clips }, scope, "output is outside");

        var points = Path.Combine(_output, "inside.tscutpoints");
        var project = Path.Combine(_output, "inside.tscut");
        Assert.NotEqual(true, (await CallAsync("write_clip_points", new { path = inside, output = points, clips }, scope)).IsError);
        Assert.NotEqual(true, (await CallAsync("write_project", new { path = inside, output = project, clips }, scope)).IsError);
        await AssertOutside("export", new { file = points, output = Path.Combine(_outside, "a.ts") }, scope, "output is outside");
        await AssertOutside("export", new { file = project, output = _outside, mode = "separate" }, scope, "output is outside");
        var exported = await CallAsync("export", new { file = project, output = _output, mode = "by_name" }, scope);
        Assert.NotEqual(true, exported.IsError);
        Assert.True(File.Exists(Path.Combine(_output, "Episode 1.ts")), Text(exported));

        // 剪辑点文件和工程在范围内、引用的来源在范围外：不读取来源，读取工程时说明不能使用。
        var foreignPoints = Path.Combine(_input, "foreign.tscutpoints");
        var foreignProject = Path.Combine(_input, "foreign.tscut");
        Assert.NotEqual(true, (await CallAsync("write_clip_points", new { path = outside, output = foreignPoints, clips }, null)).IsError);
        Assert.NotEqual(true, (await CallAsync("write_project", new { path = outside, output = foreignProject, clips }, null)).IsError);
        await AssertOutside("export", new { file = foreignPoints, output = Path.Combine(_output, "b.ts") }, scope,
            "The source video of the clip point file is outside");
        await AssertOutside("export", new { file = foreignProject, output = Path.Combine(_output, "c.ts") }, scope,
            "A source of the project is outside");
        var summary = Text(await CallAsync("read_project", new { file = foreignProject }, scope));
        Assert.Contains("Source available: No (it is outside the folders this server can use)", summary);
        Assert.Contains("Source available: Yes", Text(await CallAsync("read_project", new { file = foreignProject }, null)));
        Assert.Contains("Source available: Yes", Text(await CallAsync("read_project", new { file = project }, scope)));

        // 工程文件夹中有同名的来源时改用它，即使原位置的文件还在范围外，与桌面端打开移动过的工程相同。
        File.Copy(outside, Path.Combine(_input, "outside.ts"));
        Assert.Contains("Source available: Yes", Text(await CallAsync("read_project", new { file = foreignProject }, scope)));
        var relocated = await CallAsync("export", new { file = foreignProject, output = Path.Combine(_output, "d.ts") }, scope);
        Assert.NotEqual(true, relocated.IsError);
        Assert.Contains($"was found in the project folder: {Path.Combine(_input, "outside.ts")}", Text(relocated));
        Assert.True(File.Exists(Path.Combine(_output, "d.ts")));

        Assert.False(File.Exists(Path.Combine(_output, "b.ts")));
        Assert.False(File.Exists(Path.Combine(_output, "c.ts")));
        Assert.Equal([outside], Directory.EnumerateFileSystemEntries(_outside));
    }

    [Fact]
    public async Task DiscProjectsAreListedButNotExportedInsideAScope()
    {
        var scope = new MediaWorkspace(_input, _output);
        var project = Path.Combine(_input, "disc.tscut");
        CutExportCommandTests.WriteDiscProject(project, Path.Combine(_input, "movie"));

        Assert.Contains("Source available: Yes", Text(await CallAsync("read_project", new { file = project }, null)));
        var summary = Text(await CallAsync("read_project", new { file = project }, scope));
        Assert.Contains("Disc title: DVD 2", summary);
        Assert.Contains("Source available: No (this server cannot read discs)", summary);
        var result = await CallAsync("export", new { file = project, output = Path.Combine(_output, "a.vob") }, scope);
        Assert.True(result.IsError);
        Assert.Contains("cannot read discs", Text(result));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_output));
    }

    [Fact]
    public async Task ListFilesShowsTheFoldersItCanUse()
    {
        var scope = new MediaWorkspace(_input, _output);
        Directory.CreateDirectory(Path.Combine(_input, "season 1"));
        await File.WriteAllBytesAsync(Path.Combine(_input, "season 1", "episode.ts"), new byte[3 * 1024]);
        await File.WriteAllTextAsync(Path.Combine(_output, "cut.tscut"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_outside, "secret.ts"), "");

        var roots = Text(await CallAsync("list_files", new { }, scope));
        Assert.Contains($"Folder: {_input}", roots);
        Assert.Contains($"Folder: {_output}", roots);
        Assert.Contains($"{Path.Combine(_input, "season 1")}{Path.DirectorySeparatorChar}  (folder)", roots);
        Assert.Contains($"{Path.Combine(_output, "cut.tscut")}  2 bytes", roots);
        Assert.DoesNotContain("secret", roots);

        var season = Text(await CallAsync("list_files", new { folder = Path.Combine(_input, "season 1") }, scope));
        Assert.Contains($"{Path.Combine(_input, "season 1", "episode.ts")}  3.0 KiB", season);
        await AssertOutside("list_files", new { folder = _outside }, scope, "folder is outside");
        await AssertOutside("list_files", new { folder = _directory }, scope, "folder is outside");

        Assert.Contains("secret.ts", Text(await CallAsync("list_files", new { folder = _outside }, null)));
        var missing = await CallAsync("list_files", new { }, null);
        Assert.True(missing.IsError);
        Assert.Equal("folder is required.", Text(missing));
    }

    /// <summary>范围随请求交给子进程；子进程中的目录已无法使用时不执行工具，而不是放开限制。</summary>
    [FFmpegMediaFact]
    public async Task WorkersKeepTheScope()
    {
        var worker = new McpWorker(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "tscutter.exe" : "tscutter"),
            ["mcp", "--lang", "en-US"]);
        var inside = Path.Combine(_input, "inside.ts");
        File.Copy(FFmpegMediaFactAttribute.Sample, inside);
        var scope = new MediaWorkspace(_input, _output);

        var allowed = await McpTools.CallToolInWorkerAsync(worker, "media_info", Arguments(new { path = inside }),
            CancellationToken.None, scope: scope);
        Assert.NotEqual(true, allowed.IsError);
        var refused = await McpTools.CallToolInWorkerAsync(worker, "media_info",
            Arguments(new { path = FFmpegMediaFactAttribute.Sample }), CancellationToken.None, scope: scope);
        Assert.True(refused.IsError);
        Assert.Contains("path is outside", Text(refused));

        Directory.Delete(_output);
        var gone = await McpTools.CallToolInWorkerAsync(worker, "media_info", Arguments(new { path = inside }),
            CancellationToken.None, scope: scope);
        Assert.True(gone.IsError);
        Assert.Contains("The folders this server can use are not available", Text(gone));
    }

    private static async Task AssertOutside(string tool, object arguments, MediaWorkspace scope, string message)
    {
        var result = await CallAsync(tool, arguments, scope);
        Assert.True(result.IsError, $"{tool}: {Text(result)}");
        Assert.Contains(message, Text(result));
        Assert.Contains("Call list_files", Text(result));
    }

    private static Dictionary<string, JsonElement> Arguments(object arguments) =>
        JsonSerializer.SerializeToElement(arguments).EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone());

    private static Task<CallToolResult> CallAsync(string tool, object arguments, MediaWorkspace? scope) =>
        McpTools.CallToolAsync(tool, Arguments(arguments), CancellationToken.None, scope);

    private static string Text(CallToolResult result) => string.Join('\n',
        result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static void LoadFFmpeg()
    {
        FFmpegNativeBootstrapper.Configure(null, exclusive: false);
        try
        {
            FFmpegNativeBootstrapper.Initialize();
        }
        catch (FFmpegRuntimeException)
        {
        }
        Assert.Null(FFmpegNativeBootstrapper.Failure);
    }
}
