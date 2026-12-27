using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.Core.TransportStream.Processing;

/// <summary>
/// 把源包筛选为单个节目写入输出流：只路由该节目的基本流、PCR、PAT、PMT、SDT 与 TDT/TOT，
/// 源中的 PAT/PMT/SDT 在出现时替换为只含该节目的新 section，EIT 只保留该服务的 section。
/// 节目的流与 PCR 按源中当前生效的 PAT/PMT（<see cref="TsProgramTableTracker"/>）随换表调整：新版 PMT 生效后才路由新增的流，
/// 不再列出的流随即停止写出，输出 PMT 同步改为新版；PCR_PID 为 0x1FFF 时节目没有 PCR，不路由空包。
/// M2TS 新写的包借用当前源包的 4 字节附加头。输出先写入内部缓冲，按需整块写入流；流由调用方创建和释放。
/// </summary>
public sealed class TsProgramFilterWriter : IDisposable
{
    /// <summary>读取节目清单时的扫描范围：至少 20 MiB，最多 64 MiB，PID 稳定 8192 包后结束。</summary>
    public static readonly TsStreamAnalyzeOptions CatalogOptions = new()
    {
        InventoryOnly = true,
        IncludeServiceMetadata = true,
        MinimumBytes = TsStreamAnalyzeOptions.StandardProbeBytes,
        MaxBytes = 64L * 1024 * 1024,
        StablePacketCount = 8192,
        Features = TsStreamAnalyzeFeatures.None
    };

    public const int DefaultBufferBytes = TsPacket.Size * 1_024;

    private readonly Stream _stream;
    private readonly byte[] _buffer;
    private readonly int[] _psiContinuity = new int[8192];
    private readonly TsPsiPacketAssembler _eitAssembler = new();
    private readonly TsPacketLayout _layout;
    private readonly TsProgramTableTracker _tables;
    private readonly bool _ownsTables;
    private readonly bool[] _written = new bool[8192];
    private readonly TsCheckResult _catalog;
    private byte[] _sdt = [];
    private bool _routesEit = true;
    private TsCheckProgramSummary? _program;
    private int _pmtPid = -1;
    private byte _patVersion;
    private bool _awaitEitStart = true;
    private uint _arrivalHeader;
    private bool _initialTablesPending;
    private bool _disposed;

    private TsProgramFilterWriter(int serviceId, Stream stream, byte[] buffer, TsCheckResult catalog,
        TsProgramTableTracker tables, bool ownsTables)
    {
        ServiceId = serviceId;
        _stream = stream;
        _buffer = buffer;
        _catalog = catalog;
        _layout = catalog.PacketLayout;
        _tables = tables;
        _ownsTables = ownsTables;
        Array.Fill(_psiContinuity, -1);
    }

    public int ServiceId { get; }
    public HashSet<int> RoutedPids { get; } = [];
    public Dictionary<int, byte[]> StaticSections { get; } = [];

    /// <summary>当前生效的 PMT PID 与 PCR PID（0x1FFF 表示没有 PCR）。</summary>
    public int PmtPid => _pmtPid;
    public int PcrPid => _program?.PcrPid ?? -1;

    /// <summary>导出期间曾按节目表路由的基本流 PID。</summary>
    public HashSet<int> StreamPids { get; } = [];

    /// <summary>已写出（含仍在缓冲中）的 PID，按数值排序。</summary>
    public int[] GetWrittenPids()
    {
        var result = new List<int>();
        for (var pid = 0; pid < _written.Length; pid++)
            if (_written[pid])
                result.Add(pid);
        return [.. result];
    }
    public int BufferedLength { get; private set; }

    /// <summary>已写入输出流的字节数，不含仍在缓冲中的部分；<see cref="CompleteAsync"/> 之后即为输出总长度。</summary>
    public long BytesWritten { get; private set; }

    public long PacketsWritten { get; private set; }

    private int PrefixSize => _layout.PrefixSize;

    /// <summary>按节目清单读取源文件开头的 PAT/PMT/SDT；从 <paramref name="source"/> 的当前位置读起。</summary>
    public static async Task<TsCheckResult> ReadCatalogAsync(Stream source, string displayName,
        CancellationToken cancellationToken = default)
    {
        using var analyzer = new TsStreamAnalyzer();
        return await analyzer.AnalyzeAsync(source, displayName, null, cancellationToken, CatalogOptions).ConfigureAwait(false);
    }

