using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace TSCutter.FFmpeg;

/// <summary>运行库无法使用的原因，供宿主给出本地化说明。</summary>
public enum FFmpegRuntimeProblem
{
    None,
    /// <summary>搜索的目录中没有 FFmpeg 运行库。</summary>
    NotFound,
    /// <summary>目录中缺少运行库中的部分文件。</summary>
    MissingLibraries,
    /// <summary>文件损坏，或面向其他操作系统或 CPU 架构。</summary>
    IncompatibleArchitecture,
    /// <summary>库的主版本（ABI）与绑定不一致。</summary>
    IncompatibleVersion,
    /// <summary>其他加载失败，例如传递依赖缺失。</summary>
    LoadFailed,
    /// <summary>本程序发布时没有包含 FFmpeg。</summary>
    NotIncluded
}

/// <summary>加载运行库失败；<see cref="Problem"/> 说明原因，<see cref="Directory"/> 为出问题的目录。</summary>
public sealed class FFmpegRuntimeException(FFmpegRuntimeProblem problem, string? directory, string message,
    Exception? innerException = null) : DllNotFoundException(message, innerException)
{
    public FFmpegRuntimeProblem Problem { get; } = problem;
    public string? Directory { get; } = directory;
}

/// <summary>
/// FFmpeg 9 运行库的定位与校验。动态链接时首次调用原生接口才加载，按目录整体加载并核对各库的 ABI 主版本；
/// 静态链接时只核对链入的版本；发布时未包含 FFmpeg 的程序在首次调用时报告 <see cref="FFmpegRuntimeProblem.NotIncluded"/>。
/// 链接方式由可执行项目的运行时配置项 TSCutter.FFmpeg.StaticLink / TSCutter.FFmpeg.Disabled 指定。
/// </summary>
public static class FFmpegNativeBootstrapper
{
    private static readonly (string Name, int Major)[] Libraries =
    [
        ("avutil", 61), ("swresample", 7), ("swscale", 10),
        ("avcodec", 63), ("avformat", 63), ("avfilter", 12), ("avdevice", 63)
    ];
    // 光盘枚举使用的可选依赖库，随启用了蓝光/DVD 能力的 FFmpeg 运行库一同分发。
    // libbluray 1.5 为 libbluray.4，旧版为 libbluray.2；MSYS2 构建使用不同的 DLL 命名。
    private static readonly string[][] OptionalLibraries =
    [
        ["libbluray.4.dylib", "libbluray.2.dylib", "libbluray.so.4", "libbluray.so.2",
            "libbluray-4.dll", "libbluray-2.dll", "libbluray.dll", "bluray.dll"],
        ["libdvdread.8.dylib", "libdvdread.so.8", "libdvdread-8.dll", "dvdread-8.dll", "libdvdread.dll", "dvdread.dll"]
    ];
    private static readonly string[] SubtitleExports =
    [
        "ass_library_init", "ass_library_done", "ass_renderer_init", "ass_renderer_done",
        "ass_set_frame_size", "ass_set_storage_size", "ass_set_pixel_aspect", "ass_set_fonts", "ass_add_font",
        "ass_new_track", "ass_free_track", "ass_process_codec_private", "ass_process_chunk",
        "ass_render_frame", "ass_flush_events", "ass_track_set_feature"
    ];
    private const string StaticSummary = "FFmpeg 9 is statically linked into this executable.";
    private const string NotIncludedSummary = "This executable was published without FFmpeg.";
    private static string? runtimeDirectory;
    private static string? configuredRootPath;
    private static bool exclusiveRoot;
    private static readonly Lock SyncRoot = new();
    private static readonly Dictionary<string, IntPtr> Handles = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Exception> OptionalLoadErrors = new(StringComparer.Ordinal);
    private static bool initialized;
    private static bool subtitlesValidated;
    private static FFmpegRuntimeException? failure;
    private static string diagnosticSummary = "FFmpeg bootstrap has not run yet.";

    /// <summary>FFmpeg 静态链接进可执行文件（发布配置 FFmpegLinkMode=Static）。</summary>
    [FeatureSwitchDefinition("TSCutter.FFmpeg.StaticLink")]
    public static bool IsStaticallyLinked =>
        AppContext.TryGetSwitch("TSCutter.FFmpeg.StaticLink", out var enabled) && enabled;

