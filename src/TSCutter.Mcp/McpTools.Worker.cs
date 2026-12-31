using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using TSCutter.Core.IO;

namespace TSCutter.Mcp;

/// <summary>
/// 执行工具调用的子进程：可执行文件和它的参数，由宿主给出。服务在这些参数之后加上 <see cref="McpTools.ToolResultOption"/>
/// 和结果文件，要进度时再加上 <see cref="McpTools.ToolProgressOption"/> 和进度文件；宿主收到这两个选项时加载 FFmpeg，
/// 再调用 <see cref="McpTools.RunWorkerAsync"/>。每次调用另起一个进程，读取请求、写出结果后退出；服务关闭它的标准输入表示取消。
/// </summary>
internal sealed record McpWorker(string Executable, IReadOnlyList<string> Arguments);

/// <summary>
/// 工具在子进程中执行：标准输出只能传送协议消息，而解码器等原生库可能直接往标准输出或标准错误写日志（例如 AVS2 解码器），
/// 托管代码拦不住，各平台的 C 运行库也各不相同。子进程的标准输出和标准错误都由服务读取，碰不到协议；
/// 调用失败时附上其中最后几行。解码崩溃也只结束这一次调用，服务继续运行。
/// 客户端要求进度时，子进程把进度写到单独的临时文件（见 <see cref="McpProgress"/>），服务边读边转为 MCP 进度通知。
/// </summary>
internal static partial class McpTools
{
    /// <summary>子进程写出结果的文件。</summary>
    internal const string ToolResultOption = "--tool-result";

    /// <summary>子进程写出进度的文件；不给出时不报告进度。</summary>
    internal const string ToolProgressOption = "--tool-progress";

    /// <summary>子进程的退出码：写出了结果、收到取消。其他退出码由宿主决定（例如 FFmpeg 不可用）。</summary>
    internal const int WorkerSucceeded = 0;
    internal const int WorkerCancelled = 130;

    private const int MaximumWorkerOutput = 4000;

    /// <summary>取消时等待子进程自行停止、删除本次半成品的时限，超过后强制结束。</summary>
    private static readonly TimeSpan WorkerCancelGrace = TimeSpan.FromSeconds(5);

    private static JsonTypeInfo<CallToolResult> CallToolResultInfo =>
        (JsonTypeInfo<CallToolResult>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(CallToolResult));

