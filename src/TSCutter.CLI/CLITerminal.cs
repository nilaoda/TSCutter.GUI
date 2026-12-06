using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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

/// <summary>按用途写出诊断和报告行：错误、警告写到标准错误，报告写到标准输出。</summary>
internal static class CLIConsole
{
    internal static void Error(string message) => Console.Error.WriteLine(CLIStyle.Paint(message, Tone.Error, error: true));

    internal static void Warning(string message) => Console.Error.WriteLine(CLIStyle.Paint(message, Tone.Warning, error: true));

    /// <summary>不影响结果的说明，例如保留了中间文件或来源已改到新位置。</summary>
    internal static void Notice(string message) => Console.Error.WriteLine(CLIStyle.Paint(message, Tone.Accent, error: true));

    internal static void Heading(string text) => Console.WriteLine(CLIStyle.Paint(text, Tone.Heading));

    internal static void Success(string text) => Console.WriteLine(CLIStyle.Paint(text, Tone.Success));

    /// <summary>“名称: 值”一行；名称前的缩进保持不变，名称变暗，值可按含义着色。</summary>
    internal static void Field(string label, string value, Tone? tone = null)
    {
        var name = label.TrimStart(' ');
        var indent = label[..(label.Length - name.Length)];
        Console.WriteLine($"{indent}{CLIStyle.Paint(name + ":", Tone.Muted)} {(tone is { } t ? CLIStyle.Paint(value, t) : value)}");
    }
}

/// <summary>
/// 标准错误上的单行进度条：标签、进度条、百分比、已用时间和预计剩余时间，同一阶段原地刷新。
/// 每秒最多刷新约十次，按终端宽度截断，覆盖上一次留下的字符；阶段结束或出错时换行，未显示过进度时不输出空行。
/// </summary>
internal sealed class ProgressLine
{
    private const long RefreshMs = 100;
    private const int MaxBarWidth = 30;
    private const int MinBarWidth = 10;
    private static readonly string[] Partial = ["", "▏", "▎", "▍", "▌", "▋", "▊", "▉"];

    private readonly Lock _gate = new();
    private readonly CLIText _text;
    private readonly TextWriter _writer;
    private readonly Func<int?> _width;
    private readonly Func<long> _clock;
    private readonly bool _color;
    private string? _label;
    private double _percent;
    private long _started;
    private long _lastDraw;
    private int _drawnWidth;
    private bool _written;

    internal ProgressLine(CLIText text)
        : this(text, Console.Error, !Console.IsErrorRedirected, TerminalWidth, () => Environment.TickCount64,
            CLIStyle.Enabled(error: true))
    {
    }

    internal ProgressLine(CLIText text, TextWriter writer, bool enabled, Func<int?> width, Func<long> clock, bool color)
    {
        _text = text;
        _writer = writer;
        Enabled = enabled;
        _width = width;
        _clock = clock;
        _color = color;
    }

    public bool Enabled { get; }

    /// <summary>报告进度百分比（0–100）。标签变化时重新计时并立即刷新。</summary>
    public void Report(string label, double percent)
    {
        if (!Enabled)
            return;
        lock (_gate)
        {
            var now = _clock();
            var changed = !string.Equals(label, _label, StringComparison.Ordinal);
            if (changed)
            {
                _label = label;
                _started = now;
            }
            _percent = double.IsFinite(percent) ? Math.Clamp(percent, 0, 100) : 0;
            if (!changed && _written && _percent < 100 && now - _lastDraw < RefreshMs)
                return;
            Draw(now);
        }
    }

    /// <summary>写出最后一次的进度并换行。</summary>
    public void End()
    {
        lock (_gate)
        {
            if (!_written)
                return;
            Draw(_clock());
            _writer.WriteLine();
            _written = false;
            _label = null;
            _drawnWidth = 0;
        }
    }

    private void Draw(long now)
    {
        var elapsed = Math.Max(0, now - _started);
        var tail = string.Create(CultureInfo.InvariantCulture, $" {_percent,5:0.0}%  ") + Duration(elapsed);
        // 进度太少或刚开始时估算误差大，不显示剩余时间。
        if (_percent is >= 0.5 and < 100 && elapsed >= 1000)
            tail += "  " + _text.String_Progress_Remaining(Duration((long)(elapsed * (100 - _percent) / _percent)));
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