    /// <summary>发布时没有包含 FFmpeg（发布配置 FFmpegLinkMode=None）。</summary>
    [FeatureSwitchDefinition("TSCutter.FFmpeg.Disabled")]
    public static bool IsExcluded =>
        AppContext.TryGetSwitch("TSCutter.FFmpeg.Disabled", out var excluded) && excluded;

    /// <summary>静态链接时额外核对的组件版本；由使用滤镜、字幕等组件的宿主设置，在首次初始化时执行。</summary>
    public static Action? StaticComponentValidation { get; set; }

    /// <summary>加载过程的诊断输出；为 null 时不输出（命令行的标准输出只写结果）。</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>最近一次加载失败的原因；加载成功或尚未尝试时为 null。</summary>
    public static FFmpegRuntimeException? Failure
    {
        get { lock (SyncRoot) return failure; }
    }

    /// <summary>
    /// 保存运行库目录，首次调用原生接口时再加载和校验，避免阻塞启动。<paramref name="exclusive"/> 为 true 时只使用该目录
    /// （及其 lib 子目录），不再搜索程序目录、环境变量和系统目录。
    /// </summary>
    public static void Configure(string? rootPath, bool exclusive = false)
    {
        lock (SyncRoot)
        {
            configuredRootPath = rootPath;
            exclusiveRoot = exclusive && !string.IsNullOrWhiteSpace(rootPath);
        }
    }

    public static void Initialize()
    {
        lock (SyncRoot)
        {
            if (initialized) return;
            if (IsExcluded)
            {
                diagnosticSummary = NotIncludedSummary;
                failure = new FFmpegRuntimeException(FFmpegRuntimeProblem.NotIncluded, null, diagnosticSummary);
                throw failure;
            }
            if (IsStaticallyLinked)
            {
                InitializeStatic();
                return;
            }
            var notes = new List<string>();
            FFmpegRuntimeException? closest = null;
            var candidates = CandidateDirectories(configuredRootPath, exclusiveRoot).ToArray();
            foreach (var directory in candidates)
            {
                if (!Directory.Exists(directory)) continue;
                try
                {
                    var loaded = LoadDirectory(directory);
                    foreach (var library in loaded) Handles.Add(library.Key, library.Value);
                    runtimeDirectory = directory;
                    initialized = true;
                    failure = null;
                    diagnosticSummary = $"FFmpeg 9 runtime resolved from '{directory}'.";
                    Log?.Invoke(diagnosticSummary);
                    LoadOptionalDiscLibraries(directory);
                    return;
                }
                catch (FFmpegRuntimeException exception)
                {
                    notes.Add($"Checked '{directory}': {exception.Message}");
                    // 目录里至少有部分运行库时，它的问题比“未找到”更能说明情况。
                    if (exception.Problem != FFmpegRuntimeProblem.NotFound && closest is null)
                        closest = exception;
                }
            }
            diagnosticSummary = "Unable to find a compatible FFmpeg 9 runtime. "
                + "Restore the complete matching FFmpegSharedLibraries runtime beside the application, "
                + "or set FFmpegRootPath / TSCUTTER_FFMPEG_ROOT to its directory."
                + Environment.NewLine + string.Join(Environment.NewLine, notes);
            Log?.Invoke(diagnosticSummary);
            failure = closest is null
                ? new FFmpegRuntimeException(FFmpegRuntimeProblem.NotFound, exclusiveRoot ? candidates.FirstOrDefault() : null,
                    diagnosticSummary)
                : new FFmpegRuntimeException(closest.Problem, closest.Directory, diagnosticSummary, closest.InnerException);
        }
    }

    private static void InitializeStatic()
    {
        try
        {
            ValidateStatic("avutil", NativeMethods.avutil_version(), 61);
            ValidateStatic("avcodec", NativeMethods.avcodec_version(), 63);
            ValidateStatic("avformat", NativeMethods.avformat_version(), 63);
            StaticComponentValidation?.Invoke();
        }
        catch (InvalidOperationException exception)
        {
            failure = new FFmpegRuntimeException(FFmpegRuntimeProblem.IncompatibleVersion, null, exception.Message, exception);
            throw failure;
        }
        diagnosticSummary = StaticSummary;
        initialized = true;
    }

