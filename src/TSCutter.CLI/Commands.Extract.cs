using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Processing;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    /// <summary>
    /// 全部轨道在一次读取中写入同目录临时文件，均非空后才发布（<paramref name="overwrite"/> 为 true 时替换已有文件）；
    /// 失败时回滚本次拥有的整批输出。
    /// </summary>
    internal static async Task<int> ExtractAsync(CLIText text, string inputPath,
        IReadOnlyList<TsEsExtractionOutput> outputs, JsonObject? json, CancellationToken token,
        IMediaFileAccess? fileAccess = null, bool overwrite = false)
    {
        inputPath = Path.GetFullPath(inputPath);
        outputs = outputs.Select(output => new TsEsExtractionOutput
        {
            Pid = output.Pid,
            OutputPath = Path.GetFullPath(output.OutputPath)
        }).ToArray();
        TsEsExtractorService.ValidatePaths(inputPath, outputs, allowExisting: overwrite);
        foreach (var output in outputs)
            CheckOutput(output.OutputPath, [inputPath], overwrite);

        var temporary = outputs.Select(output => new TsEsExtractionOutput
        {
            Pid = output.Pid,
            OutputPath = Path.Combine(Path.GetDirectoryName(output.OutputPath)!, $".tscutter-extract-{Guid.NewGuid():N}.tmp")
        }).ToArray();
        using var access = new ExtractOutputAccess(fileAccess ?? OutputAccess(overwrite));
        var previousAccess = MediaFileAccessHost.Current;
        var status = new ProgressLine(text);
        MediaFileAccessHost.Current = access;
        try
        {
            var result = await new TsEsExtractorService().ExtractAsync(inputPath, temporary,
                progress: status.Enabled ? new ImmediateProgress<TsEsExtractionProgress>(value =>
                    status.Report("extract", text.String_Extract_Progress, value.Percent)) : null,
                cancellationToken: token).ConfigureAwait(false);
            status.End();
            token.ThrowIfCancellationRequested();
            var empty = result.Tracks.Where(track => track.BytesWritten == 0).Select(track => Pid(track.Pid)).ToArray();
            if (empty.Length > 0)
            {
                CLIConsole.Warning(text.String_Extract_EmptyTracks(string.Join(", ", empty)));
                return ExitCodes.InvalidInput;
            }
            for (var index = 0; index < outputs.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                access.PublishOutput(temporary[index].OutputPath, outputs[index].OutputPath, overwrite);
            }
            token.ThrowIfCancellationRequested();
            foreach (var output in outputs)
                access.Release(output.OutputPath);

            if (json is not null)
            {
                json["tracks"] = JsonRows(result.Tracks.Select((track, index) => (track, index)), entry => new JsonObject
                {
                    ["track"] = entry.track.Pid,
                    ["output"] = outputs[entry.index].OutputPath,
                    ["bytes_written"] = entry.track.BytesWritten,
                    ["transport_errors"] = entry.track.TransportErrors,
                    ["continuity_errors"] = entry.track.ContinuityErrors,
                    ["duplicate_packets"] = entry.track.DuplicatePackets,
                    ["invalid_packets"] = entry.track.InvalidPackets,
                    ["malformed_pes_headers"] = entry.track.MalformedPesHeaders,
                    ["scrambled_packets"] = entry.track.ScrambledPackets
                });
                json["bytes_written"] = result.BytesWritten;
                json["sync_loss_bytes"] = result.SyncLossBytes;
                json["anomalies"] = result.AnomalyCount;
                return ExitCodes.Success;
            }

            for (var index = 0; index < result.Tracks.Length; index++)
            {
                var track = result.Tracks[index];
                CLIConsole.Heading(text.String_Extract_TrackHeading(Pid(track.Pid)));
                WriteTextField("  " + text.String_Merge_Output, outputs[index].OutputPath);
                WriteTextField("  " + text.String_Extract_BytesWritten, Invariant(track.BytesWritten));
                WriteTextField("  " + text.String_Extract_TransportErrors, Invariant(track.TransportErrors));
                WriteTextField("  " + text.String_Extract_ContinuityErrors, Invariant(track.ContinuityErrors));
                WriteTextField("  " + text.String_Extract_DuplicatePackets, Invariant(track.DuplicatePackets));
                WriteTextField("  " + text.String_Extract_InvalidPackets, Invariant(track.InvalidPackets));
                WriteTextField("  " + text.String_Extract_MalformedPesHeaders, Invariant(track.MalformedPesHeaders));
                WriteTextField("  " + text.String_Extract_ScrambledPackets, Invariant(track.ScrambledPackets));
            }
            WriteTextField(text.String_Extract_BytesWritten, Invariant(result.BytesWritten));
            WriteTextField(text.String_Extract_SyncLossBytes, Invariant(result.SyncLossBytes));
            WriteTextField(text.String_Extract_Anomalies, Invariant(result.AnomalyCount));
            return ExitCodes.Success;
        }
        catch (MediaOutputConflictException conflict)
        {
            CLIConsole.Error(ConflictMessage(text, conflict.Path, conflict.SameAsSource));
            return ExitCodes.FileError;
        }
        finally
        {
            status.End();
            foreach (var path in temporary.Concat(outputs).Select(output => output.OutputPath))
                access.CleanUp(text, path);
            MediaFileAccessHost.Current = previousAccess;
        }
    }

    /// <summary>仅供 extract 使用：记录整批临时文件及发布输出的身份，保守地按身份回滚。</summary>
    private sealed class ExtractOutputAccess(IMediaFileAccess inner) : IMediaFileAccess, IDisposable
    {
        private readonly Dictionary<string, OutputFileOwnership> _owned = new(MediaFileUtil.PathComparer);

        public bool IsRestricted => inner.IsRestricted;
        public void DemandReadable(string path) => inner.DemandReadable(path);
        public void DemandOutput(string path) => inner.DemandOutput(path);
        public void BeginMediaOutput(string path, IEnumerable<string> sources) => inner.BeginMediaOutput(path, sources);

        FileStream IMediaFileAccess.OpenOutput(string path, FileMode mode, FileAccess access, FileShare share,
            int bufferSize, FileOptions options, IEnumerable<string>? sources)
        {
            var stream = inner.OpenOutput(path, mode, access, share, bufferSize, options, sources);
            try
            {
                var ownership = OutputFileOwnership.Capture(Path.GetFullPath(path), stream.SafeFileHandle);
                if (!_owned.TryAdd(Path.GetFullPath(path), ownership))
                    ownership.Dispose();
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        // 由调用方自己的文件流新建的输出：与经 OpenOutput 新建的同样记录身份。
        void IMediaFileAccess.OutputCreated(string path, FileStream stream)
        {
            inner.OutputCreated(path, stream);
            var ownership = OutputFileOwnership.Capture(Path.GetFullPath(path), stream.SafeFileHandle);
            if (!_owned.TryAdd(Path.GetFullPath(path), ownership))
                ownership.Dispose();
        }

        public void PublishOutput(string temporaryPath, string outputPath, bool overwrite)
        {
            var temporary = Path.GetFullPath(temporaryPath);
            var ownership = _owned[temporary];
            inner.PublishOutput(temporaryPath, outputPath, overwrite);
            _owned.Remove(temporary);
            _owned.Add(Path.GetFullPath(outputPath), ownership);
        }

        // 引擎放弃的临时文件也由整批任务的 finally 统一清理。
        public void DiscardOutput(string path) { }

        public void Release(string path)
        {
            if (_owned.Remove(Path.GetFullPath(path), out var ownership))
                ownership.Dispose();
        }

        public void CleanUp(CLIText text, string path)
        {
            path = Path.GetFullPath(path);
            if (!_owned.Remove(path, out var ownership))
                return;
            using (ownership)
            {
                if (!ownership.TryDelete(path))
                    CLIConsole.Notice(text.String_Common_OutputRetained(path));
            }
        }

        public void Dispose()
        {
            foreach (var ownership in _owned.Values)
                ownership.Dispose();
            _owned.Clear();
        }
    }
}