    /// <summary>清单中有该节目且节目列出了基本流时才能按节目导出。</summary>
    public static bool IsExportable(TsCheckResult catalog, int programId) =>
        catalog.PacketCount > 0 && catalog.Programs.TryGetValue(programId, out var program) &&
        program.StreamDefinitions.Count > 0;

    /// <summary>
    /// 为 <paramref name="programId"/> 创建写入器。节目不在清单中或没有基本流时抛出
    /// <see cref="TsFilterErrorCode.MissingProgram"/>；节目表超出单个 section 时抛出相应的 <see cref="TsFilterException"/>。
    /// </summary>
    public static TsProgramFilterWriter Create(TsCheckResult catalog, int programId, Stream output,
        int bufferBytes = DefaultBufferBytes) => Create(catalog, programId, () => output, bufferBytes);

    /// <summary>先生成节目表，成功后才调用 <paramref name="openOutput"/> 创建输出，节目表无效时不会留下文件。</summary>
    public static TsProgramFilterWriter Create(TsCheckResult catalog, int programId, Func<Stream> openOutput,
        int bufferBytes = DefaultBufferBytes) =>
        Create(catalog, programId, openOutput, bufferBytes, new TsProgramTableTracker(catalog), ownsTables: true);

    /// <summary>
    /// <paramref name="ownsTables"/> 为 false 时跟踪器由同一输入的多个写出器共用（整文件批量导出），
    /// 不能用 <see cref="LocateTablesAsync"/> 按切点重新确定。
    /// </summary>
    internal static TsProgramFilterWriter Create(TsCheckResult catalog, int programId, Func<Stream> openOutput,
        int bufferBytes, TsProgramTableTracker tables, bool ownsTables)
    {
        catalog.PacketLayout.EnsureSupported();
        if (!catalog.Programs.ContainsKey(programId))
            throw new TsFilterException(TsFilterErrorCode.MissingProgram, programId);
        var program = tables.Programs[programId];
        var pmt = TsPsiSectionBuilder.BuildPmtSection(program, program.StreamDefinitions.Keys.ToHashSet());
        var pat = TsPsiSectionBuilder.BuildPatSection(catalog, new HashSet<int> { programId });
        catalog.Services.TryGetValue(programId, out var service);
        var sdt = TsPsiSectionBuilder.BuildSdtSection(catalog, service, programId);

        var output = openOutput();
        var writer = new TsProgramFilterWriter(programId, output, ArrayPool<byte>.Shared.Rent(bufferBytes), catalog, tables,
            ownsTables);
        writer._patVersion = (byte)((catalog.PatVersion + 1) & 0x1F);
        writer._sdt = sdt;
        if (program.StreamDefinitions.Count > 0)
            writer.Configure(program, pat, pmt);
        else
        {
            writer.SelectServiceInformation();
            writer.RouteServiceInformation();
        }
        return writer;
    }

    // 不按 DVB 分配 PID 的录像会把 SDT、EIT、TDT 的 PID 用于节目表和音视频，这时按节目表路由，不写也不改写相应的服务信息。
    // 跟踪器可能还没有读到节目的流，因此同时参考节目清单。
    private bool IsServiceInformation(int pid) =>
        TsStreamFilterService.IsServiceInformationPid(pid, _tables.Programs.Values) &&
        TsStreamFilterService.IsServiceInformationPid(pid, _catalog.Programs.Values);

    private void SelectServiceInformation()
    {
        _routesEit = IsServiceInformation(0x0012);
        if (IsServiceInformation(0x0011))
            StaticSections[0x0011] = _sdt;
        else
            StaticSections.Remove(0x0011);
    }

    private void RouteServiceInformation()
    {
        if (IsServiceInformation(0x0011))
            RoutedPids.Add(0x0011);
        if (IsServiceInformation(0x0014))
            RoutedPids.Add(0x0014); // TDT/TOT 是全局时间表，不携带其他 service 项。
    }

    /// <summary>该 PID 上是 EIT，按服务重组后写出。</summary>
    internal bool IsEitPid(int pid) => pid == 0x0012 && _routesEit;

