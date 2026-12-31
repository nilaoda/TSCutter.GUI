using Avalonia;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Classic.CommonControls;
using Avalonia.Headless;
using TSCutter.Core.IO;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Mcp;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.Web;

namespace TSCutter.GUI;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        // Hidden helper used by in-place updates on Windows: a copy of the running
        // executable replaces the original after the main process has exited.
        if (args.Length >= 6 && args[0] == "--apply-update")
            return UpdateService.RunWindowsHelper(args[1], args[2], args[3], args[4], args[5], args.Skip(6).ToArray());
#if TSCUTTER_GRAPHICS_STATIC
        if (args.Length == 1 && args[0] == "--verify-static-graphics")
            return Utils.Media.NativeGraphicsSmokeTest.Run();
#endif
#if TSCUTTER_FFMPEG_STATIC
        if (args.Length == 1 && args[0] == "--verify-static-musl-runtime")
            return Utils.Application.MuslRuntimeSmokeTest.Run();
        if (args.Length > 0 && args[0] == "--verify-static-ffmpeg")
            return args.Length == 2 ? FFmpeg.FFmpegStaticSmokeTest.Run(args[1]) : 2;
#endif
        TemporaryOutputLog.Enable();
        // 网页端或桌面端提供 MCP 服务时，每次工具调用以这个隐藏参数另起本程序执行，不显示界面。
        if (args is [McpWorkerHost.Option, ..])
            return McpWorkerHost.Run(args);
        if (args is ["--web-ui", ..] or ["--web-user", ..])
        {
#if TSCUTTER_MUSL
            // 新建线程使用明确的栈大小，避免无头 UI 依赖 musl 对进程主线程栈边界的探测。
            var exitCode = 0;
            var uiThread = new Thread(() => exitCode = RunWebUi(args), 8 * 1024 * 1024);
            uiThread.Start();
            uiThread.Join();
            return exitCode;
#else
            return RunWebUi(args);
#endif
        }

        try
        {
            MisplacedSettings.MoveToUserFolder(Console.Error);
        }
        catch (IOException error)
        {
            Console.Error.WriteLine(error.Message);
        }
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static int RunWebUi(string[] args)
    {
        try
        {
            if (args is ["--web-user", ..])
                return WebUiCommandLine.RunUsersAsync(args, Console.In, Console.Out,
                    Console.IsInputRedirected ? null : WebUiCommandLine.ReadPassword).GetAwaiter().GetResult();
            if (WebUiCommandLine.WriteLaunchHelp(args, Console.Out))
                return 0;
            var options = WebUiCommandLine.ParseLaunch(args);
            if (options.Accounts)
            {
                if (options.ConfigPath == WebUiAccountStore.DefaultPath)
                    MisplacedSettings.MoveToUserFolder(Console.Error);
                return WebUiHeadlessHost.RunAsync(options).GetAwaiter().GetResult();
            }
            var session = WebUiSession.Configure(args);
            MediaFileAccess.ConfigureForProcess(new MediaFileAccess(session.Workspace, LocalizeWorkspaceError));
            if (Environment.GetEnvironmentVariable("TSCUTTER_WEB_STACK_DIAGNOSTICS") == "1")
            {
                Console.Error.WriteLine($"Web UI stack probe at startup: thread={Thread.CurrentThread.ManagedThreadId}; threadPool={Thread.CurrentThread.IsThreadPoolThread}; sufficient={System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()}");
            }
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }

        return AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .UseSkia()
            .UseWebUiRendering()
            .AfterPlatformServicesSetup(_ =>
            {
                WebUiClipboard.Install();
                WebUiShortcuts.Install();
            })
            .WithInterFont()
            .With(CreateFontManagerOptions())
            .StartWithClassicDesktopLifetime([]);
    }

    private static string LocalizeWorkspaceError(MediaFileAccessError error)
    {
        var strings = LocalizationManager.Instance;
        return error switch
        {
            MediaFileAccessError.InputOutsideWorkspace => strings.String_WebUi_MediaOutside,
            MediaFileAccessError.OutputOutsideWorkspace => strings.String_WebUi_OutputOutside,
            MediaFileAccessError.ProjectOutsideWorkspace => strings.String_WebUi_ProjectOutside,
            MediaFileAccessError.OutputExists => strings.String_WebUi_OutputExists,
            MediaFileAccessError.OutputMatchesSource => strings.String_TsFilter_Error_SameFile,
            _ => throw new ArgumentOutOfRangeException(nameof(error))
        };
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .AfterSetup(_ => WindowsPickerStorageProvider.Install())
            .With(new Win32PlatformOptions
            {
                // DirectComposition can spin without waiting for VSync on some Windows VMs.
                // Keep the modern GPU path and fall back to the redirection surface instead.
                // Windows 11 使用 DWM 圆角；较旧 Windows 使用直角外框，保留系统阴影。
                // 不设置固定物理像素的模糊层半径，避免与 DPI、最大化状态错位。
                WinUICompositionBackdropCornerRadius = null,
                CompositionMode =
                [
                    Win32CompositionMode.WinUIComposition,
                    Win32CompositionMode.RedirectionSurface
                ]
            })
            .UseMessageBoxSounds()
            .WithInterFont()
            .With(CreateFontManagerOptions())
            .LogToTrace();

    internal static Avalonia.Media.FontManagerOptions CreateFontManagerOptions() => new()
    {
#if TSCUTTER_MUSL
        DefaultFamilyName = "fonts:Inter#Inter",
#endif
        FontFallbacks = OperatingSystem.IsMacOS() ? new Themes.MacOSFontFallbacks() : null
    };
}
