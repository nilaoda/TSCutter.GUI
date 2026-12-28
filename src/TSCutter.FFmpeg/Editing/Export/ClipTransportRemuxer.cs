using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>写出剪辑 TS 时向封装方登记的内容：多段的接缝、重建的 FLAC 音轨，以及需要补写的 PGS 字幕（没有时为 null）。</summary>
internal sealed record ClipRemuxLinks(RemuxJoinAligner Joins, TransportFlacTracks FlacTracks, PgsClipSubtitles? Subtitles,
    bool KeepsDvbSubtitles = false);

/// <summary>
/// 边剪边封装：剪辑 TS 经有界内存管道直接送入 MKV/MP4 封装器，剪辑内容始终不写入磁盘。
/// 给出检测会话时，送入封装器的字节同时交给它检测。
/// </summary>
internal static class ClipTransportRemuxer
{
    /// <param name="write">把剪辑 TS 顺序写入给定流，返回导出标记；写出每个片段之前向 <see cref="ClipRemuxLinks"/> 登记。</param>
    /// <param name="writeConfiguration">
    /// 重新写出同一剪辑，只用于查找出现得较晚的音轨参数与 AV3A 配置，找到后即取消；为 null 时只在已缓存的开头寻找。
    /// </param>
    /// <param name="replacedPids">写出时被新音轨取代的来源 PID，不能按源文件的内容补全参数。</param>
    /// <param name="audioLanguages">指定了语言的来源轨道（PID），见 <see cref="AudioTrackLanguages"/>。</param>
    /// <returns>封装结果与写出方报告的导出标记。</returns>
    public static async Task<(MediaMuxResult Mux, ExportModifiers Written)> RunAsync(string sourcePath, string outputPath,
        string container, Func<Stream, ClipRemuxLinks, CancellationToken, Task<ExportModifiers>> write,
        Func<Stream, CancellationToken, Task>? writeConfiguration, IReadOnlyList<int>? excludedPids,
        ExportTsCheckSession? check, IReadOnlyList<int>? replacedPids,
        IReadOnlyDictionary<int, string>? audioLanguages, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        // 只有 MKV 能保存 PGS 与 DVB 字幕。
        using var subtitles = container == "mkv" ? PgsClipSubtitles.Open(sourcePath, excludedPids ?? [], stop.Token) : null;
        var links = new ClipRemuxLinks(new RemuxJoinAligner(), new TransportFlacTracks(), subtitles, container == "mkv");
        var written = ExportModifiers.None;
        MediaMuxResult result;
        var feed = new Feed(async (stream, writeToken) =>
        {
            if (check is null)
            {
                written = await write(stream, links, writeToken).ConfigureAwait(false);
                return;
            }
            await using var checking = new TsDetectingWriteStream(stream, check);
            written = await write(checking, links, writeToken).ConfigureAwait(false);
        }, stop.Token);
        try
        {
            result = await new MediaMuxService().ExportTransportAsync(sourcePath, outputPath, container, feed.Reader, null,
                stop.Token, excludedPids, writeConfiguration is null ? null : () => new Feed(writeConfiguration, stop.Token).Reader,
                replacedPids, audioLanguages, links)
                .ConfigureAwait(false);
        }
        catch (FFmpegException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            await feed.DisposeAsync().ConfigureAwait(false);
        }
        // 封装读到流结尾时写出方已经结束，标记在此之前已经取得。
        return (result, written);
    }

    /// <summary>后台写出、前台顺序读取的有界管道；释放读取流时取消写出并等它结束。</summary>
    private sealed class Feed : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly Pipe _pipe = new(new PipeOptions(pauseWriterThreshold: 2 * 1024 * 1024,
            resumeWriterThreshold: 1024 * 1024, useSynchronizationContext: false));
        private readonly Task _producing;
        private int _disposed;

        public Feed(Func<Stream, CancellationToken, Task> write, CancellationToken token)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            Reader = new FeedStream(_pipe.Reader.AsStream(leaveOpen: true), this);
            var writeToken = _stop.Token;
            _producing = Task.Run(() => ProduceAsync(write, writeToken));
        }

        public Stream Reader { get; }

        private async Task ProduceAsync(Func<Stream, CancellationToken, Task> write, CancellationToken token)
        {
            Exception? failure = null;
            try
            {
                await using var output = _pipe.Writer.AsStream(leaveOpen: true);
                await write(output, token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                // 读取端在 EOF 前收到写入错误；读取提前结束时取消写入，释放反压阻塞。
                await _pipe.Writer.CompleteAsync(failure).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            await _stop.CancelAsync().ConfigureAwait(false);
            await _pipe.Reader.CompleteAsync().ConfigureAwait(false);
            await _producing.ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    /// <summary>管道的只读流；释放时一并结束写出方。只在封装的工作线程上同步读取和释放。</summary>
    private sealed class FeedStream(Stream inner, Feed feed) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                feed.DisposeAsync().AsTask().GetAwaiter().GetResult();
            base.Dispose(disposing);
        }
    }
}