    /// <summary>按节目当前生效的 PMT 设置路由与输出表；<paramref name="pat"/> 为 null 时只在 PMT PID 改变时重建 PAT。</summary>
    private void Configure(TsCheckProgramSummary program, byte[]? pat, byte[] pmt)
    {
        _program = program;
        SelectServiceInformation();
        if (program.PmtPid != _pmtPid)
        {
            if (_pmtPid >= 0)
                StaticSections.Remove(_pmtPid);
            _pmtPid = program.PmtPid;
            pat ??= TsPsiSectionBuilder.BuildPat(_tables.TransportStreamId, _patVersion = (byte)((_patVersion + 1) & 0x1F),
                [new TsPsiSectionBuilder.PatProgram(ServiceId, _pmtPid)]);
        }
        if (pat is not null)
            StaticSections[0] = pat;
        StaticSections[_pmtPid] = pmt;

        RoutedPids.Clear();
        RoutedPids.UnionWith(program.StreamDefinitions.Keys);
        StreamPids.UnionWith(program.StreamDefinitions.Keys);
        if (TsProgramTableTracker.HasPcr(program.PcrPid))
            RoutedPids.Add(program.PcrPid);
        RoutedPids.Add(0);
        RoutedPids.Add(_pmtPid);
        RouteServiceInformation();
    }

    /// <summary>
    /// 在输出开头写入新 PAT、PMT 与 SDT。表推迟到第一个源包前写出：此前 <see cref="LocateTablesAsync"/> 确定的切点处节目表
    /// 直接用于开头的表；M2TS 借用该源包的到达头，避免在开头注入零时间戳。TS 输出没有任何源包时在完成时写出。
    /// </summary>
    public void WriteInitialTables() => _initialTablesPending = true;

    private void WriteTables()
    {
        foreach (var (pid, section) in StaticSections)
            WriteSection(pid, section);
    }

    /// <summary>
    /// 开始一个不与上一段相连的区间；未完成的 EIT、PAT 与 PMT section 不跨段拼接。
    /// 区间的第一个包之前还应调用 <see cref="LocateTablesAsync"/>，按切点处生效的节目表设置路由。
    /// </summary>
    public void BeginSegment()
    {
        _eitAssembler.Reset();
        _awaitEitStart = true;
        _tables.ResetAssemblers();
    }

    /// <summary>
    /// 不连续区间写出第一个包之前调用：按源中 <paramref name="position"/> 处已生效的 PAT/PMT
    /// （<see cref="TsProgramTableTracker.LocateAsync"/>）设置路由，输出表随即与之同步；开头的节目表尚未写出时直接按此生成。
    /// 上一段结尾或节目清单中的归属都不沿用到切点：切点处节目已撤销、改用的新 PMT 尚未生效或某条流已归其他节目时，
    /// 这些包不写出，直到之后的有效表接管；回读范围内无法确认归属时同样暂不写出节目的音视频，之后的有效 PMT 生效时
    /// 先写出对应的 PAT 与 PMT，再写出依赖它的包。读取会移动 <paramref name="source"/> 的位置，可由 <paramref name="cancellationToken"/> 取消。
    /// </summary>
    public async ValueTask LocateTablesAsync(Stream source, long position, CancellationToken cancellationToken)
    {
        if (!_ownsTables)
            throw new InvalidOperationException("共用的节目表跟踪器不能按切点重新确定。");
        await _tables.LocateAsync(source, _layout, position, ServiceId, cancellationToken).ConfigureAwait(false);
        UpdateTables();
    }

    /// <summary>记录当前源包的到达头；有待写的初始节目表时随即写出。</summary>
    public void SetSourcePacket(ReadOnlySpan<byte> packet)
    {
        if (_layout.IsM2ts)
            _arrivalHeader = BinaryPrimitives.ReadUInt32BigEndian(packet[..PrefixSize]);
        if (_initialTablesPending)
        {
            _initialTablesPending = false;
            WriteTables();
        }
    }

    /// <summary>
    /// 按节目筛选一个源包（含 M2TS 附加头）；包长或同步字节不符时抛出 <see cref="TsFilterErrorCode.SyncLost"/>。
    /// 返回该包是否原样写出（节目的音视频、PCR 等）；被替换的节目表、按服务重组的 EIT 与未路由的包返回 false。
    /// </summary>
    public bool WriteFilteredPacket(ReadOnlySpan<byte> packet, long fileOffset)
    {
        if (packet.Length != _layout.PacketSize)
            throw new TsFilterException(TsFilterErrorCode.SyncLost, fileOffset);
        SetSourcePacket(packet);
        packet = _layout.GetPacketBody(packet);
        if (packet.Length != TsPacket.Size || packet[0] != TsPacket.SyncByte)
            throw new TsFilterException(TsFilterErrorCode.SyncLost, fileOffset);
        var pid = ((packet[1] & 0x1F) << 8) | packet[2];
        var changed = _tables.IsTablePid(pid) && _tables.Observe(packet);
        if (changed && UpdateTables())
            return false;
        if (!IsEitPid(pid) && !RoutedPids.Contains(pid))
            return false;
        WriteRoutedPacket(packet, pid);
        return !IsEitPid(pid) && !StaticSections.ContainsKey(pid);
    }

