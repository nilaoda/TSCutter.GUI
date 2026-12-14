using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.Core.TransportStream.Processing;

/// <summary>
/// 在写出遍历中跟踪源里当前生效的 PAT 与各节目的 PMT，供按节目或按 PID 过滤随源中换表调整路由与输出表。
/// 只组装 PID 0 与当前 PAT 列出的 PMT PID 上的 section。PAT 按传输流 ID 和版本收齐所有有效 section 后整体生效；
/// PMT 须为单个有效 section。重复广播时只比较字节。初始状态取自节目清单，源中出现有效表后以源为准。
/// 从不连续的切点起写时，<see cref="LocateAsync"/> 先按切点之前的源内容确定该处生效的表，所选节目的流定义不取自清单。
/// </summary>
public sealed class TsProgramTableTracker
{
    /// <summary>确定切点处的节目表时，第一次回读切点之前的字节数；未能确认时逐次加倍。</summary>
    public const int LocateInitialBytes = 1024 * 1024;

    /// <summary>确定切点处的节目表时，最多回读切点之前的字节数。</summary>
    public const int LocateMaximumBytes = 32 * 1024 * 1024;

    private readonly bool[] _tablePid = new bool[8192];
    private readonly TsPatAssembly _pat = new();
    private readonly Dictionary<int, TsPsiPacketAssembler> _assemblers = [];
    // 同一 PID 可承载多个节目的 PMT，按节目号分别缓存。
    private readonly Dictionary<int, byte[]> _appliedPmts = [];
    private readonly Action<ReadOnlySpan<byte>> _handler;
    private readonly TsCheckResult _catalog;
    private readonly bool _seedStreams;
    // 自上次回到初始状态以来，源中已有有效 PAT 生效，以及已由有效 PMT 确定流定义的节目。
    private readonly HashSet<int> _confirmedPrograms = [];
    private bool _patConfirmed;
    private int _currentPid;
    private bool _changed;

    public TsProgramTableTracker(TsCheckResult catalog, bool seedStreams = true)
    {
        _handler = Apply;
        _catalog = catalog;
        _seedStreams = seedStreams;
        Seed();
    }

    /// <summary>当前生效的节目（按节目号）。表变化时以新对象替换，未变化的节目保持同一对象。</summary>
    public Dictionary<int, TsCheckProgramSummary> Programs { get; } = [];

    public int TransportStreamId { get; private set; }

    /// <summary>PCR_PID 指向一个实际 PID（0x1FFF 表示节目没有 PCR）。</summary>
    public static bool HasPcr(int pcrPid) => pcrPid is >= 0 and < 0x1FFF;

    /// <summary>该 PID 上的包需要交给 <see cref="Observe"/>：PAT 或当前 PAT 列出的某个 PMT。</summary>
    public bool IsTablePid(int pid) => _tablePid[pid];

    /// <summary>交给跟踪器一个表 PID 上的 188 字节包（不含 M2TS 附加头）；当前生效的节目表因此变化时返回 true。</summary>
    public bool Observe(ReadOnlySpan<byte> packet)
    {
        var pid = ((packet[1] & 0x1F) << 8) | packet[2];
        if (!_tablePid[pid] || (packet[1] & 0x80) != 0 || !TsProgramFilterWriter.TryGetPayload(packet, out var payload))
            return false;
        if (!_assemblers.TryGetValue(pid, out var assembler))
            _assemblers[pid] = assembler = new TsPsiPacketAssembler();
        _currentPid = pid;
        _changed = false;
        assembler.Push(payload, (packet[1] & 0x40) != 0, _handler);
        return _changed;
    }

    /// <summary>开始一个不与上一段相连的区间：未完成的 section 不跨段拼接，已生效的表保留。</summary>
    public void ResetAssemblers()
    {
        _pat.ResetPending();
        foreach (var assembler in _assemblers.Values)
            assembler.Reset();
    }

