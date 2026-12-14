using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Processing;

namespace TSCutter.Core.Editing;

/// <summary>
/// 只导出一个节目的合并输出：逐包经 <see cref="TsProgramFilterWriter"/> 筛选写入，节目表与 EIT 按所选节目重写，
/// 每块写完后按需刷新。每个区间开始时按切点处生效的节目表设置路由（<see cref="TsProgramFilterWriter.LocateTablesAsync"/>）。
/// 调用方先调用 <see cref="TsProgramFilterWriter.WriteInitialTables"/>。
/// </summary>
public sealed class TsProgramMergeOutput(TsProgramFilterWriter writer, int stride, long? preparedCutPosition = null) : ITsClipMergeOutput
{
    public ValueTask BeginSegmentAsync(Stream source, long position, CancellationToken cancellationToken)
    {
        writer.BeginSegment();
        // 显式恢复的快照已按源文件与切点校验，只在对应的首个区间使用。
        if (position == preparedCutPosition)
        {
            preparedCutPosition = null;
            cancellationToken.ThrowIfCancellationRequested();
            return default;
        }
        return writer.LocateTablesAsync(source, position, cancellationToken);
    }

    // 上一块各包是否原样写出，按包序；随块长复用。
    private bool[] _written = [];

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> packets, long sourcePosition, CancellationToken cancellationToken)
    {
        var count = packets.Length / stride;
        if (_written.Length < count)
            _written = new bool[count];
        for (var index = 0; index < count; index++)
            _written[index] = writer.WriteFilteredPacket(packets.Span.Slice(index * stride, stride), sourcePosition + index * stride);
        await writer.FlushIfNeededAsync(cancellationToken).ConfigureAwait(false);
    }

    public bool Wrote(int index) => _written[index];

    public ValueTask CompleteAsync(CancellationToken cancellationToken) => writer.CompleteAsync(cancellationToken);
}