    /// <summary>核对静态链入组件的 ABI 主版本。</summary>
    public static void ValidateStatic(string component, uint version, int major)
    {
        if (version >> 16 != major)
            throw new InvalidOperationException($"Statically linked {component}: expected ABI {major}, got {version >> 16}.");
    }

    // 光盘枚举依赖 libbluray / libdvdread；缺失时仅影响蓝光/DVD 入口，不影响普通文件预览。
    private static void LoadOptionalDiscLibraries(string directory)
    {
        var names = new[] { "bluray", "dvdread" };
        for (var index = 0; index < OptionalLibraries.Length; index++)
        {
            var component = names[index];
            var format = Handles["avformat"];
            var marker = component == "bluray" ? "bd_get_version" : "DVDOpen";
            if (NativeLibrary.TryGetExport(format, marker, out _))
            {
                Handles[component] = format;
                continue;
            }
            foreach (var fileName in OptionalLibraries[index])
            {
                var path = Path.Combine(directory, fileName);
                if (!File.Exists(path)) continue;
                try
                {
                    Handles[component] = NativeLibrary.Load(path);
                    OptionalLoadErrors.Remove(component);
                    Log?.Invoke($"Disc library loaded: {fileName}");
                    break;
                }
                catch (Exception exception)
                {
                    OptionalLoadErrors[component] = exception;
                    Log?.Invoke($"Disc library '{fileName}' could not be loaded: {exception.Message}");
                }
            }
        }
    }

    internal static bool TryGetOptionalLibrary(string component, out IntPtr handle)
    {
        lock (SyncRoot)
        {
            if (!initialized) Initialize();
            if (Handles.TryGetValue(component, out handle) && handle != IntPtr.Zero)
                return true;
            if (OptionalLoadErrors.TryGetValue(component, out var optionalFailure))
                throw new DllNotFoundException($"The optional disc library '{component}' could not be loaded.", optionalFailure);
            return false;
        }
    }

    internal static IntPtr ResolveLibrary(string component)
    {
        lock (SyncRoot)
        {
            if (!initialized) Initialize();
            if (initialized && component == "ass")
            {
                var filter = Handles["avfilter"];
                if (!subtitlesValidated)
                {
                    ValidateSubtitleSupport(filter, Path.Combine(runtimeDirectory!, LibraryFileName("avfilter", 12)));
                    subtitlesValidated = true;
                }
                return filter;
            }
            if (Handles.TryGetValue(component, out var handle)) return handle;
            throw failure ?? new DllNotFoundException(diagnosticSummary);
        }
    }

    internal static string LibraryFileName(string component, int major) => OperatingSystem.IsWindows()
        ? $"{component}-{major}.dll" : OperatingSystem.IsMacOS()
        ? $"lib{component}.{major}.dylib" : $"lib{component}.so.{major}";

    /// <summary>运行库目录应包含的文件名（按当前操作系统的命名规则）。</summary>
    public static IReadOnlyList<string> RequiredLibraryFileNames =>
        Libraries.Select(library => LibraryFileName(library.Name, library.Major)).ToArray();

    internal static Dictionary<string, IntPtr> LoadDirectory(string directory)
    {
        var missing = Libraries.Where(l => !File.Exists(Path.Combine(directory, LibraryFileName(l.Name, l.Major))))
            .Select(l => LibraryFileName(l.Name, l.Major)).ToArray();
        if (missing.Length == Libraries.Length)
            throw new FFmpegRuntimeException(FFmpegRuntimeProblem.NotFound, directory,
                $"Missing runtime libraries: {string.Join(", ", missing)}. Restore the complete matching runtime package.");
        if (missing.Length != 0)
            throw new FFmpegRuntimeException(FFmpegRuntimeProblem.MissingLibraries, directory,
                $"Missing runtime libraries: {string.Join(", ", missing)}. Restore the complete matching runtime package.");

        var loaded = new Dictionary<string, IntPtr>(StringComparer.Ordinal);
        var currentFile = "";
        try
        {
            foreach (var library in Libraries)
            {
                currentFile = Path.Combine(directory, LibraryFileName(library.Name, library.Major));
                var handle = NativeLibrary.Load(currentFile);
                loaded.Add(library.Name, handle);
                ValidateVersion(handle, library.Name, library.Major);
            }
            return loaded;
        }
        catch (Exception exception)
        {
            foreach (var handle in loaded.Values.Reverse()) NativeLibrary.Free(handle);
            var (problem, detail) = exception switch
            {
                BadImageFormatException => (FFmpegRuntimeProblem.IncompatibleArchitecture,
                    "The file is damaged or targets a different operating system or CPU architecture. " + exception.Message),
                InvalidOperationException or EntryPointNotFoundException => (FFmpegRuntimeProblem.IncompatibleVersion, exception.Message),
                _ => (FFmpegRuntimeProblem.LoadFailed, exception.Message)
            };
            throw new FFmpegRuntimeException(problem, directory, $"Unable to load '{currentFile}': {detail} "
                + "Restore the complete matching runtime package; avoid mixing libraries from different builds.", exception);
        }
    }

