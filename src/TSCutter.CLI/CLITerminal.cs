using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace TSCutter.CLI;

/// <summary>--color 的取值。</summary>
internal enum ColorMode
{
    Auto,
    Always,
    Never
}

/// <summary>终端文字的用途，各自对应一种颜色或字形。</summary>
internal enum Tone
{
    Error,
    Warning,
    Success,
    Heading,
    Accent,
    Muted
}

/// <summary>
/// 标准输出和标准错误是否着色。auto 时只在输出到终端、未设置 NO_COLOR、TERM 不为 dumb 且终端支持转义序列时着色；
/// always 即使重定向也着色，never 从不着色。设置随异步调用链传递，同时运行的多次调用互不影响。
/// </summary>
internal static partial class CLIStyle
{
    private static readonly AsyncLocal<(bool Output, bool Error)> Current = new();

    internal static void Configure(ColorMode mode)
    {
        var noColor = Environment.GetEnvironmentVariable("NO_COLOR");
        var term = Environment.GetEnvironmentVariable("TERM");
        Current.Value = (
            Resolve(mode, Console.IsOutputRedirected, noColor, term, () => EnableVirtualTerminal(error: false)),
            Resolve(mode, Console.IsErrorRedirected, noColor, term, () => EnableVirtualTerminal(error: true)));
    }

    /// <summary>按取值和终端环境决定是否着色；只在需要时才开启终端的转义序列支持。</summary>
    internal static bool Resolve(ColorMode mode, bool redirected, string? noColor, string? term, Func<bool> virtualTerminal)
    {
        switch (mode)
        {
            case ColorMode.Never:
                return false;
            case ColorMode.Always:
                if (!redirected)
                    virtualTerminal();
                return true;
            default:
                return !redirected && string.IsNullOrEmpty(noColor)
                    && !string.Equals(term, "dumb", StringComparison.OrdinalIgnoreCase) && virtualTerminal();
        }
    }

    internal static bool Enabled(bool error) => error ? Current.Value.Error : Current.Value.Output;