    // 表更新与路由切换在同一源包上完成，后续媒体包总能看到对应的输出表。
    internal bool UpdateTables()
    {
        _tables.Programs.TryGetValue(ServiceId, out var current);
        if (current?.StreamDefinitions.Count == 0)
            current = null;
        if (ReferenceEquals(current, _program))
            return false;
        if (current is null)
        {
            _program = null;
            StaticSections.Remove(_pmtPid);
            _pmtPid = -1;
            _eitAssembler.Reset();
            _awaitEitStart = true;
            RoutedPids.Clear();
            _patVersion = (byte)((_patVersion + 1) & 0x1F);
            StaticSections[0] = TsPsiSectionBuilder.BuildPat(_tables.TransportStreamId, _patVersion, []);
            // 开头的表尚未写出时只更新内容，由第一个源包前的初始表写出。
            if (!_initialTablesPending)
                WriteSection(0, StaticSections[0]);
        }
        else
        {
            var publishPat = current.PmtPid != _pmtPid;
            Configure(current, null, TsPsiSectionBuilder.BuildPmtSection(current, current.StreamDefinitions.Keys.ToHashSet()));
            if (!_initialTablesPending)
            {
                if (publishPat)
                    WriteSection(0, StaticSections[0]);
                WriteSection(_pmtPid, StaticSections[_pmtPid]);
            }
        }
        return true;
    }

    internal void WriteRoutedPacket(ReadOnlySpan<byte> packet, int pid)
    {
        var payloadStart = (packet[1] & 0x40) != 0;
        if (IsEitPid(pid))
        {
            if (_program is null)
                return;
            if (_awaitEitStart && !payloadStart)
                return;
            if (TryGetPayload(packet, out var payload))
            {
                _awaitEitStart = false;
                _eitAssembler.Push(payload, payloadStart, section =>
                {
                    if (section.Length >= 18 && TsPsiSectionBuilder.HasValidCrc(section) &&
                        (section[0] == 0x4E || section[0] is >= 0x50 and <= 0x5F) &&
                        ((section[8] << 8) | section[9]) == _tables.TransportStreamId &&
                        ((section[3] << 8) | section[4]) == ServiceId)
                        WriteSection(0x0012, section);
                });
            }
            return;
        }
        if (StaticSections.TryGetValue(pid, out var table))
        {
            if (payloadStart)
                WriteSection(pid, table);
        }
        else
            WritePacket(packet);
    }

    /// <summary>原样写入一个 188 字节包，M2TS 加上当前到达头。</summary>
    public void WritePacket(ReadOnlySpan<byte> packet)
    {
        _written[((packet[1] & 0x1F) << 8) | packet[2]] = true;
        EnsureSpace(_layout.PacketSize);
        WriteArrivalHeader();
        packet.CopyTo(_buffer.AsSpan(BufferedLength + PrefixSize));
        BufferedLength += _layout.PacketSize;
        PacketsWritten++;
    }

    /// <summary>把一个完整 section 打包写出，连续计数器按 PID 在本输出内递增。</summary>
    public void WriteSection(int pid, ReadOnlySpan<byte> section)
    {
        var sectionOffset = 0;
        var firstPacket = true;
        _written[pid] = true;
        if (_psiContinuity[pid] < 0)
            _psiContinuity[pid] = 0;
        while (sectionOffset < section.Length)
        {
            EnsureSpace(_layout.PacketSize);
            WriteArrivalHeader();
            var packet = _layout.GetPacketBody(_buffer.AsSpan(), BufferedLength);
            packet.Fill(0xFF);
            packet[0] = TsPacket.SyncByte;
            packet[1] = (byte)((firstPacket ? 0x40 : 0) | ((pid >> 8) & 0x1F));
            packet[2] = (byte)pid;
            packet[3] = (byte)(0x10 | _psiContinuity[pid]);
            _psiContinuity[pid] = (_psiContinuity[pid] + 1) & 0x0F;
            var payloadOffset = 4;
            if (firstPacket)
                packet[payloadOffset++] = 0;
            var copyLength = Math.Min(TsPacket.Size - payloadOffset, section.Length - sectionOffset);
            section.Slice(sectionOffset, copyLength).CopyTo(packet[payloadOffset..]);
            sectionOffset += copyLength;
            BufferedLength += _layout.PacketSize;
            PacketsWritten++;
            firstPacket = false;
        }
    }