    /// <summary>
    /// 服务一侧：启动子进程，经标准输入交给它一行工具名和参数，结果由它写到临时文件。标准输入保持打开到子进程退出；
    /// 取消时先关闭标准输入，让子进程按取消处理（导出会删除本次的半成品），限时内没有退出才强制结束。
    /// 给出 <paramref name="progress"/> 时，子进程的进度依次交给它，见 <see cref="FollowWorkerProgressAsync"/>。
    /// 给出 <paramref name="scope"/> 时随请求交给子进程，子进程只允许读写它的两个目录。
    /// </summary>
    internal static async Task<CallToolResult> CallToolInWorkerAsync(McpWorker worker, string name,
        IDictionary<string, JsonElement>? arguments, CancellationToken token,
        Func<ProgressNotificationValue, Task>? progress = null, MediaWorkspace? scope = null)
    {
        var resultPath = Path.Combine(Path.GetTempPath(), $"tscutter-mcp-{Guid.NewGuid():N}.json");
        var progressPath = progress is null ? null : Path.ChangeExtension(resultPath, ".progress");
        try
        {
            // 先建好空文件，子进程启动前就能打开读取。
            if (progressPath is not null)
                File.WriteAllBytes(progressPath, []);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 进度只是附带信息：建不了进度文件时照常执行，只是不报告进度。
            progressPath = null;
        }
        var start = new ProcessStartInfo(worker.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            // 不继承当前程序打开的文件，否则工具运行期间这些文件关闭后仍被占住。
            InheritedHandles = []
        };
        foreach (var argument in worker.Arguments)
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add(ToolResultOption);
        start.ArgumentList.Add(resultPath);
        if (progressPath is not null)
        {
            start.ArgumentList.Add(ToolProgressOption);
            start.ArgumentList.Add(progressPath);
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new Win32Exception();
        }
        catch (Win32Exception exception)
        {
            DeleteWorkerFile(progressPath);
            return McpError($"Could not start the tool process {worker.Executable}: {exception.Message}");
        }
        using (process)
        {
            var output = new WorkerOutput();
            var reading = Task.WhenAll(output.ReadAsync(process.StandardOutput), output.ReadAsync(process.StandardError));
            var following = progressPath is null ? Task.CompletedTask
                : FollowWorkerProgressAsync(progressPath, progress!, process.WaitForExitAsync(CancellationToken.None));
            var input = process.StandardInput.BaseStream;
            try
            {
                try
                {
                    await using (var writer = new Utf8JsonWriter(input))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("name", name);
                        writer.WriteStartObject("arguments");
                        foreach (var (key, value) in arguments ?? new Dictionary<string, JsonElement>())
                        {
                            writer.WritePropertyName(key);
                            value.WriteTo(writer);
                        }
                        writer.WriteEndObject();
                        if (scope is not null)
                        {
                            writer.WriteStartObject("scope");
                            writer.WriteString("input", scope.InputDirectory);
                            writer.WriteString("output", scope.OutputDirectory);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndObject();
                    }
                    // 不缩进的 JSON 没有换行，请求恰好是一行。
                    input.WriteByte((byte)'\n');
                    await input.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // 子进程提前退出（例如 FFmpeg 运行库不可用）时写入会失败，由退出码和它的输出说明原因。
                }
                try
                {
                    await process.WaitForExitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    CloseWorkerInput(input);
                    using var grace = new CancellationTokenSource(WorkerCancelGrace);
                    try
                    {
                        await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (grace.IsCancellationRequested)
                    {
                        // 子进程没有及时停止，下面强制结束。
                    }
                    throw;
                }
                await reading.ConfigureAwait(false);
                await FinishWorkerProgressAsync(following).ConfigureAwait(false);
                if (process.ExitCode == WorkerSucceeded && File.Exists(resultPath))
                {
                    await using var stream = File.OpenRead(resultPath);
                    return await JsonSerializer.DeserializeAsync(stream, CallToolResultInfo, token).ConfigureAwait(false)
                           ?? McpError("The tool process returned no result.");
                }
                var detail = output.Text;
                var reason = process.ExitCode == WorkerSucceeded
                    ? "The tool process returned no result"
                    : $"The tool process exited with code {process.ExitCode}";
                return McpError(reason + (detail.Length == 0 ? "." : $". Its last output:\n{detail}"));
            }
            finally
            {
                CloseWorkerInput(input);
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
                    {
                        // 进程已在此期间退出。
                    }
                }
                // 进程结束后管道随之关闭，读取输出的任务随即完成；等它们结束再释放进程，取消时也不留下未观察的异常。
                try
                {
                    await reading.ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException)
                {
                    // 调用已失败或取消，输出不再需要。
                }
                await FinishWorkerProgressAsync(following).ConfigureAwait(false);
                DeleteWorkerFile(resultPath);
                DeleteWorkerFile(progressPath);
            }
        }
    }

    /// <summary>等待读取进度的任务结束；读取进度出错不影响工具调用的结果。</summary>
    private static async Task FinishWorkerProgressAsync(Task following)
    {
        try
        {
            await following.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 进度只是附带信息。
        }
    }

