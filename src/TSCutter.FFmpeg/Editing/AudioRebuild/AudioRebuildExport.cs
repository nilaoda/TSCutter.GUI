using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

namespace TSCutter.FFmpeg.Editing.AudioRebuild;

/// <summary>写出时重建音轨或删除轨道的导出未能完成；<see cref="Exception.InnerException"/> 是具体原因，输出已删除。</summary>
public sealed class AudioRebuildFailedException(Exception inner) : Exception(inner.Message, inner);

/// <summary>
/// 在导出期间接入写出时的音轨重建（杜比 E 转码、多轨合并）、轨道删除、轨道语言与 TS 输出处理，桌面端与命令行共用。
/// 都不需要时直接导出；需要时导出服务经 <see cref="TsOutputFile"/> 打开的 TS 输出改为重组流，
/// 调用方可接管独立 FLAC 文件的发布与清理，使其与最终输出一并完成。
/// </summary>
internal static class AudioRebuildExport
{
    public static async Task<ExportModifiers> RunAsync(string sourcePath, string outputPath, AudioRebuildPlan? plan,
        IReadOnlyList<int>? excludedPids, TsOutputProcessing processing, ExportTsCheckSession? session,
        Func<ExportTsCheckSession?, Task> export, AudioRebuildSideFiles? sideFiles = null,
        IReadOnlyDictionary<int, string>? audioLanguages = null)
    {
        var transcode = plan is { HasWork: true };
        if (!transcode && excludedPids is not { Count: > 0 } && audioLanguages is not { Count: > 0 } &&
            processing == TsOutputProcessing.None)
        {
            await export(session).ConfigureAwait(false);
            return ExportModifiers.None;
        }
        var setup = new AudioRebuildSetup(plan, sourcePath, outputPath, session, excludedPids, processing, sideFiles,
            audioLanguages);
        TsOutputFile.Current = setup;
        try
        {
            await export(null).ConfigureAwait(false);
            // 没有经过重组流的导出路径（例如由封装器写出的输出）不支持转码；
            // 这类路径（智能剪辑由复用器写出时）已按轨道选择与语言建立输出流，不需要再改写节目表。
            var failure = setup.Error ?? (setup.StreamCount == 0 && transcode
                ? new NotSupportedException("This export path does not support audio rebuilding.")
                : processing != TsOutputProcessing.None && setup.ProcessedStreamCount == 0
                    ? new NotSupportedException("This export path does not support TS output processing.") : null);
            if (failure is not null)
            {
                TryDeleteOutput(outputPath);
                throw Failed(failure);
            }
            if (sideFiles is null)
                setup.SideFiles.Publish();
            return Modifiers(setup, excludedPids, processing);
        }
        catch
        {
            if (sideFiles is null)
                setup.SideFiles.Discard();
            throw;
        }
        finally
        {
            TsOutputFile.Current = null;
        }
    }

    /// <summary>
    /// 把 <paramref name="export"/> 写出的剪辑 TS 经重组后顺序写入 <paramref name="target"/>，不经文件；重组规则、
    /// 失败条件与返回的标记都与 <see cref="RunAsync"/> 写文件时相同。独立 FLAC 文件由 <paramref name="sideFiles"/>
    /// 的宿主发布或清理；目标流由调用方处理。
    /// </summary>
    public static async Task<ExportModifiers> RunToStreamAsync(string sourcePath, AudioRebuildPlan? plan,
        IReadOnlyList<int>? excludedPids, AudioRebuildSideFiles sideFiles, Stream target, Func<Stream, Task> export)
    {
        var setup = new AudioRebuildSetup(plan, sourcePath, sideFiles.OutputPath, null, excludedPids,
            TsOutputProcessing.None, sideFiles);
        var stream = new AudioRebuildTransportStream(target, setup);
        try
        {
            await export(stream).ConfigureAwait(false);
        }
        catch
        {
            stream.Abandon();
            throw;
        }
        await stream.DisposeAsync().ConfigureAwait(false);
        var failure = setup.Error ?? (setup.StreamCount == 0 && plan is { HasWork: true }
            ? new NotSupportedException("This export path does not support audio rebuilding.") : null);
        if (failure is not null)
            throw Failed(failure);
        return Modifiers(setup, excludedPids, TsOutputProcessing.None);
    }

    // 收尾时的文件错误（例如独立 FLAC 与已有文件同名）与写出途中一样原样抛出，不算重建失败。
    private static Exception Failed(Exception failure)
    {
        if (failure is IOException)
            ExceptionDispatchInfo.Throw(failure);
        return new AudioRebuildFailedException(failure);
    }

    private static ExportModifiers Modifiers(AudioRebuildSetup setup, IReadOnlyList<int>? excludedPids,
        TsOutputProcessing processing)
    {
        var modifiers = ExportModifiers.None;
        if (setup.DolbyETranscoded)
            modifiers |= ExportModifiers.DolbyETranscoded;
        if (setup.ChannelsMerged)
            modifiers |= ExportModifiers.ChannelsMerged;
        if (setup.TracksRemoved || setup.StreamCount == 0 && excludedPids is { Count: > 0 })
            modifiers |= ExportModifiers.TracksSelected;
        if (processing.HasFlag(TsOutputProcessing.ZeroStartTime))
            modifiers |= ExportModifiers.StartTimeZeroed;
        if (processing.HasFlag(TsOutputProcessing.RemoveNullPackets))
            modifiers |= ExportModifiers.NullPacketsRemoved;
        if (setup.StuffingPacketsRemoved > 0)
            modifiers |= ExportModifiers.StuffingPacketsRemoved;
        return modifiers;
    }

    // 删除重建失败的输出；宿主接管清理时交给宿主。
    internal static void TryDeleteOutput(string path)
    {
        try
        {
            MediaFileAccessHost.Current.DiscardOutput(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Incomplete output was not removed: {exception.Message}");
        }
    }
}