    /// <summary>
    /// 确定源中 <paramref name="position"/> 处已生效的节目表：回到节目清单的初始状态，按顺序读取切点之前的源内容并只观察 PAT 与 PMT。
    /// 先读 <see cref="LocateInitialBytes"/>；没有同时见到有效 PAT 与 <paramref name="programNumber"/> 的有效 PMT
    /// （或 PAT 已不再列出该节目）时加倍重读，最多 <see cref="LocateMaximumBytes"/> 或到文件开头。
    /// 只使用切点之前的表；切点之后的表由写出遍历在其生效位置接管，不倒推到之前的包。
    /// 返回是否确认。确认节目已撤销，或 PAT 已改用新的 PMT PID 而新 PMT 尚未出现时，节目没有流定义。
    /// 回读到上限或文件开头仍未确认时，所选节目同样没有流定义：不用节目清单推定切点处的归属，只保留其 PMT PID
    /// （已见到的 PAT 为准，否则取自清单），之后出现在该 PID 上的有效 PMT（即使与此前见过的相同）从其生效位置接管。
    /// 读取会移动 <paramref name="source"/> 的位置。
    /// </summary>
    public async ValueTask<bool> LocateAsync(Stream source, TsPacketLayout layout, long position, int programNumber,
        CancellationToken cancellationToken)
    {
        var stride = layout.PacketSize;
        var available = Math.Max(0, (position - Math.Max(0, layout.PacketOffset)) / stride);
        var buffer = ArrayPool<byte>.Shared.Rent(stride * 4096);
        try
        {
            for (long window = LocateInitialBytes; ; window *= 2)
            {
                var count = Math.Min(window / stride, available);
                Reset();
                source.Position = position - count * stride;
                for (var remaining = count * stride; remaining > 0;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var length = (int)Math.Min(stride * 4096, remaining);
                    await source.ReadExactlyAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                    ObserveTables(buffer.AsSpan(0, length), layout);
                    remaining -= length;
                }
                if (_patConfirmed && (!Programs.ContainsKey(programNumber) || _confirmedPrograms.Contains(programNumber)))
                    return true;
                if (count == available || window >= LocateMaximumBytes)
                {
                    ForgetStreams(programNumber);
                    return false;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void ObserveTables(ReadOnlySpan<byte> packets, TsPacketLayout layout)
    {
        for (var offset = 0; offset < packets.Length; offset += layout.PacketSize)
        {
            var packet = layout.GetPacketBody(packets.Slice(offset, layout.PacketSize));
            if (packet[0] == TsPacket.SyncByte && _tablePid[((packet[1] & 0x1F) << 8) | packet[2]])
                Observe(packet);
        }
    }

    private void ForgetStreams(int programNumber)
    {
        if (!Programs.TryGetValue(programNumber, out var program))
            return;
        Programs[programNumber] = new TsCheckProgramSummary { ProgramNumber = programNumber, PmtPid = program.PmtPid };
        _confirmedPrograms.Remove(programNumber);
        _appliedPmts.Remove(programNumber);
    }

    private void Reset()
    {
        Array.Clear(_tablePid);
        _assemblers.Clear();
        _pat.Reset();
        _appliedPmts.Clear();
        _confirmedPrograms.Clear();
        _patConfirmed = false;
        Programs.Clear();
        Seed();
    }

    private void Seed()
    {
        TransportStreamId = _catalog.TransportStreamId;
        _tablePid[0] = true;
        foreach (var program in _catalog.Programs.Values)
        {
            _tablePid[program.PmtPid] = true;
            // 写入时按版本替换条目，不修改分析器交出的快照。中途起写需要片段前已知的流定义。
            Programs[program.ProgramNumber] = _seedStreams ? program :
                new TsCheckProgramSummary { ProgramNumber = program.ProgramNumber, PmtPid = program.PmtPid };
        }
    }

    private void Apply(ReadOnlySpan<byte> section)
    {
        var pid = _currentPid;
        if (pid == 0)
        {
            ObservePat(section);
            return;
        }
        if (section.Length < 16 || section[0] != 0x02)
            return;
        var programNumber = (section[3] << 8) | section[4];
        if (_appliedPmts.TryGetValue(programNumber, out var applied) && section.SequenceEqual(applied))
            return;
        if ((section[5] & 1) == 0 || section[6] != 0 || section[7] != 0 ||
            !TsPsiCrc.IsValid(section) || !ApplyPmt(pid, section))
            return;
        _appliedPmts[programNumber] = section.ToArray();
        _changed = true;
    }

    private void ObservePat(ReadOnlySpan<byte> section)
    {
        if (_pat.Observe(section) is not { } table)
            return;
        TransportStreamId = table.TransportStreamId;
        ApplyPat(table.Programs);
        _changed = true;
    }

    private void ApplyPat(IReadOnlyDictionary<int, int> listed)
    {
        _patConfirmed = true;
        foreach (var program in new List<TsCheckProgramSummary>(Programs.Values))
        {
            if (listed.TryGetValue(program.ProgramNumber, out var pmtPid) && pmtPid == program.PmtPid)
                continue;
            // 节目撤销或改用其他 PMT PID：旧 PMT 不再生效，改到新 PID 后须等新 PMT 出现才有流定义。
            Programs.Remove(program.ProgramNumber);
            _confirmedPrograms.Remove(program.ProgramNumber);
            _appliedPmts.Remove(program.ProgramNumber);
            ForgetTable(program.PmtPid);
        }
        foreach (var (programNumber, pmtPid) in listed)
        {
            if (Programs.ContainsKey(programNumber))
                continue;
            Programs[programNumber] = new TsCheckProgramSummary { ProgramNumber = programNumber, PmtPid = pmtPid };
            _tablePid[pmtPid] = true;
        }
    }

    private void ForgetTable(int pmtPid)
    {
        foreach (var program in Programs.Values)
            if (program.PmtPid == pmtPid)
                return;
        _tablePid[pmtPid] = false;
        _assemblers.Remove(pmtPid);
    }

    private bool ApplyPmt(int pid, ReadOnlySpan<byte> section)
    {
        var programNumber = (section[3] << 8) | section[4];
        if (!Programs.TryGetValue(programNumber, out var current) || current.PmtPid != pid)
            return false;
        var end = 3 + (((section[1] & 0x0F) << 8) | section[2]) - 4;
        var programInfoLength = ((section[10] & 0x0F) << 8) | section[11];
        if (12 + programInfoLength > end)
            return false;
        var program = new TsCheckProgramSummary
        {
            ProgramNumber = programNumber, PmtPid = pid, PcrPid = ((section[8] & 0x1F) << 8) | section[9],
            PmtVersion = (byte)((section[5] >> 1) & 0x1F), ProgramDescriptors = section.Slice(12, programInfoLength).ToArray()
        };
        for (var offset = 12 + programInfoLength; offset + 5 <= end;)
        {
            var elementaryPid = ((section[offset + 1] & 0x1F) << 8) | section[offset + 2];
            var infoLength = ((section[offset + 3] & 0x0F) << 8) | section[offset + 4];
            if (offset + 5 + infoLength > end)
                return false;
            program.StreamDefinitions[elementaryPid] = new TsStreamDefinition
            {
                StreamType = section[offset], Descriptors = section.Slice(offset + 5, infoLength).ToArray()
            };
            program.Streams[elementaryPid] = section[offset];
            offset += 5 + infoLength;
        }
        Programs[programNumber] = program;
        _confirmedPrograms.Add(programNumber);
        return true;
    }
}
