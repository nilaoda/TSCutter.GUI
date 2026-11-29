using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using System;
using System.Linq;
using Classic.CommonControls;
using Classic.CommonControls.Dialogs;
using Avalonia.Headless;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.Web;

namespace TSCutter.GUI;

sealed class Program
{
    private static string? StartupErrorMessage { get; set; }

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        // Hidden helper used by in-place updates on Windows: a copy of the running
        // executable replaces the original after the main process has exited.
        // Handle it before storage initialization: the helper must use only the
        // data directory supplied by its parent, never one near its temp exe.
        if (args.Length >= 7 && args[0] == "--apply-update")
            return UpdateService.RunWindowsHelper(args[1], args[2], args[3], args[4], args[5],
                args.Skip(7).ToArray(), args[6]);

        // A "TSCutter.GUI.portable" marker beside the executable (or beside the
        // macOS bundle) moves app data into a data folder next to the install;
        // seed it before any service reads a path.
        AppDataPaths.Initialize();
        if (!string.IsNullOrEmpty(AppDataPaths.StartupError))
        {
            var message = AppDataPaths.StartupError;
            Console.Error.WriteLine(message);
            try
            {
                StartupErrorMessage = message;
                // Normal startup needs the storage that just failed, so use a
                // minimal Avalonia app whose only job is to show the localized
                // dialog and exit with code 2.
                BuildAvaloniaApp<StartupErrorApp>().StartWithClassicDesktopLifetime([]);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
            }

            return 2;
        }

#if TSCUTTER_GRAPHICS_STATIC
        if (args.Length == 1 && args[0] == "--verify-static-graphics")
            return Utils.Media.NativeGraphicsSmokeTest.Run();
#endif
#if TSCUTTER_FFMPEG_STATIC
        if (args.Length > 0 && args[0] == "--verify-static-ffmpeg")
            return args.Length == 2 ? FFmpeg.FFmpegStaticSmokeTest.Run(args[1]) : 2;
#endif
        if (args is ["--web-ui", ..])
        {
            try
            {
                var session = WebUiSession.Configure(args);
                MediaFileAccess.ConfigureForProcess(new MediaFileAccess(session.Workspace, LocalizeWorkspaceError));
            }
            catch (Exception error) when (error is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(error.Message);
                return 2;
            }

            return AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia()
                .UseWebUiRendering()
                .WithInterFont()
                .With(CreateFontManagerOptions())
                .StartWithClassicDesktopLifetime([]);
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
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
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp<App>();

    private static AppBuilder BuildAvaloniaApp<TApp>() where TApp : Application, new()
        => AppBuilder.Configure<TApp>()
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
        FontFallbacks = OperatingSystem.IsMacOS() ? new Themes.MacOSFontFallbacks() : null
    };

    /// <summary>
    /// Only used when portable storage is unusable. Skips the regular app startup
    /// (which needs that storage), shows a localized error, then shuts down with 2.
    /// </summary>
    private sealed class StartupErrorApp : App
    {
        public StartupErrorApp()
        {
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                // The lifetime shows the main window before starting the dispatcher
                // loop; MessageBox.ShowDialog needs a visible owner window.
                desktop.MainWindow = new Window
                {
                    Title = "TSCutter",
                    Width = 320,
                    Height = 200,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = false
                };
            }

            // Post so the dialog is opened after the dispatcher main loop starts.
            Dispatcher.UIThread.Post(ShowErrorDialogAndExit);
        }

        private async void ShowErrorDialogAndExit()
        {
            // Best effort: honor the user's saved language for the message.
            try
            {
                App.ConfigService?.Load();
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
            }

            try
            {
                var strings = LocalizationManager.Instance;
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                    desktop.MainWindow is { } owner)
                {
                    await MessageBox.ShowDialog(owner,
                        string.Format(strings.String_Update_PortableStorageError, StartupErrorMessage),
                        strings.String_Error,
                        MessageBoxButtons.Ok, MessageBoxIcon.Error);
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
            }
            finally
            {
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                    desktop.Shutdown(2);
                else
                    Environment.Exit(2);
            }
        }
    }
}