    /// <summary>给文字加上颜色；未启用时原样返回。多行文字逐行着色，避免分页器按行截断后颜色延续到下一行。</summary>
    internal static string Paint(string text, Tone tone, bool error = false)
    {
        if (!Enabled(error) || text.Length == 0)
            return text;
        var code = tone switch
        {
            Tone.Error => "31",
            Tone.Warning => "33",
            Tone.Success => "32",
            Tone.Heading => "1;36",
            Tone.Accent => "36",
            _ => "90"
        };
        if (!text.Contains('\n'))
            return $"\e[{code}m{text}\e[0m";
        var builder = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            if (builder.Length > 0)
                builder.Append('\n');
            var body = line.TrimEnd('\r');
            if (body.Length > 0)
                builder.Append($"\e[{code}m{body}\e[0m");
            builder.Append(line, body.Length, line.Length - body.Length);
        }
        return builder.ToString();
    }

    /// <summary>Windows 控制台需要显式开启转义序列处理；其他平台的终端默认支持。</summary>
    private static bool EnableVirtualTerminal(bool error)
    {
        if (!OperatingSystem.IsWindows())
            return true;
        const int StdOutput = -11, StdError = -12;
        const uint VirtualTerminalProcessing = 0x0004;
        var handle = GetStdHandle(error ? StdError : StdOutput);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1) || !GetConsoleMode(handle, out var mode))
            return false;
        return (mode & VirtualTerminalProcessing) != 0 || SetConsoleMode(handle, mode | VirtualTerminalProcessing);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GetStdHandle(int handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(IntPtr handle, out uint mode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(IntPtr handle, uint mode);
}

/// <summary>--progress 的取值。</summary>
internal enum ProgressMode
{
    Auto,
    Plain,
    Json,
    Never
}

/// <summary>
/// 进度的输出方式与去处。auto 只在标准错误接到终端时画进度条；plain 每次更新写一行文字；json 每次更新写一行 JSON；
/// never 不输出。进度默认写到标准错误，指定 --progress-output 时写到该文件或管道。json 进度写到标准错误时，
/// 本程序的错误、警告和说明（包括参数错误）也写成 JSON 行。设置随异步调用链传递。
/// </summary>
internal static class CLIProgress
{
    internal const string EnvironmentVariable = "TSCUTTER_PROGRESS";

    private static readonly AsyncLocal<(ProgressMode Mode, TextWriter? Output, bool JsonDiagnostics)> Current = new();

    /// <summary>设置本次调用的进度方式；<paramref name="jsonDiagnostics"/> 表示错误、警告和说明写成 JSON 行。</summary>
    internal static void Configure(ProgressMode mode, TextWriter? output, bool jsonDiagnostics) =>
        Current.Value = (mode, output, jsonDiagnostics);

    internal static ProgressMode Mode => Current.Value.Mode;

    /// <summary>--progress-output 打开的写入器；未指定时为 null，进度写到标准错误。</summary>
    internal static TextWriter? Output => Current.Value.Output;

    internal static bool JsonDiagnostics => Current.Value.JsonDiagnostics;

    internal static ProgressMode? Parse(string? value) => value switch
    {
        "auto" => ProgressMode.Auto,
        "plain" => ProgressMode.Plain,
        "json" => ProgressMode.Json,
        "never" => ProgressMode.Never,
        _ => null
    };

    /// <summary>一行紧凑的 JSON 对象，中文等字符原样写出。</summary>
    internal static string JsonLine(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

/// <summary>
/// 按用途写出诊断和报告行：错误、警告写到标准错误，报告写到标准输出。json 进度写到标准错误时，
/// 诊断写成 {"type":"error|warning|notice","message":…} 一行。
/// </summary>
internal static class CLIConsole
{
    internal static void Error(string message) => Diagnostic("error", message, Tone.Error);

    internal static void Warning(string message) => Diagnostic("warning", message, Tone.Warning);

    /// <summary>不影响结果的说明，例如保留了中间文件或来源已改到新位置。</summary>
    internal static void Notice(string message) => Diagnostic("notice", message, Tone.Accent);

    internal static void Heading(string text) => Console.WriteLine(CLIStyle.Paint(text, Tone.Heading));

    internal static void Success(string text) => Console.WriteLine(CLIStyle.Paint(text, Tone.Success));

    /// <summary>“名称: 值”一行；名称前的缩进保持不变，名称变暗，值可按含义着色。</summary>
    internal static void Field(string label, string value, Tone? tone = null)
    {
        var name = label.TrimStart(' ');
        var indent = label[..(label.Length - name.Length)];
        Console.WriteLine($"{indent}{CLIStyle.Paint(name + ":", Tone.Muted)} {(tone is { } t ? CLIStyle.Paint(value, t) : value)}");
    }

    private static void Diagnostic(string type, string message, Tone tone) => Console.Error.WriteLine(
        CLIProgress.JsonDiagnostics
            ? CLIProgress.JsonLine(writer =>
            {
                writer.WriteString("type", type);
                writer.WriteString("message", message);
            })
            : CLIStyle.Paint(message, tone, error: true));
}

/// <summary>
/// 进度报告，按 --progress 输出。进度条：标准错误上的单行，含标签、进度条、百分比、已用时间和预计剩余时间，同一阶段原地刷新，
/// 每秒最多刷新约十次，按终端宽度截断，覆盖上一次留下的字符；阶段结束或出错时换行，未显示过进度时不输出空行。
/// 逐行文字：每次更新一行“标签 百分比 已用时间 剩余时间”，同一阶段每秒最多一行，阶段的第一次和到达 100% 时照常写出，
/// 阶段结束时补写最后一次没有写出的进度。JSON：每次更新一行，同一阶段每秒最多四行，阶段结束（换阶段、结束或出错）时
/// 写一行 state 为 end 的记录。
/// </summary>
internal sealed class ProgressLine
{
    private const long RefreshMs = 100;
    private const long PlainIntervalMs = 1000;
    private const long JsonIntervalMs = 250;
    private const int MaxBarWidth = 30;
    private const int MinBarWidth = 10;
    private static readonly string[] Partial = ["", "▏", "▎", "▍", "▌", "▋", "▊", "▉"];

    private enum Style
    {
        None,
        Bar,
        Plain,
        Json
    }

    private readonly Lock _gate = new();
    private readonly CLIText _text;
    private readonly TextWriter _writer;
    private readonly Style _style;
    private readonly Func<int?> _width;
    private readonly Func<long> _clock;
    private readonly bool _color;
    private string? _stage;
    private string? _label;
    private string? _note;
    private double _percent;
    private double _writtenPercent;
    private long _started;
    private long _lastDraw;
    private int _drawnWidth;
    private bool _written;

    internal ProgressLine(CLIText text)
        : this(text, CLIProgress.Output ?? Console.Error, CLIProgress.Mode switch
        {
            ProgressMode.Plain => Style.Plain,
            ProgressMode.Json => Style.Json,
            ProgressMode.Never => Style.None,
            _ => Console.IsErrorRedirected ? Style.None : Style.Bar
        }, TerminalWidth, () => Environment.TickCount64, CLIStyle.Enabled(error: true))
    {
    }

    /// <summary>进度条；<paramref name="enabled"/> 为 false 时不输出。</summary>
    internal ProgressLine(CLIText text, TextWriter writer, bool enabled, Func<int?> width, Func<long> clock, bool color)
        : this(text, writer, enabled ? Style.Bar : Style.None, width, clock, color)
    {
    }

    /// <summary>逐行文字或 JSON 的进度。</summary>
    internal ProgressLine(CLIText text, TextWriter writer, ProgressMode mode, Func<long> clock)
        : this(text, writer, mode switch
        {
            ProgressMode.Plain => Style.Plain,
            ProgressMode.Json => Style.Json,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        }, () => null, clock, false)
    {
    }

    private ProgressLine(CLIText text, TextWriter writer, Style style, Func<int?> width, Func<long> clock, bool color)
    {
        _text = text;
        _writer = writer;
        _style = style;
        _width = width;
        _clock = clock;
        _color = color;
    }

    public bool Enabled => _style != Style.None;

    /// <summary>
    /// 报告进度百分比（0–100）。<paramref name="stage"/> 是与语言无关的阶段标识，<paramref name="label"/> 是显示给用户的说明；
    /// 两者之一变化即为新阶段，重新计时并立即输出。<paramref name="note"/> 说明进度暂时不前进的原因，代替剩余时间显示，
    /// 变化时立即输出；JSON 不含它。
    /// </summary>
    public void Report(string stage, string label, double percent, string? note = null)
    {
        if (_style == Style.None)
            return;
        lock (_gate)
        {
            var now = _clock();
            var changed = !string.Equals(label, _label, StringComparison.Ordinal) ||
                          !string.Equals(stage, _stage, StringComparison.Ordinal);
            if (changed)
            {
                if (_style != Style.Bar && _label is not null)
                    Finish(now);
                _stage = stage;
                _label = label;
                _started = now;
            }
            _percent = double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : 0;
            var due = changed || !_written;
            if (_style != Style.Json && !string.Equals(note, _note, StringComparison.Ordinal))
            {
                _note = note;
                due = true;
            }
            if (_style == Style.Bar)
            {
                if (!due && _percent < 100 && now - _lastDraw < RefreshMs)
                    return;
                Draw(now);
                return;
            }
            var interval = _style == Style.Plain ? PlainIntervalMs : JsonIntervalMs;
            if (!due && (_percent < 100 ? now - _lastDraw < interval : _writtenPercent >= 100))
                return;
            WriteLine(now, ended: false);
        }
    }

    /// <summary>结束当前阶段：进度条写出最后一次的进度并换行；逐行输出补写最后的进度，JSON 写出结束记录。</summary>
    public void End()
    {
        lock (_gate)
        {
            if (_style == Style.Bar)
            {
                if (!_written)
                    return;
                Draw(_clock());
                _writer.WriteLine();
                _written = false;
                _label = null;
                _drawnWidth = 0;
                return;
            }
            if (_label is not null)
                Finish(_clock());
        }
    }

    private void Finish(long now)
    {
        if (_style == Style.Json)
            WriteLine(now, ended: true);
        else if (!_written || _writtenPercent != _percent)
            WriteLine(now, ended: false);
        _stage = null;
        _label = null;
        _written = false;
    }

    private void WriteLine(long now, bool ended)
    {
        var elapsed = Math.Max(0, now - _started);
        var remaining = Remaining(elapsed);
        _writer.WriteLine(_style == Style.Plain
            ? (_label ?? "") + Tail(elapsed, remaining)
            : CLIProgress.JsonLine(writer =>
            {
                writer.WriteString("type", "progress");
                writer.WriteString("stage", _stage);
                writer.WriteString("label", _label);
                writer.WriteString("state", ended ? "end" : "running");
                writer.WriteNumber("percent", Math.Round(_percent, 1));
                writer.WriteNumber("elapsed_seconds", Math.Round(elapsed / 1000.0, 1));
                if (remaining is { } left && !ended)
                    writer.WriteNumber("remaining_seconds", Math.Round(left / 1000.0, 1));
                else
                    writer.WriteNull("remaining_seconds");
            }));
        _writer.Flush();
        _lastDraw = now;
        _written = true;
        _writtenPercent = _percent;
    }

    /// <summary>预计剩余的毫秒数；进度太少或刚开始时估算误差大，不给出。</summary>
    private long? Remaining(long elapsed) =>
        _percent is >= 0.5 and < 100 && elapsed >= 1000 ? (long)(elapsed * (100 - _percent) / _percent) : null;

    private string Tail(long elapsed, long? remaining) =>
        string.Create(CultureInfo.InvariantCulture, $" {_percent,5:0.0}%  ") + Duration(elapsed) +
        (_note is not null ? "  " + _note : remaining is { } left ? "  " + _text.String_Progress_Remaining(Duration(left)) : "");

    private void Draw(long now)
    {
        var elapsed = Math.Max(0, now - _started);
        var tail = Tail(elapsed, Remaining(elapsed));
        var total = _width() ?? 80;
        var label = _label ?? "";
        var tailWidth = CLICommands.DisplayWidth(tail);
        var barWidth = Math.Min(MaxBarWidth, total - CLICommands.DisplayWidth(label) - 1 - tailWidth);
        if (barWidth < MinBarWidth)
        {
            var room = total - 1 - MinBarWidth - tailWidth;
            barWidth = room >= MinBarWidth ? MinBarWidth : 0;
            label = Truncate(label, barWidth > 0 ? room : total - tailWidth);
        }
        var line = new StringBuilder("\r");
        line.Append(label);
        var visible = CLICommands.DisplayWidth(label);
        if (barWidth > 0)
        {
            line.Append(' ').Append(Bar(barWidth));
            visible += 1 + barWidth;
        }
        line.Append(_color ? $"\e[90m{tail}\e[0m" : tail);
        visible += tailWidth;
        if (_drawnWidth > visible)
            line.Append(' ', _drawnWidth - visible);
        _writer.Write(line.ToString());
        _writer.Flush();
        _drawnWidth = visible;
        _lastDraw = now;
        _written = true;
    }

    private string Bar(int width)
    {
        var eighths = (int)Math.Round(_percent / 100 * width * 8);
        var full = eighths / 8;
        var filled = new string('█', full) + (full < width ? Partial[eighths % 8] : "");
        var rest = new string('░', width - full - (filled.Length > full ? 1 : 0));
        return _color ? $"\e[36m{filled}\e[0m\e[90m{rest}\e[0m" : filled + rest;
    }

    private static string Duration(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        return time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes:00}:{time.Seconds:00}");
    }

    /// <summary>按显示宽度截断，末尾加省略号。</summary>
    private static string Truncate(string text, int width)
    {
        if (CLICommands.DisplayWidth(text) <= width)
            return text;
        if (width <= 1)
            return "";
        var builder = new StringBuilder();
        var used = 0;
        // 按 Rune 截断，不把代理对拆成两半。
        foreach (var rune in text.EnumerateRunes())
        {
            var part = rune.ToString();
            var size = CLICommands.DisplayWidth(part);
            if (used + size > width - 1)
                break;
            builder.Append(part);
            used += size;
        }
        return builder.Append('…').ToString();
    }

    /// <summary>终端列数；留出最后一列，避免写满一行时自动换行。</summary>
    private static int? TerminalWidth()
    {
        try
        {
            return Console.WindowWidth is var columns and > 20 ? columns - 1 : null;
        }
        catch (Exception error) when (error is IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }
}
