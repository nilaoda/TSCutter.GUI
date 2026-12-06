using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TSCutter.CLI;

internal enum CLILanguage
{
    English,
    SimplifiedChinese,
    TraditionalChinese
}

/// <summary>
/// 确定一次调用的显示语言：显式 --lang 优先，否则读取操作系统的首选语言。
/// 只按字符串解析语言标签，不创建 <see cref="System.Globalization.CultureInfo"/>，在不含 ICU 的环境中同样可用。
/// </summary>
internal static partial class CLILanguages
{
    /// <summary>--lang 接受的取值，不区分大小写。</summary>
    internal static readonly string[] OptionValues = ["en-US", "zh-CN", "zh-TW"];

    internal static CLILanguage? FromOption(string? value) => value?.ToUpperInvariant() switch
    {
        "EN-US" => CLILanguage.English,
        "ZH-CN" => CLILanguage.SimplifiedChinese,
        "ZH-TW" => CLILanguage.TraditionalChinese,
        _ => null
    };

    /// <summary><paramref name="option"/> 是有效的 --lang 取值时直接使用，否则读取系统首选语言。</summary>
    internal static CLILanguage Resolve(string? option, Func<string?> readSystemTag) =>
        FromOption(option) ?? FromTag(readSystemTag());

    /// <summary>
    /// 解析 zh_TW.UTF-8、zh-Hant-HK、zh_CN@modifier 等形式的语言标签。显式脚本 Hans/Hant 优先于地区；
    /// CN/SG 为简体，TW/HK/MO 为繁体，单独的 zh 为简体；空值、C、POSIX 和其他语言为英文。
    /// </summary>
    internal static CLILanguage FromTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return CLILanguage.English;
        var value = tag.AsSpan().Trim();
        var suffix = value.IndexOfAny('.', '@');
        if (suffix >= 0)
            value = value[..suffix];
        var parts = value.ToString().Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !parts[0].Equals("zh", StringComparison.OrdinalIgnoreCase))
            return CLILanguage.English;

        CLILanguage? region = null;
        foreach (var part in parts.AsSpan(1))
        {
            switch (part.ToUpperInvariant())
            {
                case "HANS":
                    return CLILanguage.SimplifiedChinese;
                case "HANT":
                    return CLILanguage.TraditionalChinese;
                case "CN" or "SG" or "CHS":
                    region ??= CLILanguage.SimplifiedChinese;
                    break;
                case "TW" or "HK" or "MO" or "CHT":
                    region ??= CLILanguage.TraditionalChinese;
                    break;
            }
        }
        return region ?? CLILanguage.SimplifiedChinese;
    }

    /// <summary>按 LC_ALL、LC_MESSAGES、LANG 的顺序返回首个非空值。</summary>
    internal static string? FromEnvironment(Func<string, string?> read)
    {
        foreach (var name in (ReadOnlySpan<string>)["LC_ALL", "LC_MESSAGES", "LANG"])
        {
            var value = read(name);
            if (!string.IsNullOrEmpty(value))
                return value;
        }
        return null;
    }

    /// <summary>
    /// Windows 读取用户首选界面语言；其他系统读取区域环境变量，macOS 未设置时读取系统首选语言。
    /// </summary>
    internal static string? ReadSystemTag()
    {
        if (OperatingSystem.IsWindows())
            return ReadWindowsPreferredLanguage();
        var value = FromEnvironment(Environment.GetEnvironmentVariable);
        if (value is null && OperatingSystem.IsMacOS())
            value = ReadMacPreferredLanguage();
        return value;
    }

    private const uint MuiLanguageName = 0x8;

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetUserPreferredUILanguages(uint flags, out uint count, char* buffer, ref uint length);

    private static unsafe string? ReadWindowsPreferredLanguage()
    {
        try
        {
            uint length = 0;
            if (!GetUserPreferredUILanguages(MuiLanguageName, out _, null, ref length) || length == 0)
                return null;
            var buffer = new char[length];
            fixed (char* pointer = buffer)
            {
                if (!GetUserPreferredUILanguages(MuiLanguageName, out _, pointer, ref length))
                    return null;
            }
            // 结果是以空字符分隔的列表，第一项优先级最高。
            var end = Array.IndexOf(buffer, '\0');
            return end > 0 ? new string(buffer, 0, end) : null;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint CFStringEncodingUtf8 = 0x08000100;

    [LibraryImport(CoreFoundation)]
    private static partial nint CFLocaleCopyPreferredLanguages();

    [LibraryImport(CoreFoundation)]
    private static partial nint CFArrayGetCount(nint array);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFArrayGetValueAtIndex(nint array, nint index);

    [LibraryImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static unsafe partial bool CFStringGetCString(nint value, byte* buffer, nint size, uint encoding);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(nint value);

    private static unsafe string? ReadMacPreferredLanguage()
    {
        try
        {
            var languages = CFLocaleCopyPreferredLanguages();
            if (languages == 0)
                return null;
            try
            {
                if (CFArrayGetCount(languages) <= 0)
                    return null;
                var first = CFArrayGetValueAtIndex(languages, 0);
                Span<byte> buffer = stackalloc byte[128];
                fixed (byte* pointer = buffer)
                {
                    if (!CFStringGetCString(first, pointer, buffer.Length, CFStringEncodingUtf8))
                        return null;
                }
                var length = buffer.IndexOf((byte)0);
                return Encoding.UTF8.GetString(buffer[..(length < 0 ? buffer.Length : length)]);
            }
            finally
            {
                CFRelease(languages);
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}