    /// <summary>取包的载荷；无载荷或适配字段占满时返回 false。</summary>
    public static bool TryGetPayload(ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        var adaptationControl = (packet[3] >> 4) & 0x03;
        if ((adaptationControl & 0x01) == 0)
            return false;
        var offset = 4;
        if ((adaptationControl & 0x02) != 0)
            offset += packet[4] + 1;
        if (offset >= TsPacket.Size)
            return false;
        payload = packet[offset..];
        return true;
    }

    private void WriteArrivalHeader()
    {
        if (_layout.IsM2ts)
            BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(BufferedLength, PrefixSize), _arrivalHeader);
    }

    private void EnsureSpace(int length)
    {
        if (BufferedLength + length > _buffer.Length)
            FlushSynchronously();
    }

    /// <summary>把缓冲中的包写入输出流；包装输出流的一方要按片段区分数据时，在片段之间调用。</summary>
    public void Flush() => FlushSynchronously();

    private void FlushSynchronously()
    {
        if (BufferedLength == 0)
            return;
        // 一个源包可能同时路由到多个输出。缓冲区满时同步写入可避免 Span 跨 await，
        // 同时仍以整块落盘，不会退化为逐包系统调用。
        _stream.Write(_buffer, 0, BufferedLength);
        BytesWritten += BufferedLength;
        BufferedLength = 0;
    }

    /// <summary>缓冲接近写满时写入输出流。</summary>
    public async ValueTask FlushIfNeededAsync(CancellationToken cancellationToken)
    {
        if (BufferedLength < _buffer.Length - _layout.PacketSize * 32)
            return;
        await FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        if (BufferedLength == 0)
            return;
        await _stream.WriteAsync(_buffer.AsMemory(0, BufferedLength), cancellationToken).ConfigureAwait(false);
        BytesWritten += BufferedLength;
        BufferedLength = 0;
    }

    /// <summary>写出全部缓冲并刷新输出流。</summary>
    public async ValueTask CompleteAsync(CancellationToken cancellationToken)
    {
        if (_initialTablesPending && !_layout.IsM2ts)
        {
            _initialTablesPending = false;
            WriteTables();
        }
        await FlushAsync(cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>归还缓冲；不释放输出流。</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ArrayPool<byte>.Shared.Return(_buffer);
    }
}

/// <summary>从 TS 包载荷拼出完整 PSI section；遇到 pointer_field 时开始新 section，长度异常时丢弃。</summary>
public sealed class TsPsiPacketAssembler
{
    private readonly byte[] _buffer = new byte[4096];
    private int _length;
    private int _expectedLength;

    public void Push(ReadOnlySpan<byte> payload, bool payloadStart, Action<ReadOnlySpan<byte>> handler)
    {
        if (payloadStart)
        {
            if (payload.IsEmpty)
                return;
            var pointer = payload[0];
            payload = payload[1..];
            if (pointer > payload.Length)
            {
                Reset();
                return;
            }
            if (_length > 0 && pointer > 0)
                Append(payload[..pointer], handler);
            payload = payload[pointer..];
            Reset();
        }
        Append(payload, handler);
    }

    private void Append(ReadOnlySpan<byte> data, Action<ReadOnlySpan<byte>> handler)
    {
        while (!data.IsEmpty)
        {
            if (_length == 0 && data[0] == 0xFF)
                return;
            var need = _expectedLength > 0 ? _expectedLength - _length : 3 - _length;
            var take = Math.Min(Math.Max(1, need), data.Length);
            if (_length + take > _buffer.Length)
            {
                Reset();
                return;
            }
            data[..take].CopyTo(_buffer.AsSpan(_length));
            _length += take;
            data = data[take..];
            if (_length >= 3 && _expectedLength == 0)
            {
                _expectedLength = 3 + ((_buffer[1] & 0x0F) << 8) + _buffer[2];
                if (_expectedLength is < 8 or > 4096)
                {
                    Reset();
                    return;
                }
            }
            if (_expectedLength > 0 && _length == _expectedLength)
            {
                handler(_buffer.AsSpan(0, _length));
                Reset();
            }
        }
    }

    public void Reset()
    {
        _length = 0;
        _expectedLength = 0;
    }
}