    private static void DeleteWorkerFile(string? path)
    {
        if (path is null)
            return;
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 临时文件留在临时目录，不影响结果。
        }
    }

    /// <summary>
    /// 跟随读取子进程写出的 JSON 进度行（见 <see cref="McpProgress"/>），转为 MCP 进度：每个阶段 0–100，阶段结束（state 为 end）后
    /// 累加 100，使进度值只增不减；进度值不增加的行不转发。子进程退出后读完剩余内容即结束。
    /// </summary>
    private static async Task FollowWorkerProgressAsync(string path, Func<ProgressNotificationValue, Task> progress, Task exited)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[4096];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var pending = new StringBuilder();
        var completed = 0.0;
        var reported = double.NegativeInfinity;
        while (true)
        {
            // 先记下子进程是否已退出再读取，退出前写出的内容一定能读到。
            var finished = exited.IsCompleted;
            int read;
            while ((read = await stream.ReadAsync(bytes).ConfigureAwait(false)) > 0)
            {
                pending.Append(chars, 0, decoder.GetChars(bytes, 0, read, chars, 0));
                var text = pending.ToString();
                var end = text.LastIndexOf('\n');
                if (end < 0)
                    continue;
                pending.Clear().Append(text[(end + 1)..]);
                foreach (var line in text[..end].Split('\n'))
                {
                    if (ReadWorkerProgress(line) is not var (label, state, percent))
                        continue;
                    var value = completed + percent;
                    if (state == "end")
                        completed += 100;
                    if (value <= reported)
                        continue;
                    reported = value;
                    try
                    {
                        await progress(new ProgressNotificationValue
                        {
                            Progress = (float)value,
                            Message = string.Create(CultureInfo.InvariantCulture, $"{label}: {percent:0}%")
                        }).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        // 进度通知发不出去（例如客户端已断开）不影响工具调用本身。
                    }
                }
            }
            if (finished)
                return;
            await Task.WhenAny(exited, Task.Delay(100)).ConfigureAwait(false);
        }
    }

    private static (string Label, string State, double Percent)? ReadWorkerProgress(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.GetProperty("type").GetString() == "progress"
                ? (root.GetProperty("label").GetString() ?? "", root.GetProperty("state").GetString() ?? "",
                    root.GetProperty("percent").GetDouble())
                : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException
                                              or FormatException)
        {
            return null;
        }
    }

    private static void CloseWorkerInput(Stream input)
    {
        try
        {
            input.Dispose();
        }
        catch (IOException)
        {
            // 子进程已退出，管道已断开。
        }
    }

    /// <summary>
    /// 子进程一侧：从标准输入读取一行工具名和参数，执行后把结果写到 <paramref name="resultPath"/>，进度写到
    /// <paramref name="progressPath"/>（为 null 时不报告）。之后标准输入读到结尾表示服务要求取消（服务退出时同样如此），按取消处理。
    /// FFmpeg 由宿主在调用前加载。返回 <see cref="WorkerSucceeded"/> 或 <see cref="WorkerCancelled"/>。
    /// </summary>
    internal static async Task<int> RunWorkerAsync(string resultPath, string? progressPath, CancellationToken token)
    {
        using var progress = McpProgress.Attach(progressPath);
        var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        if (await reader.ReadLineAsync(token).ConfigureAwait(false) is not { } line)
            return WorkerCancelled;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _ = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is not null)
                {
                }
            }
            catch (IOException)
            {
            }
            await cancellation.CancelAsync().ConfigureAwait(false);
        }, CancellationToken.None);
        using var request = JsonDocument.Parse(line);
        var name = request.RootElement.GetProperty("name").GetString() ?? "";
        Dictionary<string, JsonElement> arguments = [];
        foreach (var property in request.RootElement.GetProperty("arguments").EnumerateObject())
            arguments[property.Name] = property.Value.Clone();
        CallToolResult result;
        try
        {
            result = ReadScope(request.RootElement, out var scope) is { } unusable ? unusable
                : await CallToolAsync(name, arguments, cancellation.Token, scope).ConfigureAwait(false);
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            // 取消可能以 FFmpeg 的中断错误等形式出现，收到取消后的失败都按取消处理。
            return WorkerCancelled;
        }
        await using var stream = new FileStream(resultPath, FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(stream, result, CallToolResultInfo, CancellationToken.None).ConfigureAwait(false);
        return WorkerSucceeded;
    }

    /// <summary>
    /// 读取请求中的范围：没有时不限制。目录已不存在或是符号链接、联接点时返回说明错误的结果，不执行工具，
    /// 以免在范围无法确认时放开限制。
    /// </summary>
    private static CallToolResult? ReadScope(JsonElement request, out MediaWorkspace? scope)
    {
        scope = null;
        if (!request.TryGetProperty("scope", out var value))
            return null;
        try
        {
            scope = new MediaWorkspace(value.GetProperty("input").GetString()!, value.GetProperty("output").GetString()!);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                               or KeyNotFoundException or InvalidOperationException)
        {
            return McpError($"The folders this server can use are not available: {exception.Message}");
        }
    }

    private static CallToolResult McpError(string text) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = text }] };

    /// <summary>子进程的标准输出与标准错误：去掉终端颜色控制符，只保留最后一段，失败时说明原因。</summary>
    private sealed partial class WorkerOutput
    {
        private readonly StringBuilder text = new();

        public string Text
        {
            get
            {
                lock (text)
                    return text.ToString().Trim();
            }
        }

        public async Task ReadAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                lock (text)
                {
                    text.AppendLine(AnsiEscape().Replace(line, ""));
                    if (text.Length > MaximumWorkerOutput)
                        text.Remove(0, text.Length - MaximumWorkerOutput);
                }
            }
        }

        [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
        private static partial Regex AnsiEscape();
    }
}