    // 字幕接口静态合入 avfilter。按需验证，普通预览无需依赖字幕接口是否存在。
    internal static void ValidateSubtitleSupport(IntPtr handle, string libraryPath)
    {
        try
        {
            ValidateVersion(handle, "ass", 0);
            foreach (var symbol in SubtitleExports) RequireExport(handle, symbol);
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or InvalidOperationException)
        {
            throw new DllNotFoundException(
                $"Subtitle rendering is unavailable in '{libraryPath}': {exception.Message} "
                + "This avfilter must export the embedded libass API (0.17.4 or later). "
                + "Restore the complete matching subtitle-enabled FFmpegSharedLibraries runtime package.", exception);
        }
    }

    private static IntPtr RequireExport(IntPtr handle, string symbol) =>
        NativeLibrary.TryGetExport(handle, symbol, out var address) ? address
            : throw new EntryPointNotFoundException($"Missing required entry point '{symbol}'. The runtime is incompatible or incomplete.");

    private static unsafe void ValidateVersion(IntPtr handle, string component, int expectedMajor)
    {
        // 文件名不足以保证 ABI 一致：在读取任何原生结构之前验证真正的版本。
        var symbol = component == "ass" ? "ass_library_version" : component + "_version";
        var version = (delegate* unmanaged[Cdecl]<uint>)RequireExport(handle, symbol);
        var actual = version();
        if (component == "ass")
        {
            if (actual < 0x01704000 || actual >= 0x10000000)
                throw new InvalidOperationException($"libass: expected API 0.17.4 or later within major version 0, got 0x{actual:X8}.");
        }
        else if (actual >> 16 != expectedMajor)
            throw new InvalidOperationException($"{component}: expected ABI {expectedMajor}, got {actual >> 16}.");
    }

    private static IEnumerable<string> CandidateDirectories(string? rootPath, bool exclusive)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var candidates = exclusive
            ? new List<string?> { rootPath }
            : new List<string?>
            {
                AppContext.BaseDirectory,
                rootPath,
                Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_ROOT"),
                Environment.GetEnvironmentVariable("FFMPEG_ROOT")
            };
        if (!exclusive && OperatingSystem.IsMacOS())
            candidates.AddRange(["/opt/homebrew/opt/ffmpeg@9/lib", "/usr/local/opt/ffmpeg@9/lib",
                "/opt/homebrew/opt/ffmpeg/lib", "/usr/local/opt/ffmpeg/lib", "/opt/homebrew/lib", "/usr/local/lib"]);
        else if (!exclusive && OperatingSystem.IsLinux())
            candidates.AddRange(["/usr/local/lib", "/usr/lib/x86_64-linux-gnu", "/usr/lib/aarch64-linux-gnu", "/usr/lib"]);
        foreach (var value in candidates)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var path = Environment.ExpandEnvironmentVariables(value.Trim());
            if (!Path.IsPathRooted(path))
            {
                // 只有显式指定的目录才接受相对路径（相对当前目录）。
                if (!exclusive) continue;
                path = Path.GetFullPath(path);
            }
            path = Path.GetFullPath(path);
            if (seen.Add(path)) yield return path;
            var lib = Path.Combine(path, "lib");
            if (seen.Add(lib)) yield return lib;
        }
    }

    public static string BuildLoadFailureMessage(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                return current.Message.Contains(diagnosticSummary, StringComparison.Ordinal) ? current.Message
                    : $"{current.Message}{Environment.NewLine}{Environment.NewLine}{diagnosticSummary}";
        return exception.Message;
    }

    public static string GetDiagnosticSummary() => diagnosticSummary;
}
