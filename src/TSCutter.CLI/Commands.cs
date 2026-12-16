using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using TSCutter.Core.IO;

namespace TSCutter.CLI;

internal static class ExitCodes
{
    public const int Success = 0;
    public const int InvalidArguments = 1;
    public const int FileError = 2;
    public const int InvalidInput = 3;
    public const int CheckFoundErrors = 4;
    public const int FFmpegRuntimeError = 5;
    public const int Cancelled = 130;
}

internal static partial class Commands
{
    private static FileStream OpenSource(string path, int bufferSize = 4096, FileOptions options = FileOptions.None) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize, options);

    private static string Pid(int pid) => string.Create(CultureInfo.InvariantCulture, $"0x{pid:X4}");

    /// <summary>
    /// --overwrite 对应的读写规则：不覆盖时目标已存在即失败；覆盖时开始写出前删除已有文件、发布时直接替换，
    /// 与桌面端确认替换后相同。两种规则都拒绝与来源相同的输出。
    /// </summary>
    internal static IMediaFileAccess OutputAccess(bool overwrite) =>
        overwrite ? OverwriteMediaFileAccess.Instance : NoOverwriteMediaFileAccess.Instance;

    /// <summary>执行前检查输出（与来源相同、目录不存在、不覆盖时目标已存在），失败时抛出；只检查，不改动已有文件。</summary>
    internal static void CheckOutput(string path, IEnumerable<string> sources, bool overwrite)
    {
        if (overwrite)
            OverwriteMediaFileAccess.CheckOutput(path, sources);
        else
            NoOverwriteMediaFileAccess.Instance.BeginMediaOutput(path, sources);
    }

    /// <summary>输出冲突的诊断：与来源相同、目标是目录，或目标已有文件（提示可用 --overwrite 替换）。</summary>
    internal static string ConflictMessage(CLIText text, string path, bool sameAsSource) =>
        sameAsSource ? text.String_Common_SameFile
        : Directory.Exists(path) ? text.String_Common_OutputIsFolder(path)
        : text.String_Common_OutputExists(path);

    /// <summary>
    /// 目标与任一输入相同、不覆盖时已存在或覆盖时是目录：输出诊断并返回退出码；所在目录不存在时抛出，按文件错误报告。
    /// 只检查，不改动已有文件：覆盖时已有文件留到开始写出或发布时再替换。
    /// </summary>
    private static int? RejectOutput(CLIText text, string outputPath, IReadOnlyList<string> inputs, bool overwrite)
    {
        try
        {
            CheckOutput(outputPath, inputs, overwrite);
            return null;
        }
        catch (MediaOutputConflictException conflict)
        {
            CLIConsole.Error(ConflictMessage(text, conflict.Path, conflict.SameAsSource));
            return ExitCodes.FileError;
        }
    }

    private static void WriteTextField(string label, string value, Tone? tone = null) => CLIConsole.Field(label, value, tone);

    private static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string YesNo(CLIText text, bool value) => value ? text.String_Common_Yes : text.String_Common_No;

    /// <summary>在报告线程上直接执行回调，避免进度消息在命令结束后才输出。</summary>
    private sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
