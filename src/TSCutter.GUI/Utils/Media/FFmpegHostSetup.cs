using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

namespace TSCutter.GUI.Utils.Media;

/// <summary>
/// 桌面端接入共用 FFmpeg 库的宿主设置：媒体读写跟随当前进程的 <see cref="Files.MediaFileAccess"/>（远程工作区可能在运行中切换），
/// 运行库加载信息写到控制台日志；静态链接时额外核对滤镜、字幕等组件的版本。
/// </summary>
internal static class FFmpegHostSetup
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        MediaFileAccessHost.Current = CurrentMediaFileAccess.Instance;
        // 共用库抛出的包布局异常直接带界面语言的说明。
        TsPacketLayoutErrors.MessageProvider = TransportStream.Packets.TsPacketLayoutExtensions.Describe;
        FFmpegNativeBootstrapper.Log = Console.WriteLine;
#if TSCUTTER_FFMPEG_STATIC
        FFmpegNativeBootstrapper.StaticComponentValidation = ValidateStaticComponents;
#endif
    }

#if TSCUTTER_FFMPEG_STATIC
    private static void ValidateStaticComponents()
    {
        FFmpegNativeBootstrapper.ValidateStatic("avfilter", NativeMethods.avfilter_version(), 12);
        FFmpegNativeBootstrapper.ValidateStatic("avdevice", NativeMethods.avdevice_version(), 63);
        FFmpegNativeBootstrapper.ValidateStatic("swscale", NativeMethods.swscale_version(), 10);
        FFmpegNativeBootstrapper.ValidateStatic("swresample", NativeMethods.swresample_version(), 7);
        var ass = NativeMethods.ass_library_version();
        if (ass < 0x01704000 || ass >= 0x10000000)
            throw new InvalidOperationException($"Statically linked libass has incompatible version 0x{ass:X8}.");
    }
#endif

    private sealed class CurrentMediaFileAccess : IMediaFileAccess
    {
        public static CurrentMediaFileAccess Instance { get; } = new();

        private static IMediaFileAccess Current => Files.MediaFileAccess.Current;

        public bool IsRestricted => Current.IsRestricted;
        public void DemandReadable(string path) => Current.DemandReadable(path);
        public void DemandOutput(string path) => Current.DemandOutput(path);
        public void BeginMediaOutput(string path, IEnumerable<string> sources) => Current.BeginMediaOutput(path, sources);
        public void PublishOutput(string temporaryPath, string outputPath, bool overwrite) =>
            Current.PublishOutput(temporaryPath, outputPath, overwrite);
        public void PublishApprovedOutput(string temporaryPath, string outputPath, bool overwrite) =>
            Current.PublishApprovedOutput(temporaryPath, outputPath, overwrite);
        public FileMode PrepareOutput(string path, FileMode mode, IEnumerable<string>? sources = null) =>
            Current.PrepareOutput(path, mode, sources);
        public FileStream OpenOutput(string path, FileMode mode = FileMode.Create, FileAccess access = FileAccess.Write,
            FileShare share = FileShare.None, int bufferSize = 4096, FileOptions options = FileOptions.None,
            IEnumerable<string>? sources = null) => Current.OpenOutput(path, mode, access, share, bufferSize, options, sources);
        public bool IsOutputConflict(string path) => Current.IsOutputConflict(path);
        public IOException OutputConflict(string path, IOException error) => Current.OutputConflict(path, error);
        public void OutputCreated(string path, FileStream stream) => Current.OutputCreated(path, stream);
        public void DiscardOutput(string path) => Current.DiscardOutput(path);
    }
}
