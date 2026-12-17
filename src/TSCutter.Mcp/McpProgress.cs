using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace TSCutter.Mcp;

/// <summary>
/// 工具在子进程中执行时的进度。服务给出进度文件时，每次更新写一行 JSON：type 为 progress，另有阶段标识 stage、说明 label、
/// 状态 state（running 或 end）与百分比 percent；同一阶段每秒最多四行，阶段结束（换阶段或结束）时写一行 state 为 end 的记录。
/// 服务边读边转为 MCP 进度通知。不在子进程中执行或服务不要进度时不写。
/// </summary>
internal sealed class McpProgress : IDisposable
{
    private const long IntervalMs = 250;

    private static TextWriter? _output;

    private readonly Lock _gate = new();
    private readonly TextWriter? _writer;
    private string? _stage;
    private string? _label;
    private double _percent;
    private double _writtenPercent;
    private long _lastWrite;
    private bool _written;

    private McpProgress(TextWriter? writer) => _writer = writer;

    /// <summary>子进程开始执行工具前打开进度文件；释放返回的对象时关闭。<paramref name="path"/> 为 null 时不报告进度。</summary>
    internal static IDisposable Attach(string? path)
    {
        if (path is null)
            return new Detach(null);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        _output = TextWriter.Synchronized(writer);
        return new Detach(writer);
    }

    /// <summary>一个工具的进度；没有进度文件时各方法不做任何事。</summary>
    internal static McpProgress Open() => new(_output);

    /// <summary>
    /// 报告进度百分比（0–100）。<paramref name="stage"/> 是阶段标识，<paramref name="label"/> 是说明；两者之一变化即为新阶段，
    /// 先结束上一阶段再立即写出。
    /// </summary>
    public void Report(string stage, string label, double percent)
    {
        if (_writer is null)
            return;
        lock (_gate)
        {
            var now = Environment.TickCount64;
            var changed = !string.Equals(label, _label, StringComparison.Ordinal) ||
                          !string.Equals(stage, _stage, StringComparison.Ordinal);
            if (changed)
            {
                if (_label is not null)
                    Finish();
                _stage = stage;
                _label = label;
            }
            _percent = double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : 0;
            if (!changed && _written && (_percent < 100 ? now - _lastWrite < IntervalMs : _writtenPercent >= 100))
                return;
            WriteLine(ended: false);
            _lastWrite = now;
        }
    }

    /// <summary>结束当前阶段，写出结束记录。</summary>
    public void End()
    {
        if (_writer is null)
            return;
        lock (_gate)
        {
            if (_label is not null)
                Finish();
        }
    }

    public void Dispose() => End();

    private void Finish()
    {
        WriteLine(ended: true);
        _stage = null;
        _label = null;
        _written = false;
    }

    private void WriteLine(bool ended)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("type", "progress");
            json.WriteString("stage", _stage);
            json.WriteString("label", _label);
            json.WriteString("state", ended ? "end" : "running");
            json.WriteNumber("percent", Math.Round(_percent, 1));
            json.WriteEndObject();
        }
        _writer!.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
        _written = true;
        _writtenPercent = _percent;
    }

    private sealed class Detach(TextWriter? writer) : IDisposable
    {
        public void Dispose()
        {
            if (writer is null)
                return;
            _output = null;
            writer.Dispose();
        }
    }
}
