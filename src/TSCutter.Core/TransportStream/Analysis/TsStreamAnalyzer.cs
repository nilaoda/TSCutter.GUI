using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.Core.TransportStream.Analysis;

public sealed partial class TsStreamAnalyzer : IDisposable
{
    public const int PacketSize = 188;
    /// <summary>文件扫描时每次读取的字节数，也适合作为文件流的缓冲大小。</summary>
    public const int ReadBufferSize = PacketSize * 32_768;
    // 仅拼接跨块残余；两倍探测窗口保证失步后仍有空间追加新数据并恢复同步。
    private const int SessionCarryCapacity = TsPacketLayout.SyncProbeOverlapBytes * 2;
    private const int MaxStoredEvents = 20_000;
    private const int MaxMpegAudioProbeBytes = 64 * 1024;
    private const double PcrGapThresholdSeconds = 0.5;
    private const double TimestampJumpThresholdSeconds = 10;
    private const long AvDriftThreshold90k = 45_000;
    private const int AvSyncWindowSize = 5;
    private const int AvSyncConfirmationSamples = 4;
    private const int MaxTimelineBuckets = 4_096;
    private const double InitialTimelineBucketSeconds = 1;
    private const long MaximumBitratePcrInterval90k = 90_000;
    private const long MinimumBitrateClockSpan90k = 45_000;

    private readonly Dictionary<int, PidState> _pidStates = [];
    // PID 固定为 13 位；逐包查表避免反复计算字典哈希，字典仍用于遍历已出现的 PID。
    private readonly PidState?[] _pidStateLookup = new PidState?[0x2000];
    private readonly Dictionary<int, TsPsiSectionAssembler> _psiAssemblers = [];
    private readonly TsPatAssembly _pat = new();
    private readonly Dictionary<int, HashSet<int>> _pmtPidPrograms = [];
    private readonly Dictionary<int, int> _streamPidPrograms = [];
    private readonly Dictionary<int, int> _pcrPidPrograms = [];
    private readonly Dictionary<int, ProgramClockState> _programClocks = [];
    private readonly Dictionary<(TsCheckSeverity Severity, TsCheckEventType Type, int Pid), TsCheckEvent>
        _lastMergeableEvents = [];
    private TsCheckResult _result = null!;
    private IProgress<TsCheckProgress>? _progress;
    private Stopwatch _stopwatch = null!;
    private long _lastProgressTicks;
    private long _packetIndex;
    private long _syncOffset = -1;
    private TsPacketLayout _packetLayout = TsPacketLayout.FromPacketOffset(PacketSize, 0);
    private int PacketStride => _packetLayout.PacketSize;
    private long _pendingSyncLossOffset = -1;
    private long _pendingSyncLossBytes;
    private long _lastKnownClock90k = long.MinValue;
    private long _lastKnownPcr90k = long.MinValue;
    private long _lastGlobalTransportDamagePacket = -1;
    private long _timelineOrigin90k = long.MinValue;
    private int _errorCount;
    private int _warningCount;
    private int _globalErrorCount;
    private int _globalWarningCount;
    private TsCheckEvent? _pendingProgressEvent;
    private TsStreamAnalyzeOptions _options = new();
    private long _lastCatalogChangePacket;
    private bool _stopRequested;
    private bool _sdtSeen;
    private int _timelineReferencePcrPid = -1;
    private bool _timelineStarted;
    private readonly TsTimelineClock _timelineClock = new();
    private int _timelineMediaPid = -1;
    private int _timelineProgramNumber = -1;
    private double _timelineLastDisplaySeconds;
    private double _timelineSecondsPerPacket;
    private double _timelineBucketStartSeconds;
    private double _timelineBucketDurationSeconds = InitialTimelineBucketSeconds;
    private double _timelineBucketPacketCount;
    private long _timelineIntervalPacketCount;
    private long _timelineIntervalAvPayloadBytes;
    private double _timelineBucketAvPayloadBytes;
    private int _timelineSegment;
    private int _timelineCompactionThreshold = MaxTimelineBuckets;
    private int _bitrateReferencePcrPid = -1;
    private long _bitrateSegmentStart90k = long.MinValue;
    private long _bitrateSegmentStartPacket;
    private long _bitrateLastPcr90k = long.MinValue;
    private long _bitrateLastPcrPacket;
    private long _bitrateBestClockSpan90k;
    private long _bitrateBestPacketSpan;
    // 增量检测会话状态：只保留跨块残余与检测状态，不缓存整段输出。
    private byte[] _sessionScratch = [];
    private int _sessionScratchCapacity;
    private int _sessionScratchLength;
    private long _sessionScratchStartOffset;
    private long _sessionTotalBytes;
    private bool _sessionActive;

    private bool NeedsClockProcessing => HasFeature(
        TsStreamAnalyzeFeatures.TimestampValidation |
        TsStreamAnalyzeFeatures.AvSyncValidation |
        TsStreamAnalyzeFeatures.DetailedEvents |
        TsStreamAnalyzeFeatures.Timeline);

    private bool NeedsPcrProcessing => NeedsClockProcessing || HasFeature(TsStreamAnalyzeFeatures.Bitrate);

    private bool NeedsPesTimestampProcessing => HasFeature(
        TsStreamAnalyzeFeatures.TimestampValidation |
        TsStreamAnalyzeFeatures.AvSyncValidation);

    private bool NeedsPesProcessing => NeedsPesTimestampProcessing ||
                                       HasFeature(TsStreamAnalyzeFeatures.PesSizeValidation | TsStreamAnalyzeFeatures.Timeline);

    /// <summary>
    /// 从流的当前位置顺序扫描到结尾或 <see cref="TsStreamAnalyzeOptions.MaxBytes"/>。
    /// 可定位流以 <see cref="Stream.Length"/> 作为文件大小；取消时返回标记为未完成的结果，不抛出异常。
    /// </summary>
    /// <param name="displayName">写入结果的文件名或显示名称，不会用来打开文件。</param>
    public async Task<TsCheckResult> AnalyzeAsync(
        Stream stream,
        string displayName,
        IProgress<TsCheckProgress>? progress = null,
        CancellationToken cancellationToken = default,
        TsStreamAnalyzeOptions? options = null)
    {
        BeginSession(displayName, options, progress);
        byte[]? buffer = null;
        try
        {
            _result.FileSize = stream.CanSeek ? stream.Length : 0;
            var readBufferSize = _options.InventoryOnly ? PacketSize * 8_192 : ReadBufferSize;
            // 使用池化大缓冲区减少系统调用和大对象堆分配；跨块残余由会话缓冲区统一保留。
            buffer = ArrayPool<byte>.Shared.Rent(readBufferSize);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(buffer.AsMemory(0, readBufferSize), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    break;

                AppendOutput(buffer.AsSpan(0, read), cancellationToken);
                if (_stopRequested || _result.BytesScanned >= _options.MaxBytes)
                    break;
                if (_options.StopWhen?.Invoke(_result) == true)
                {
                    _stopRequested = true;
                    break;
                }
            }

            var result = CompleteSession(cancellationToken);
            ReportProgress(null, force: true);
            return result;
        }
        catch (OperationCanceledException)
        {
            var result = AbortSession();
            ReportProgress(null, force: true);
            return result;
        }
        finally
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
            // 未预期异常（如磁盘 IO 失败）也必须释放会话缓冲，保持实例可安全复用。
            ReleaseSessionBuffer();
        }
    }

    /// <summary>
    /// 初始化一次增量检测会话。会话从空输出开始，不读取磁盘上的文件；
    /// FileSize 由每次 Complete/Abort 时的实际累计写入字节数给出。
    /// </summary>
    public void BeginSession(string displayName, TsStreamAnalyzeOptions? options = null,
        IProgress<TsCheckProgress>? progress = null)
    {
        if (_sessionActive)
            throw new InvalidOperationException("An incremental check session is already active on this analyzer.");
        Reset(displayName, progress, options);
        _packetLayout = TsPacketLayout.FromPacketOffset(PacketSize, 0);
        _sessionScratchCapacity = SessionCarryCapacity;
        _sessionScratch = ArrayPool<byte>.Shared.Rent(_sessionScratchCapacity);
        _sessionScratchLength = 0;
        _sessionScratchStartOffset = 0;
        _sessionTotalBytes = 0;
        _sessionActive = true;
    }

    /// <summary>
    /// 按顺序追加一块输出字节。支持任意大小的输入块；跨块的 TS 包、M2TS 前缀、
    /// PSI 与 PES 由会话缓冲区拼接，失步恢复与文件扫描共用同一套逻辑。
    /// </summary>
    public void AppendOutput(ReadOnlySpan<byte> data, CancellationToken cancellationToken = default)
    {
        if (!_sessionActive)
            throw new InvalidOperationException("The incremental check session is not active.");
        cancellationToken.ThrowIfCancellationRequested();
        _sessionTotalBytes += data.Length;
        if (_stopRequested)
            return;
        while (!data.IsEmpty && !_stopRequested)
        {
            if (_sessionScratchLength == 0)
            {
                // 直接分析调用方的数据，只留下不足一个包或失步探测窗口的尾部。
                var consumed = ProcessBuffer(data, _sessionScratchStartOffset, cancellationToken);
                _sessionScratchStartOffset += consumed;
                if (_stopRequested)
                    break;
                data = data[consumed..];
                data.CopyTo(_sessionScratch);
                _sessionScratchLength = data.Length;
                break;
            }

            // 已同步时只补齐当前一个包，随后的大块立即恢复直接分析。
            // 无法确认同步点时才拼接完整探测窗口，绝不缓存整块输出。
            var targetLength = _syncOffset >= 0 && _sessionScratchLength < PacketStride &&
                               (_sessionScratchLength <= _packetLayout.PrefixSize ||
                                _sessionScratch[_packetLayout.PrefixSize] == 0x47)
                ? PacketStride : _sessionScratchCapacity;
            var take = Math.Min(data.Length, targetLength - _sessionScratchLength);
            data[..take].CopyTo(_sessionScratch.AsSpan(_sessionScratchLength));
            _sessionScratchLength += take;
            data = data[take..];
            var consumedCarry = ProcessBuffer(_sessionScratch.AsSpan(0, _sessionScratchLength),
                _sessionScratchStartOffset, cancellationToken);
            _sessionScratchLength -= consumedCarry;
            _sessionScratchStartOffset += consumedCarry;
            if (consumedCarry > 0 && _sessionScratchLength > 0)
                _sessionScratch.AsSpan(consumedCarry, _sessionScratchLength).CopyTo(_sessionScratch);
            if (consumedCarry == 0 && take == 0)
                throw new InvalidOperationException("The incremental check session cannot make progress with the buffered data.");
        }
        _result.BytesScanned = _syncOffset < 0
            ? _sessionTotalBytes
            : Math.Min(_sessionTotalBytes, _syncOffset + _packetIndex * PacketStride);
        ReportProgress(null, force: false);
    }

    /// <summary>
    /// 正常结束会话：执行文件尾残余与最终结构检查，返回检测结果。
    /// FileSize、BytesScanned 等最终字段按本次会话实际收到的字节数计算。
    /// </summary>
    public TsCheckResult CompleteSession(CancellationToken cancellationToken = default)
    {
        if (!_sessionActive)
            throw new InvalidOperationException("The incremental check session is not active.");
        cancellationToken.ThrowIfCancellationRequested();
        if (_sessionScratchLength > 0 && !_stopRequested)
        {
            var consumedTail = ProcessBuffer(_sessionScratch.AsSpan(0, _sessionScratchLength),
                _sessionScratchStartOffset, cancellationToken, isFinal: true);
            _sessionScratchStartOffset += consumedTail;
            _sessionScratchLength -= consumedTail;
        }
        if (_options.InventoryOnly && _syncOffset < 0)
            throw TsPacketLayoutErrors.Create(TsPacketLayoutSupport.NoSync, 0);
        if (_result.FileSize == 0)
            _result.FileSize = _sessionTotalBytes;
        if (!_options.InventoryOnly && _syncOffset < 0)
        {
            AddEvent(TsCheckSeverity.Error, TsCheckEventType.SyncLoss, -1, 0, 0,
                TsCheckMessageCode.NoSync, [], null, false);
        }
        else if (!_options.InventoryOnly && _pendingSyncLossOffset >= 0)
        {
            AddEvent(TsCheckSeverity.Error, TsCheckEventType.SyncLoss, -1, _packetIndex,
                _pendingSyncLossOffset, TsCheckMessageCode.SyncLostAtEnd,
                [_pendingSyncLossBytes + _sessionScratchLength], GetEstimatedTime(), true);
        }
        else if (!_options.InventoryOnly && _sessionScratchLength > 0 && !_stopRequested)
        {
            AddEvent(TsCheckSeverity.Warning, TsCheckEventType.TrailingBytes, -1, _packetIndex,
                _sessionTotalBytes - _sessionScratchLength, TsCheckMessageCode.TrailingBytes,
                [_sessionScratchLength], GetEstimatedTime(), true);
        }

        FinishSegmentReset(confirmed: false);
        if (!_options.InventoryOnly)
            ValidateCompletedScan(_sessionTotalBytes);
        CompleteResult(_stopRequested ? _result.BytesScanned : Math.Min(_sessionTotalBytes, _options.MaxBytes), false);
        ReleaseSessionBuffer();
        return _result;
    }

    /// <summary>
    /// 中止会话：结果标记为已取消（Incomplete），不会把不完整数据判成检测通过。
    /// </summary>
    public TsCheckResult AbortSession()
    {
        if (!_sessionActive)
            return _result;
        if (_result.FileSize == 0)
            _result.FileSize = _sessionTotalBytes;
        FinishSegmentReset(confirmed: false);
        CompleteResult(_result.BytesScanned, cancelled: true);
        ReleaseSessionBuffer();
        return _result;
    }

    public void Dispose()
    {
        ReleaseSessionBuffer();
    }

    private void ReleaseSessionBuffer()
    {
        if (_sessionScratch.Length == 0)
            return;
        ArrayPool<byte>.Shared.Return(_sessionScratch);
        _sessionScratch = [];
        _sessionScratchCapacity = 0;
        _sessionActive = false;
    }

    private void Reset(string displayName, IProgress<TsCheckProgress>? progress, TsStreamAnalyzeOptions? options)
    {
        _segmentReset = null;
        _pidStates.Clear();
        Array.Clear(_pidStateLookup);
        _psiAssemblers.Clear();
        _pat.Reset();
        _pmtPidPrograms.Clear();
        _streamPidPrograms.Clear();
        _pcrPidPrograms.Clear();
        _programClocks.Clear();
        _lastMergeableEvents.Clear();
        // FileSize 由调用方补充：文件扫描读取磁盘长度，增量会话在收尾时按累计写入字节数给出。
        _result = new TsCheckResult
        {
            FilePath = displayName,
            FileSize = 0
        };
        _progress = progress;
        _stopwatch = Stopwatch.StartNew();
        _lastProgressTicks = 0;
        _packetIndex = 0;
        _syncOffset = -1;
        _pendingSyncLossOffset = -1;
        _pendingSyncLossBytes = 0;
        _lastKnownClock90k = long.MinValue;
        _lastKnownPcr90k = long.MinValue;
        _lastGlobalTransportDamagePacket = -1;
        _timelineOrigin90k = long.MinValue;
        _errorCount = 0;
        _warningCount = 0;
        _globalErrorCount = 0;
        _globalWarningCount = 0;
        _pendingProgressEvent = null;
        _options = options ?? new TsStreamAnalyzeOptions();
        const TsStreamAnalyzeFeatures segmentFeatures = TsStreamAnalyzeFeatures.ContinuityValidation |
            TsStreamAnalyzeFeatures.TimestampValidation | TsStreamAnalyzeFeatures.PesSizeValidation |
            TsStreamAnalyzeFeatures.Timeline;
        _detectSegmentResets = !_options.InventoryOnly && (_options.Features & segmentFeatures) == segmentFeatures;
        _lastCatalogChangePacket = 0;
        _stopRequested = false;
        _sdtSeen = false;
        _timelineReferencePcrPid = -1;
        _timelineStarted = false;
        _timelineClock.Reset();
        _timelineMediaPid = _timelineProgramNumber = -1;
        _timelineLastDisplaySeconds = 0;
        _timelineSecondsPerPacket = 0;
        _timelineBucketStartSeconds = 0;
        _timelineBucketDurationSeconds = InitialTimelineBucketSeconds;
        _timelineBucketPacketCount = 0;
        _timelineIntervalPacketCount = 0;
        _timelineIntervalAvPayloadBytes = 0;
        _timelineBucketAvPayloadBytes = 0;
        _timelineSegment = 0;
        _timelineCompactionThreshold = MaxTimelineBuckets;
        _bitrateReferencePcrPid = -1;
        _bitrateSegmentStart90k = long.MinValue;
        _bitrateSegmentStartPacket = 0;
        _bitrateLastPcr90k = long.MinValue;
        _bitrateLastPcrPacket = 0;
        _bitrateBestClockSpan90k = 0;
        _bitrateBestPacketSpan = 0;
        _psiAssemblers[0] = new TsPsiSectionAssembler();
        if (_options.IncludeServiceMetadata)
            _psiAssemblers[0x0011] = new TsPsiSectionAssembler();
        if (HasFeature(TsStreamAnalyzeFeatures.BroadcastClock))
            _psiAssemblers[TsDvbTimeTableParser.Pid] = new TsPsiSectionAssembler();
    }

    private int ProcessBuffer(ReadOnlySpan<byte> data, long absoluteOffset, CancellationToken cancellationToken, bool isFinal = false)
    {
        var position = 0;
        if (_syncOffset < 0)
        {
            var found = TsPacketLayout.FindLayout(data, validateHeaders: false, requireCompleteProbe: !isFinal);
            if (found.PacketSize == 0 && isFinal)
                found = TsPacketLayout.FindShortLayout(data);
            if (found.PacketSize == 0)
                return Math.Max(0, data.Length - TsPacketLayout.SyncProbeOverlapBytes);
            var layout = new TsPacketLayout(found.PacketSize, absoluteOffset + found.SyncOffset);
            layout.EnsureSupported();
            _packetLayout = layout;
            position = found.SyncOffset - _packetLayout.PrefixSize;
            if (position < 0) position += PacketStride;
            _syncOffset = absoluteOffset + position;
            _result.SyncOffset = _syncOffset;
            _result.PacketSize = PacketStride;
        }

        var packetCounter = 0;
        while (position + PacketStride <= data.Length)
        {
            if ((packetCounter++ & 0x3FFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 复用扫描批次检查候选超时，普通 TS 包不增加独立的计时检查。
                if (_segmentReset is { } pending &&
                    (_packetIndex - pending.StartPacket > SegmentResetPacketLimit ||
                     _lastKnownPcr90k - pending.Pcr90k > SegmentResetClockLimit90k))
                    FinishSegmentReset(confirmed: false);
            }

            if (data[position + _packetLayout.PrefixSize] != 0x47)
            {
                // TS 失步后无法确认各 PID 当前 PES 中间丢了多少数据，先放弃半成品，避免恢复后重复报长度错误。
                DiscardPendingPes();
                // 中途失步时在当前缓冲区内重新寻找连续同步点，恢复后继续保持单遍扫描。
                var resync = _packetLayout.FindPacketSync(data[position..], requireCompleteProbe: !isFinal);
                if (resync < 0)
                {
                    // 保留足够的同步窗口给下一次读取拼接，其余损坏字节可立即丢弃，防止残余缓冲无限增长。
                    var overlap = isFinal ? PacketStride * 4 : TsPacketLayout.SyncProbeOverlapBytes;
                    var discard = Math.Max(0, data.Length - position - overlap);
                    if (discard > 0)
                    {
                        if (_pendingSyncLossOffset < 0)
                            _pendingSyncLossOffset = absoluteOffset + position;
                        _pendingSyncLossBytes += discard;
                        position += discard;
                    }
                    break;
                }

                AddEvent(TsCheckSeverity.Error, TsCheckEventType.SyncLoss, -1, _packetIndex,
                    _pendingSyncLossOffset >= 0 ? _pendingSyncLossOffset : absoluteOffset + position,
                    TsCheckMessageCode.SyncRecovered, [_pendingSyncLossBytes + resync],
                    GetEstimatedTime(), true);
                _pendingSyncLossOffset = -1;
                _pendingSyncLossBytes = 0;
                position += resync;
                continue;
            }

            ProcessPacket(_packetLayout.GetPacketBody(data, position), absoluteOffset + position);
            position += PacketStride;
            _packetIndex++;
            if (_options.InventoryOnly && HasCompleteCatalog() &&
                _packetIndex - _lastCatalogChangePacket >= _options.StablePacketCount &&
                _packetIndex * PacketStride >= _options.MinimumBytes)
            {
                _stopRequested = true;
                break;
            }
        }

        return position;
    }

    private void ProcessPacket(ReadOnlySpan<byte> packet, long fileOffset)
    {
        var info = TsPacketParser.Parse(packet);
        var transportError = info.TransportError;
        var payloadStart = info.PayloadStart;
        var pid = info.Pid;
        var continuityCounter = info.ContinuityCounter;
        var hasPayloadFlag = (info.AdaptationControl & 0x01) != 0;

        var state = GetPidState(pid);
        // 分片必须从完整 PSI/PES 起点开始，只在起点核对候选，不逐包检查已确认的负载。
        if (payloadStart && (_segmentReset is not null || pid == 0))
            ObserveSegmentReset(packet, info, state, fileOffset);
        state.Summary.PacketCount++;
        if (_timelineStarted)
        {
            state.TimelineIntervalPacketCount++;
            _timelineIntervalPacketCount++;
            // 按实际负载长度累计，适配字段和仅填充的包不会增加音视频码率。
            if (hasPayloadFlag && state.TimelineAvProgramCount > 0 && !transportError && info.IsValid)
                _timelineIntervalAvPayloadBytes += PacketSize - info.PayloadOffset;
        }

        if (transportError)
        {
            var eventTime = GetPacketEventTime(state);
            // TEI 表示该 TS 包含有不可纠正错误，除同步字节和 TEI 本身外，PID、CC、
            // adaptation field 与 payload 都可能已经损坏。记录主错误后立即短路，避免
            // 同一个坏包继续制造 CC、PCR、PES 和非法 adaptation field 等级联误报。
            state.DiscardUnreliablePayload();
            if (_psiAssemblers.TryGetValue(pid, out var damagedAssembler))
                damagedAssembler.DiscardUntilPayloadStart();
            if ((_streamPidPrograms.TryGetValue(pid, out var damagedProgramNumber) ||
                 _pcrPidPrograms.TryGetValue(pid, out damagedProgramNumber)) &&
                _programClocks.TryGetValue(damagedProgramNumber, out var damagedClock))
            {
                damagedClock.ResetSync();
            }
            state.Summary.TransportErrors++;
            if (!_options.InventoryOnly)
                AddEvent(TsCheckSeverity.Error, TsCheckEventType.TransportError, pid, _packetIndex, fileOffset,
                    TsCheckMessageCode.TransportError, [], eventTime, true);
            return;
        }

        if (hasPayloadFlag)
            state.Summary.PayloadPacketCount++;

        if (info.Error == TsPacketParseError.ReservedAdaptationControl)
        {
            state.DiscardPes();
            if (!_options.InventoryOnly)
                AddEvent(TsCheckSeverity.Error, TsCheckEventType.InvalidPacketHeader, pid, _packetIndex, fileOffset,
                    TsCheckMessageCode.InvalidAdaptationControl, [], GetPacketEventTime(state), true);
            return;
        }

        if (info.Error == TsPacketParseError.InvalidAdaptationLength)
        {
            state.DiscardPes();
            if (!_options.InventoryOnly)
                AddEvent(TsCheckSeverity.Error, TsCheckEventType.SyncLoss, pid, _packetIndex, fileOffset,
                    TsCheckMessageCode.InvalidAdaptationLength, [info.AdaptationLength], GetPacketEventTime(state), true);
            return;
        }

        if (info.HasPayload && info.ScramblingControl >= 2)
        {
            if (_segmentReset is not null)
                FinishSegmentReset(confirmed: false);
            state.Summary.ScrambledPayloadPacketCount++;
        }

        var payloadOffset = info.PayloadOffset;
        var discontinuity = info.Discontinuity;
        ReadOnlySpan<byte> pcrBytes = default;
        if (info.HasPcr)
            pcrBytes = packet.Slice(6, 6);

        if (discontinuity)
        {
            FinishSegmentReset(confirmed: false);
            state.ResetContinuity();
            state.ResetTimestamps();
            if (_psiAssemblers.TryGetValue(pid, out var discontinuousAssembler))
                discontinuousAssembler.DiscardUntilPayloadStart();
            if ((_streamPidPrograms.TryGetValue(pid, out var programNumber) ||
                 _pcrPidPrograms.TryGetValue(pid, out programNumber)) &&
                _programClocks.TryGetValue(programNumber, out var clock))
                clock.ResetSync();
        }

        if (!pcrBytes.IsEmpty && NeedsPcrProcessing)
            ProcessPcr(pid, packet, state, fileOffset, discontinuity);

        // Null packet 的 CC 没有连续性语义，不参与丢包判断。
        if (!_options.InventoryOnly && HasFeature(TsStreamAnalyzeFeatures.ContinuityValidation) &&
            info.HasPayload && pid != 0x1FFF &&
            !ProcessContinuity(packet, pid, state, continuityCounter, fileOffset))
            return;

        if (!info.HasPayload)
            return;

        var payload = packet[payloadOffset..];
        if (!transportError &&
            (pid == 0 || state.Summary.IsPmtPid ||
             !state.Summary.StreamType.HasValue &&
             ((_options.IncludeServiceMetadata && pid == 0x0011) ||
              (pid == TsDvbTimeTableParser.Pid && HasFeature(TsStreamAnalyzeFeatures.BroadcastClock)))))
            ProcessPsi(pid, payload, payloadStart, fileOffset);

        // PAT/PMT 解析时已登记到 PID 状态，逐包路由直接读取，避免重复查字典。
        if (state.Summary.StreamType.HasValue)
        {
            if (_options.InventoryOnly)
                ProbeMpegAudioLayer(payload, payloadStart, state);
            else
                ProcessPes(pid, payload, payloadStart, state, fileOffset, !transportError);
        }
    }

    private bool ProcessContinuity(ReadOnlySpan<byte> packet, int pid, PidState state, int counter, long fileOffset)
    {
        // CC 只对带 payload 的包递增；仅在 CC 重复时用 SIMD 优化的 SequenceEqual 比较上一包。
        var packetBody = packet[4..];
        if (state.HasContinuity)
        {
            var expected = (state.LastContinuityCounter + 1) & 0x0F;
            if (counter == state.LastContinuityCounter)
            {
                state.Summary.DuplicatePackets++;
                var same = packetBody.SequenceEqual(state.LastPacketBody);
                // HLS 分片可以重复发送相同的 PAT/PMT 和相同 CC。已验证且字节完全相同
                // 的表不代表媒体重复或丢包；不同负载和媒体 PID 仍按原规则报告。
                if (same && (pid == 0 || state.Summary.IsPmtPid) && IsValidRepeatedTable(packet))
                    return false;
                if (!same && TryDeferSegmentContinuity(pid, state, counter, fileOffset))
                {
                    // 候选分片的新 PES 起点继续解析，分类等待其他轨道佐证。
                    state.LastContinuityCounter = counter;
                    packetBody.CopyTo(state.LastPacketBody);
                    return true;
                }
                if (!same)
                {
                    // 相同 CC 却包含不同 payload 时无法判断哪一份属于当前 PES，放弃长度结算以免二次误报。
                    state.PesHeaderLength = 0;
                    state.DiscardPes();
                    if (_psiAssemblers.TryGetValue(pid, out var assembler))
                        assembler.DiscardUntilPayloadStart();
                }
                AddEvent(same ? TsCheckSeverity.Warning : TsCheckSeverity.Error,
                    same ? TsCheckEventType.DuplicatePacket : TsCheckEventType.ConflictingDuplicate,
                    pid, _packetIndex, fileOffset,
                    same ? TsCheckMessageCode.DuplicatePacket : TsCheckMessageCode.ConflictingDuplicate,
                    [counter],
                    GetPacketEventTime(state), true);
                return false;
            }
            else if (counter != expected)
            {
                state.Summary.ContinuityErrors++;
                if (!TryDeferSegmentContinuity(pid, state, counter, fileOffset))
                {
                    // payload 已不连续，丢弃跨包的 PSI/PES 半成品，避免错误拼接出伪 section 或时间戳。
                    state.PesHeaderLength = 0;
                    state.DiscardPes();
                    if (_psiAssemblers.TryGetValue(pid, out var assembler))
                        assembler.DiscardUntilPayloadStart();
                    var missingModulo = (counter - expected + 16) & 0x0F;
                    AddEvent(TsCheckSeverity.Error, TsCheckEventType.ContinuityGap, pid, _packetIndex, fileOffset,
                        TsCheckMessageCode.ContinuityGap, [expected, counter, Math.Max(1, missingModulo)],
                        GetPacketEventTime(state), true);
                }
            }
        }

        state.HasContinuity = true;
        state.LastContinuityCounter = counter;
        packetBody.CopyTo(state.LastPacketBody);
        return true;
    }

    private static bool IsValidRepeatedTable(ReadOnlySpan<byte> packet)
    {
        if ((packet[1] & 0x40) == 0)
            return false;
        var payloadOffset = (packet[3] & 0x20) == 0 ? 4 : 5 + packet[4];
        if (payloadOffset >= packet.Length)
            return false;
        var sectionOffset = payloadOffset + 1 + packet[payloadOffset];
        if (sectionOffset + 3 > packet.Length)
            return false;
        var sectionLength = 3 + ((packet[sectionOffset + 1] & 15) << 8) + packet[sectionOffset + 2];
        return sectionLength >= 12 && sectionOffset + sectionLength <= packet.Length &&
               packet[sectionOffset] is 0x00 or 0x02 &&
               HasValidPsiCrc(packet.Slice(sectionOffset, sectionLength));
    }

    private void ProcessPcr(int pid, ReadOnlySpan<byte> packet, PidState state, long fileOffset, bool discontinuity)
    {
        // PCR base 与 PTS/DTS 同为 90 kHz，先展开 33 位回绕，再检查倒退、跳变和长间隔。
        var raw = TsTimestampFieldCodec.ReadPcrBase(packet.Slice(6, 5));
        var pcr = TsTimestampFieldCodec.UnwrapTimestamp(
            raw, state.LastRawPcr, state.PcrWrapOffset);
        state.LastRawPcr = raw;
        state.PcrWrapOffset = pcr - raw;

        if (HasFeature(TsStreamAnalyzeFeatures.Bitrate))
            ObserveBitrateClock(pid, pcr, discontinuity);
        if (!NeedsClockProcessing)
            return;

        var decodeTimestamp = HasFeature(TsStreamAnalyzeFeatures.Timeline)
            ? TsTimestampFieldCodec.ReadDecodeTimestamp90k(packet, pcr)
            : null;
        if (HasFeature(TsStreamAnalyzeFeatures.Timeline) && !discontinuity &&
            state.LastPcr90k != long.MinValue && state.LastPcrPacketIndex >= 0)
        {
            var clockDelta = pcr - state.LastPcr90k;
            if (state.PcrCadence.TryGetInterval(out var expected) &&
                Math.Abs(clockDelta - expected) >= TsPcrCadence.BoundaryThreshold90k &&
                !(clockDelta >= expected + TsPcrCadence.BoundaryThreshold90k &&
                  (HasTransportDamageSincePcr(pid, packet, state) ||
                   decodeTimestamp is { } dts && state.LastPcrDecodeTimestamp is { } previousDts &&
                   Math.Abs(dts - previousDts - clockDelta) <= 90)))
                _result.TimelineHasRepairCandidate = true;
            else
                state.PcrCadence.Observe(clockDelta);
        }
        state.LastPcrPacketIndex = _packetIndex;
        state.LastPcrDecodeTimestamp = decodeTimestamp;

        if (HasFeature(TsStreamAnalyzeFeatures.TimestampValidation) &&
            !discontinuity && state.LastPcr90k != long.MinValue)
        {
            var delta = (pcr - state.LastPcr90k) / 90_000.0;
            if (delta < -0.001)
            {
                AddEvent(TsCheckSeverity.Error, TsCheckEventType.PcrBackward, pid, _packetIndex, fileOffset,
                    TsCheckMessageCode.PcrBackward, [-delta], ptsToSeconds(state.LastPcr90k), false);
            }
            else if (delta > TimestampJumpThresholdSeconds)
            {
                AddEvent(TsCheckSeverity.Error, TsCheckEventType.PcrJump, pid, _packetIndex, fileOffset,
                    TsCheckMessageCode.PcrJump, [delta], ptsToSeconds(pcr), false);
            }
            else if (delta > PcrGapThresholdSeconds)
            {
                AddEvent(TsCheckSeverity.Warning, TsCheckEventType.PcrGap, pid, _packetIndex, fileOffset,
                    TsCheckMessageCode.PcrGap, [delta], ptsToSeconds(pcr), false);
            }
        }

        state.LastPcr90k = pcr;
        _lastKnownPcr90k = pcr;
        _lastKnownClock90k = pcr;
        SetTimelineOrigin(pcr);
        if (HasFeature(TsStreamAnalyzeFeatures.Timeline))
            // 图表内部只关心 PCR 的相邻间隔，不能使用会在 PTS 起点之前截为 0 的展示时间。
            // 否则录制开头正常的 PTS/PCR 偏移会被误判为时钟停滞，进而错误标记为估算时间轴。
            UpdateTimeline(pid, pcr, discontinuity);
        if (HasFeature(TsStreamAnalyzeFeatures.AvSyncValidation) &&
            _pcrPidPrograms.TryGetValue(pid, out var programNumber) && _result.Programs[programNumber].PcrPid == pid)
            CheckAvSyncAtPcr(programNumber, pcr, fileOffset);
    }

    private bool HasTransportDamageSincePcr(int pid, ReadOnlySpan<byte> packet, PidState state)
    {
        if (_lastGlobalTransportDamagePacket > state.LastPcrPacketIndex ||
            state.LastTransportDamagePacket > state.LastPcrPacketIndex)
            return true;
        if (_pcrPidPrograms.TryGetValue(pid, out var programNumber) &&
            _programClocks.TryGetValue(programNumber, out var clock) &&
            clock.LastTransportDamagePacket > state.LastPcrPacketIndex)
            return true;
        // PCR 先于连续性检查处理，也要检查当前带负载包的 CC，包含整 16 包丢失的冲突重复。
        return state.HasContinuity && (packet[3] & 0x10) != 0 && packet[4] < 183 &&
               (packet[3] & 15) != ((state.LastContinuityCounter + 1) & 15);
    }

    private void ObserveBitrateClock(int pid, long pcr90k, bool discontinuity)
    {
        if (_bitrateReferencePcrPid < 0)
        {
            if (!_pcrPidPrograms.ContainsKey(pid))
                return;
            _bitrateReferencePcrPid = pid;
            StartBitrateClockSegment(pcr90k);
            return;
        }
        if (pid != _bitrateReferencePcrPid)
            return;

        var clockDelta = pcr90k - _bitrateLastPcr90k;
        var packetDelta = _packetIndex - _bitrateLastPcrPacket;
        if (discontinuity || clockDelta <= 0 || clockDelta > MaximumBitratePcrInterval90k || packetDelta <= 0)
        {
            StartBitrateClockSegment(pcr90k);
            return;
        }

        _bitrateLastPcr90k = pcr90k;
        _bitrateLastPcrPacket = _packetIndex;
        var clockSpan = pcr90k - _bitrateSegmentStart90k;
        if (clockSpan > _bitrateBestClockSpan90k)
        {
            _bitrateBestClockSpan90k = clockSpan;
            _bitrateBestPacketSpan = _packetIndex - _bitrateSegmentStartPacket;
        }
    }

    private void StartBitrateClockSegment(long pcr90k)
    {
        _bitrateSegmentStart90k = pcr90k;
        _bitrateSegmentStartPacket = _packetIndex;
        _bitrateLastPcr90k = pcr90k;
        _bitrateLastPcrPacket = _packetIndex;
    }

    private void UpdatePidBitrates()
    {
        if (!HasFeature(TsStreamAnalyzeFeatures.Bitrate) ||
            _bitrateBestClockSpan90k < MinimumBitrateClockSpan90k ||
            _bitrateBestPacketSpan <= 0 || _packetIndex <= 0)
            return;

        // 以可靠 PCR 区间求出 TS 总码率，再按完整采样区间的 PID 包占比分摊；
        // 逐包热路径只增加整数计数，不为码率统计保存每包或每 PID 的额外样本。
        var transportBitrate = _bitrateBestPacketSpan * (PacketSize * 8.0) * 90_000 /
                               _bitrateBestClockSpan90k;
        foreach (var pid in _result.Pids.Values)
            pid.Bitrate = transportBitrate * pid.PacketCount / _packetIndex;
    }

    private void ProcessPsi(int pid, ReadOnlySpan<byte> payload, bool payloadStart, long fileOffset)
    {
        if (!_psiAssemblers.TryGetValue(pid, out var assembler))
        {
            assembler = new TsPsiSectionAssembler();
            _psiAssemblers[pid] = assembler;
        }

        assembler.Push(payload, payloadStart, section => ProcessPsiSection(pid, section, fileOffset));
    }

    private void ProcessPsiSection(int pid, ReadOnlySpan<byte> section, long fileOffset)
    {
        if (section.Length < 8)
            return;

        // TDT/TOT 提供真实 UTC，其中 TDT 不带 CRC，必须在通用 PSI CRC 检查之前单独解析。
        if (pid == TsDvbTimeTableParser.Pid)
        {
            if (TsDvbTimeTableParser.TryParseUtc(section, out var utcTime))
            {
                var anchor = new TsBroadcastTimeAnchor(
                    utcTime, _lastKnownPcr90k, _packetIndex, fileOffset);
                _result.FirstBroadcastTime ??= anchor;
                _result.LastBroadcastTime = anchor;
            }
            return;
        }

        if (!HasValidPsiCrc(section))
        {
            AddEvent(TsCheckSeverity.Error, TsCheckEventType.PsiCrcError, pid, _packetIndex, fileOffset,
                TsCheckMessageCode.PsiCrcError, [$"0x{section[0]:X2}"], GetEstimatedTime(), true);
            return;
        }

        if (section[0] is 0x00 or 0x02 && (section[5] & 1) == 0)
            return;
        var isPmt = section[0] == 0x02 && _pmtPidPrograms.TryGetValue(pid, out var programs) &&
                    programs.Contains((section[3] << 8) | section[4]);
        // 分片重置仅识别单节目；共享 PID 上交替广播的 PMT 不能当作同一张表的变化。
        if (_detectSegmentResets && (pid == 0 && section[0] == 0x00 ||
            isPmt && _pmtPidPrograms[pid].Count == 1))
        {
            var state = GetPidState(pid);
            if (!section.SequenceEqual(state.LastPsiSection))
            {
                FinishSegmentReset(confirmed: false);
                state.LastPsiSection = section.ToArray();
            }
        }
        if (pid == 0 && section[0] == 0x00)
            ParsePat(section);
        else if (isPmt)
            ParsePmt((section[3] << 8) | section[4], pid, section, fileOffset);
        else if (_options.IncludeServiceMetadata && pid == 0x0011 && section[0] == 0x42)
            ParseSdt(section);
    }

    private void ParsePat(ReadOnlySpan<byte> section)
    {
        if (_pat.Observe(section, crcVerified: true) is not { } table)
            return;
        _result.TransportStreamId = table.TransportStreamId;
        _result.PatVersion = table.Version;
        if (_options.InventoryOnly)
            RemoveRetiredPrograms(table.Programs);
        var currentPmtPids = table.Programs.Values.ToHashSet();
        foreach (var pid in _pmtPidPrograms.Keys)
        {
            if (currentPmtPids.Contains(pid))
                continue;
            _psiAssemblers.Remove(pid);
            var summary = GetPidState(pid).Summary;
            summary.IsPmtPid = false;
            summary.ProgramNumber = null;
        }
        _pmtPidPrograms.Clear();
        foreach (var (programNumber, pmtPid) in table.Programs)
        {
            if (!_pmtPidPrograms.TryGetValue(pmtPid, out var programs))
                _pmtPidPrograms[pmtPid] = programs = [];
            programs.Add(programNumber);
            var catalogChanged = false;
            _psiAssemblers.TryAdd(pmtPid, new TsPsiSectionAssembler());
            var pmtSummary = GetPidState(pmtPid).Summary;
            pmtSummary.ProgramNumber = programs.Count == 1 ? programNumber : null;
            pmtSummary.IsPmtPid = true;
            if (!_result.Programs.TryGetValue(programNumber, out var program))
            {
                program = new TsCheckProgramSummary { ProgramNumber = programNumber, PmtPid = pmtPid };
                _result.Programs[programNumber] = program;
                catalogChanged = true;
            }
            else
            {
                catalogChanged |= program.PmtPid != pmtPid;
                program.PmtPid = pmtPid;
            }
            if (catalogChanged)
                _lastCatalogChangePacket = _packetIndex;
        }
    }

    private void RemoveRetiredPrograms(IReadOnlyDictionary<int, int> current)
    {
        var retired = _result.Programs.Values.Where(program => !current.TryGetValue(program.ProgramNumber, out var pid) ||
            pid != program.PmtPid).ToArray();
        if (retired.Length == 0)
            return;
        foreach (var program in retired)
        {
            _result.Programs.Remove(program.ProgramNumber);
            _programClocks.Remove(program.ProgramNumber);
        }

        _streamPidPrograms.Clear();
        _pcrPidPrograms.Clear();
        foreach (var program in _result.Programs.Values)
        {
            if (program.PcrPid >= 0)
                _pcrPidPrograms[program.PcrPid] = program.ProgramNumber;
            foreach (var pid in program.Streams.Keys)
                _streamPidPrograms[pid] = program.ProgramNumber;
        }
        _lastCatalogChangePacket = _packetIndex;
    }

    private void ParsePmt(int programNumber, int pmtPid, ReadOnlySpan<byte> section, long fileOffset)
    {
        if (section.Length < 16)
            return;

        var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
        var sectionEnd = Math.Min(section.Length - 4, 3 + sectionLength - 4);
        var pcrPid = ((section[8] & 0x1F) << 8) | section[9];
        var programInfoLength = ((section[10] & 0x0F) << 8) | section[11];
        var offset = 12 + programInfoLength;
        if (offset > sectionEnd)
        {
            AddEvent(TsCheckSeverity.Error, TsCheckEventType.PsiMalformed, pmtPid, _packetIndex, fileOffset,
                TsCheckMessageCode.PmtInfoLength, [], GetEstimatedTime(), true);
            return;
        }

        if (!_result.Programs.TryGetValue(programNumber, out var program))
        {
            program = new TsCheckProgramSummary { ProgramNumber = programNumber, PmtPid = pmtPid };
            _result.Programs[programNumber] = program;
        }

        var pmtVersion = (byte)((section[5] >> 1) & 0x1F);
        var rebuildDefinitions = program.StreamDefinitions.Count == 0 || program.PmtVersion != pmtVersion;
        var rebuildTimelinePids = rebuildDefinitions && HasFeature(TsStreamAnalyzeFeatures.Timeline);
        var syncTracksChanged = program.PcrPid != pcrPid;
        var catalogChanged = rebuildDefinitions || syncTracksChanged;
        HashSet<(int Pid, byte Type, TsSupplementaryStreamType? Supplementary)>? previousSyncTracks = null;
        if (rebuildDefinitions && HasFeature(TsStreamAnalyzeFeatures.AvSyncValidation) && !syncTracksChanged)
        {
            previousSyncTracks = [];
            foreach (var pid in program.StreamDefinitions.Keys)
            {
                var type = program.Streams[pid];
                var supplementary = _result.Pids[pid].SupplementaryStreamType;
                if (TsStreamTypes.IsVideo(type) || TsStreamTypes.IsAudio(type, supplementary))
                    previousSyncTracks.Add((pid, type, supplementary));
            }
        }
        if (rebuildTimelinePids)
        {
            // 节目表更新后只统计仍有音视频归属的 PID，共用 PID 按节目分别登记。
            foreach (var (pid, definition) in program.StreamDefinitions)
            {
                if (definition.CountsAsAvPayload)
                    _pidStates[pid].TimelineAvProgramCount--;
            }
        }
        program.PcrPid = pcrPid;
        if (rebuildDefinitions)
        {
            program.PmtVersion = pmtVersion;
            program.ProgramDescriptors = section.Slice(12, programInfoLength).ToArray();
            program.StreamDefinitions.Clear();
        }
        _pcrPidPrograms[pcrPid] = programNumber;
        GetPidState(pcrPid).Summary.IsPcrPid = true;
        if (!_programClocks.ContainsKey(programNumber))
            _programClocks[programNumber] = new ProgramClockState();

        while (offset + 5 <= sectionEnd)
        {
            var originalStreamType = section[offset];
            var elementaryPid = ((section[offset + 1] & 0x1F) << 8) | section[offset + 2];
            var infoLength = ((section[offset + 3] & 0x0F) << 8) | section[offset + 4];
            if (offset + 5 + infoLength > sectionEnd)
                break;

            // DVB 常把 AC-3/E-AC-3 标成 private data (0x06)，需要结合 descriptor 还原实际类型。
            var descriptors = section.Slice(offset + 5, infoLength);
            var streamInfo = ResolveStreamInfo(originalStreamType, descriptors);
            if (previousSyncTracks is not null && (TsStreamTypes.IsVideo(streamInfo.StreamType) ||
                TsStreamTypes.IsAudio(streamInfo.StreamType, streamInfo.SupplementaryStreamType)))
                syncTracksChanged |= !previousSyncTracks.Remove((elementaryPid, streamInfo.StreamType,
                    streamInfo.SupplementaryStreamType));
            program.Streams[elementaryPid] = streamInfo.StreamType;
            var state = GetPidState(elementaryPid);
            if (rebuildDefinitions)
            {
                var countsAsAvPayload = rebuildTimelinePids && elementaryPid != 0x1FFF &&
                    (TsStreamTypes.IsVideo(streamInfo.StreamType) ||
                     TsStreamTypes.IsAudio(streamInfo.StreamType, streamInfo.SupplementaryStreamType));
                if (program.StreamDefinitions.TryGetValue(elementaryPid, out var previousDefinition) &&
                    previousDefinition.CountsAsAvPayload)
                    state.TimelineAvProgramCount--;
                if (countsAsAvPayload)
                    state.TimelineAvProgramCount++;
                program.StreamDefinitions[elementaryPid] = new TsStreamDefinition
                {
                    StreamType = originalStreamType,
                    Descriptors = descriptors.ToArray(),
                    ResolvedStreamType = streamInfo.StreamType,
                    SupplementaryStreamType = streamInfo.SupplementaryStreamType,
                    CountsAsAvPayload = countsAsAvPayload
                };
            }
            _streamPidPrograms[elementaryPid] = programNumber;
            var summary = state.Summary;
            summary.StreamType = streamInfo.StreamType;
            summary.SupplementaryStreamType = streamInfo.SupplementaryStreamType;
            summary.Language = streamInfo.Language;
            summary.ProgramNumber = programNumber;
            offset += 5 + infoLength;
        }
        if (catalogChanged)
            _lastCatalogChangePacket = _packetIndex;
        if ((rebuildDefinitions || syncTracksChanged) && programNumber == _timelineProgramNumber)
            SelectTimelineMedia(program);
        // PCR 或参与同步比较的轨道变化后，按新节目表重新选择视频 PID 和建立基线。
        if (HasFeature(TsStreamAnalyzeFeatures.AvSyncValidation) &&
            (syncTracksChanged || previousSyncTracks is { Count: > 0 }))
        {
            var clock = _programClocks[programNumber];
            clock.VideoPid = -1;
            clock.ResetSync();
        }
    }

    private void ParseSdt(ReadOnlySpan<byte> section)
    {
        if (section.Length < 15)
            return;

        _sdtSeen = true;
        var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
        var sectionEnd = Math.Min(section.Length - 4, 3 + sectionLength - 4);
        var version = (byte)((section[5] >> 1) & 0x1F);
        var originalNetworkId = (section[8] << 8) | section[9];
        for (var offset = 11; offset + 5 <= sectionEnd;)
        {
            var serviceId = (section[offset] << 8) | section[offset + 1];
            var descriptorLength = ((section[offset + 3] & 0x0F) << 8) | section[offset + 4];
            var descriptorOffset = offset + 5;
            if (descriptorOffset + descriptorLength > sectionEnd)
                break;

            var descriptors = section.Slice(descriptorOffset, descriptorLength);
            var serviceType = (byte)0;
            var serviceName = string.Empty;
            var providerName = string.Empty;
            ParseServiceDescriptor(descriptors, ref serviceType, ref providerName, ref serviceName);

            var changed = !_result.Services.TryGetValue(serviceId, out var service) ||
                          service.SdtVersion != version ||
                          !service.Descriptors.AsSpan().SequenceEqual(descriptors);
            service ??= new TsServiceSummary { ServiceId = serviceId };
            service.ServiceName = serviceName;
            service.ProviderName = providerName;
            service.ServiceType = serviceType;
            service.SdtVersion = version;
            service.OriginalNetworkId = originalNetworkId;
            service.EitSchedule = (section[offset + 2] & 0x02) != 0;
            service.EitPresentFollowing = (section[offset + 2] & 0x01) != 0;
            service.RunningStatus = (byte)((section[offset + 3] >> 5) & 0x07);
            service.FreeCaMode = (section[offset + 3] & 0x10) != 0;
            service.Descriptors = descriptors.ToArray();
            _result.Services[serviceId] = service;
            if (changed)
                _lastCatalogChangePacket = _packetIndex;
            offset = descriptorOffset + descriptorLength;
        }
    }

    private static void ParseServiceDescriptor(
        ReadOnlySpan<byte> descriptors,
        ref byte serviceType,
        ref string providerName,
        ref string serviceName)
    {
        for (var offset = 0; offset + 2 <= descriptors.Length;)
        {
            var tag = descriptors[offset];
            var length = descriptors[offset + 1];
            if (offset + 2 + length > descriptors.Length)
                return;
            if (tag == 0x48 && length >= 3)
            {
                var body = descriptors.Slice(offset + 2, length);
                serviceType = body[0];
                var providerLength = body[1];
                if (2 + providerLength >= body.Length)
                    return;
                providerName = TsDvbTextCodec.Decode(body.Slice(2, providerLength));
                var nameLengthOffset = 2 + providerLength;
                var nameLength = body[nameLengthOffset];
                if (nameLengthOffset + 1 + nameLength <= body.Length)
                    serviceName = TsDvbTextCodec.Decode(body.Slice(nameLengthOffset + 1, nameLength));
                return;
            }
            offset += 2 + length;
        }
    }

    private bool HasCompleteCatalog()
    {
        if (_result.Programs.Count == 0)
            return false;
        foreach (var program in _result.Programs.Values)
        {
            if (program.Streams.Count == 0)
                return false;
            if (_options.IncludeServiceMetadata && _sdtSeen && !_result.Services.ContainsKey(program.ProgramNumber))
                return false;
        }
        return true;
    }

    private void ProcessPes(
        int pid, ReadOnlySpan<byte> payload, bool payloadStart, PidState state,
        long fileOffset, bool payloadIsReliable)
    {
        ProbeMpegAudioLayer(payload, payloadStart, state);
        if (!NeedsPesProcessing)
            return;

        if (payloadIsReliable && HasFeature(TsStreamAnalyzeFeatures.PesSizeValidation))
            TrackPesSize(pid, payload, payloadStart, state, fileOffset);
        else if (!payloadIsReliable)
            state.DiscardPes();

        if (!NeedsPesTimestampProcessing && !(HasFeature(TsStreamAnalyzeFeatures.Timeline) && pid == _timelineMediaPid))
            return;

        // 仅解析 PES 头中的 PTS/DTS，不读取 ES 帧内容，扫描速度不受编码复杂度和分辨率影响。
        if (payloadStart)
            state.PesHeaderLength = 0;
        else if (state.PesHeaderLength == 0)
            return;

        if (payloadStart && payload.Length >= 9)
        {
            var expectedLength = 9 + payload[8];
            if (expectedLength <= payload.Length)
            {
                ParsePesHeader(pid, payload[..expectedLength], state, fileOffset);
                return;
            }
        }

        // adaptation field 很大时 PES 头可能跨包，最多缓存 64 字节直到完整头到齐。
        var copyLength = Math.Min(payload.Length, state.PesHeader.Length - state.PesHeaderLength);
        payload[..copyLength].CopyTo(state.PesHeader.AsSpan(state.PesHeaderLength));
        state.PesHeaderLength += copyLength;
        if (state.PesHeaderLength < 9)
            return;

        var totalHeaderLength = 9 + state.PesHeader[8];
        if (totalHeaderLength > state.PesHeader.Length)
        {
            state.PesHeaderLength = 0;
            return;
        }
        if (state.PesHeaderLength < totalHeaderLength)
            return;

        ParsePesHeader(pid, state.PesHeader.AsSpan(0, totalHeaderLength), state, fileOffset);
        state.PesHeaderLength = 0;
    }

    private void TrackPesSize(
        int pid, ReadOnlySpan<byte> payload, bool payloadStart, PidState state, long fileOffset)
    {
        if (payloadStart)
        {
            FinishPesSize(pid, state);
            state.PesActive = true;
            state.PesStartPacket = _packetIndex;
            state.PesStartFileOffset = fileOffset;
            state.PesExpectedLength = -1;
            state.PesActualLength = 0;
            state.PesPrefix = 0;
            state.PesPrefixLength = 0;
            state.PesStartTimeSeconds = null;
        }
        else if (!state.PesActive)
        {
            return;
        }

        state.PesActualLength += payload.Length;
        if (state.PesExpectedLength >= 0)
            return;

        // PES 头最前面的 6 字节可能被很大的 adaptation field 拆到下一包；用一个 ulong 原地拼接，
        // 不保存 ES 内容，也不为每个 PES 分配数组，热路径只增加少量整数运算。
        var needed = 6 - state.PesPrefixLength;
        var copyLength = Math.Min(needed, payload.Length);
        for (var index = 0; index < copyLength; index++)
            state.PesPrefix = (state.PesPrefix << 8) | payload[index];
        state.PesPrefixLength += copyLength;
        if (state.PesPrefixLength < 6)
            return;

        if ((state.PesPrefix >> 24) != 0x000001)
        {
            state.DiscardPes();
            return;
        }

        var declaredLength = (int)(state.PesPrefix & 0xFFFF);
        // 长度为 0 表示 PES 长度未指定，视频流中很常见，不能据此判断边界是否异常。
        state.PesExpectedLength = declaredLength == 0 ? 0 : declaredLength + 6;
    }

    private void FinishPesSize(int pid, PidState state)
    {
        if (!state.PesActive)
            return;

        var expectedLength = state.PesExpectedLength;
        var actualLength = state.PesActualLength;
        var startPacket = state.PesStartPacket;
        var startFileOffset = state.PesStartFileOffset;
        var startTime = state.PesStartTimeSeconds;
        state.DiscardPes();

        if (expectedLength <= 0 || actualLength == expectedLength)
            return;

        state.Summary.PesSizeErrors++;
        // PES_packet_length 不包含起始码、stream_id 和长度字段本身，因此界面按规范显示减去 6 后的值。
        var actualDeclaredAreaLength = Math.Max(0, actualLength - 6);
        var expectedDeclaredAreaLength = expectedLength - 6;
        AddEvent(TsCheckSeverity.Error, TsCheckEventType.PesSizeMismatch, pid, startPacket,
            startFileOffset, TsCheckMessageCode.PesSizeMismatch,
            [actualDeclaredAreaLength, expectedDeclaredAreaLength, actualDeclaredAreaLength - expectedDeclaredAreaLength],
            startTime ?? GetPacketEventTime(state), startTime is null);
    }

    private void DiscardPendingPes()
    {
        foreach (var state in _pidStates.Values)
        {
            state.PesHeaderLength = 0;
            state.DiscardPes();
        }
    }

    private static void ProbeMpegAudioLayer(ReadOnlySpan<byte> payload, bool payloadStart, PidState state)
    {
        if (state.Summary.MpegAudioLayer is not null ||
            state.Summary.StreamType is not (TsStreamTypes.Mpeg1Audio or TsStreamTypes.Mpeg2Audio) ||
            state.MpegAudioProbeBytes >= MaxMpegAudioProbeBytes)
        {
            return;
        }

        if (payloadStart)
        {
            state.MpegAudioProbeTailLength = 0;
            if (payload.Length < 9 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
                return;

            var elementaryStreamOffset = 9 + payload[8];
            if (elementaryStreamOffset > payload.Length)
                return;
            payload = payload[elementaryStreamOffset..];
        }

        var remainingProbeBytes = MaxMpegAudioProbeBytes - state.MpegAudioProbeBytes;
        if (payload.IsEmpty || remainingProbeBytes <= 0)
            return;
        if (payload.Length > remainingProbeBytes)
            payload = payload[..remainingProbeBytes];

        // MPEG Audio 帧头只有 4 字节；拼接上个 TS 包末尾 3 字节即可覆盖所有跨包情况。
        Span<byte> probe = stackalloc byte[PacketSize];
        state.MpegAudioProbeTail.AsSpan(0, state.MpegAudioProbeTailLength).CopyTo(probe);
        payload.CopyTo(probe[state.MpegAudioProbeTailLength..]);
        var probeLength = state.MpegAudioProbeTailLength + payload.Length;

        for (var offset = 0; offset + 4 <= probeLength; offset++)
        {
            var header = BinaryPrimitives.ReadUInt32BigEndian(probe.Slice(offset, 4));
            if ((header & 0xFFE00000u) != 0xFFE00000u)
                continue;

            var versionBits = (header >> 19) & 0x03;
            var layerBits = (header >> 17) & 0x03;
            var bitrateIndex = (header >> 12) & 0x0F;
            var sampleRateIndex = (header >> 10) & 0x03;
            if (versionBits == 0x01 || layerBits == 0 ||
                bitrateIndex is 0 or 0x0F || sampleRateIndex == 0x03)
            {
                continue;
            }

            state.Summary.MpegAudioLayer = layerBits switch
            {
                0x03 => TsMpegAudioLayer.LayerI,
                0x02 => TsMpegAudioLayer.LayerII,
                _ => TsMpegAudioLayer.LayerIII
            };
            state.MpegAudioProbeTailLength = 0;
            return;
        }

        state.MpegAudioProbeBytes += payload.Length;
        state.MpegAudioProbeTailLength = Math.Min(3, probeLength);
        probe.Slice(probeLength - state.MpegAudioProbeTailLength, state.MpegAudioProbeTailLength)
            .CopyTo(state.MpegAudioProbeTail);
    }

    private void ParsePesHeader(int pid, ReadOnlySpan<byte> payload, PidState state, long fileOffset)
    {
        if (payload.Length < 9 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
            return;

        var flags = (payload[7] >> 6) & 0x03;
        long? rawPts = null;
        long? rawDts = null;
        if ((flags & 0x02) != 0 && payload.Length >= 14)
            rawPts = TsTimestampFieldCodec.ReadPesTimestamp(payload[9..14]);
        if (flags == 0x03 && payload.Length >= 19)
            rawDts = TsTimestampFieldCodec.ReadPesTimestamp(payload[14..19]);

        if (rawDts is { } timelineDts && pid == _timelineMediaPid &&
            state.Summary.ScrambledPayloadPacketCount == 0)
            _timelineClock.ObserveDts(timelineDts, _packetIndex);

        if (rawPts is not null)
        {
            var pts = TsTimestampFieldCodec.UnwrapTimestamp(
                rawPts.Value, state.LastRawPts, state.PtsWrapOffset);
            state.LastRawPts = rawPts.Value;
            state.PtsWrapOffset = pts - rawPts.Value;
            if (HasFeature(TsStreamAnalyzeFeatures.TimestampValidation))
                CheckPts(pid, state, pts, fileOffset, payload[3]);
            state.LastPts90k = pts;
            _lastKnownClock90k = pts;
            SetTimelineOrigin(pts);
            if (state.PesActive)
                state.PesStartTimeSeconds = ptsToSeconds(pts);
            if (HasFeature(TsStreamAnalyzeFeatures.AvSyncValidation))
            {
                var decodeTimestamp = rawDts is { } syncDts
                    ? TsTimestampFieldCodec.UnwrapTimestamp(syncDts, state.LastRawDts, state.DtsWrapOffset) : pts;
                UpdateStreamClock(state.Summary, pts, decodeTimestamp);
            }
        }

        if (rawDts is not null)
        {
            var dts = TsTimestampFieldCodec.UnwrapTimestamp(
                rawDts.Value, state.LastRawDts, state.DtsWrapOffset);
            state.LastRawDts = rawDts.Value;
            state.DtsWrapOffset = dts - rawDts.Value;
            if (HasFeature(TsStreamAnalyzeFeatures.TimestampValidation) &&
                state.LastDts90k != long.MinValue && dts + 90 < state.LastDts90k)
            {
                AddEvent(TsCheckSeverity.Error, TsCheckEventType.DtsBackward, pid, _packetIndex, fileOffset,
                    TsCheckMessageCode.DtsBackward, [(state.LastDts90k - dts) / 90_000.0], ptsToSeconds(dts), false);
            }
            if (HasFeature(TsStreamAnalyzeFeatures.TimestampValidation) &&
                rawPts is not null && dts > state.LastPts90k + 90)
            {
                AddEvent(TsCheckSeverity.Error, TsCheckEventType.DtsAfterPts, pid, _packetIndex, fileOffset,
                    TsCheckMessageCode.DtsAfterPts, [(dts - state.LastPts90k) / 90_000.0], ptsToSeconds(state.LastPts90k), false);
            }
            state.LastDts90k = dts;
            if (_detectSegmentResets)
                state.ObserveDecodeTimestamp(dts);
        }
        else if (_detectSegmentResets && rawPts is not null && state.Summary.StreamType is { } type &&
                 TsStreamTypes.IsAudio(type, state.Summary.SupplementaryStreamType))
        {
            state.ObserveDecodeTimestamp(state.LastPts90k);
        }
        if (_segmentReset is { } candidate && candidate.RemainingPids == 0)
            FinishSegmentReset(confirmed: true);
    }

    internal static string? ReadStreamLanguage(TsStreamDefinition stream) =>
        ResolveStreamInfo(stream.StreamType, stream.Descriptors).Language;

    internal static bool IsAudioStream(TsStreamDefinition stream)
    {
        var info = ResolveStreamInfo(stream.StreamType, stream.Descriptors);
        return TsStreamTypes.IsAudio(info.StreamType, info.SupplementaryStreamType);
    }

    internal static ResolvedStreamInfo ResolveStreamInfo(byte streamType, ReadOnlySpan<byte> descriptors)
    {
        var resolvedStreamType = streamType;
        TsSupplementaryStreamType? supplementaryStreamType = null;
        string? language = null;
        int? componentTag = null;
        int? dataComponentId = null;

        for (var offset = 0; offset + 2 <= descriptors.Length;)
        {
            var tag = descriptors[offset];
            var length = descriptors[offset + 1];
            if (offset + 2 + length > descriptors.Length)
                break;

            // registration_descriptor 用 4 字节格式标识补充 PMT 的私有 stream_type。
            if (tag == 0x05 && length >= 4)
            {
                var registration = descriptors.Slice(offset + 2, 4);
                if (registration.SequenceEqual("AC-3"u8))
                    resolvedStreamType = TsStreamTypes.Ac3;
                else if (registration.SequenceEqual("EAC3"u8))
                    resolvedStreamType = TsStreamTypes.Eac3;
                else if (registration.SequenceEqual("DTS1"u8) ||
                    registration.SequenceEqual("DTS2"u8) ||
                    registration.SequenceEqual("DTS3"u8))
                    resolvedStreamType = TsStreamTypes.Dts;
                else if (registration.SequenceEqual("HEVC"u8))
                    resolvedStreamType = TsStreamTypes.Hevc;
                else if (registration.SequenceEqual("VVC "u8))
                    resolvedStreamType = TsStreamTypes.Vvc;
                else if (registration.SequenceEqual("VC-1"u8))
                    resolvedStreamType = TsStreamTypes.Vc1;
                else if (registration.SequenceEqual("drac"u8))
                    resolvedStreamType = TsStreamTypes.Dirac;
                else if (registration.SequenceEqual("AC-4"u8))
                    supplementaryStreamType = TsSupplementaryStreamType.Ac4;
                else if (registration.SequenceEqual("Opus"u8))
                    supplementaryStreamType = TsSupplementaryStreamType.Opus;
                else if (registration.SequenceEqual("BSSD"u8))
                    supplementaryStreamType = TsSupplementaryStreamType.Smpte302M;
                else if (registration.SequenceEqual("DRA1"u8))
                    supplementaryStreamType = TsSupplementaryStreamType.Dra;
                else if (registration.SequenceEqual("KLVA"u8))
                    supplementaryStreamType = TsSupplementaryStreamType.SmpteKlv;
                else if (registration.SequenceEqual("VANC"u8))
                    supplementaryStreamType = TsSupplementaryStreamType.Smpte2038;
                else if (registration.SequenceEqual("ID3 "u8))
                    supplementaryStreamType = TsSupplementaryStreamType.TimedId3;
            }

            if (tag == 0x6A)
                resolvedStreamType = TsStreamTypes.Ac3;
            else if (tag == 0x7A)
                resolvedStreamType = TsStreamTypes.Eac3Atsc;
            else if (tag == 0x7B)
                resolvedStreamType = TsStreamTypes.Dts;
            else if (tag == 0x7C)
                resolvedStreamType = TsStreamTypes.Aac;
            else if (tag == 0x59)
            {
                supplementaryStreamType = TsSupplementaryStreamType.DvbSubtitle;
                language = ReadDescriptorLanguages(descriptors.Slice(offset + 2, length), 8);
            }
            else if (tag == 0x56)
            {
                supplementaryStreamType = TsSupplementaryStreamType.DvbTeletext;
                language = ReadDescriptorLanguages(descriptors.Slice(offset + 2, length), 5);
            }
            else if (tag == 0xFD && length >= 2)
            {
                dataComponentId = (descriptors[offset + 2] << 8) | descriptors[offset + 3];
            }
            else if (tag == 0x52 && length >= 1)
            {
                componentTag = descriptors[offset + 2];
            }
            else if (tag == 0x0A && string.IsNullOrEmpty(language))
            {
                language = ReadDescriptorLanguages(descriptors.Slice(offset + 2, length), 4);
            }
            offset += 2 + length;
        }

        // FFmpeg 还会结合 stream_identifier 校验 ARIB 字幕的 profile，避免仅凭 data_component_id 误报普通数据流。
        if (streamType == TsStreamTypes.PrivateData &&
            (dataComponentId == 0x0008 && componentTag is >= 0x30 and <= 0x37 ||
             dataComponentId == 0x0012 && componentTag == 0x87))
        {
            supplementaryStreamType = TsSupplementaryStreamType.AribCaption;
        }
        return new ResolvedStreamInfo(resolvedStreamType, supplementaryStreamType, language);
    }

    private static string? ReadDescriptorLanguages(ReadOnlySpan<byte> descriptor, int entrySize)
    {
        string? result = null;
        for (var offset = 0; offset + 3 <= descriptor.Length; offset += entrySize)
        {
            if (offset + entrySize > descriptor.Length)
                break;
            var code = string.Create(3,
                (descriptor[offset], descriptor[offset + 1], descriptor[offset + 2]),
                static (span, bytes) =>
                {
                    span[0] = (char)bytes.Item1;
                    span[1] = (char)bytes.Item2;
                    span[2] = (char)bytes.Item3;
                });
            result = result is null ? code : result + ", " + code;
        }
        return result;
    }

    internal readonly record struct ResolvedStreamInfo(
        byte StreamType,
        TsSupplementaryStreamType? SupplementaryStreamType,
        string? Language);

    private void CheckPts(int pid, PidState state, long pts, long fileOffset, byte streamId)
    {
        if (state.LastPts90k == long.MinValue)
            return;

        var delta = (pts - state.LastPts90k) / 90_000.0;
        var type = state.Summary.StreamType;
        var isVideo = type is { } videoType && TsStreamTypes.IsVideo(videoType) ||
            type is null && streamId is >= 0xE0 and <= 0xEF;
        var isAudio = type is { } audioType && TsStreamTypes.IsAudio(audioType, state.Summary.SupplementaryStreamType) ||
            type is null && streamId is >= 0xC0 and <= 0xDF;
        // 字幕和定时元数据可稀疏出现或按非播放顺序传输，不能套用音频的单调性与间隔规则。
        if (isAudio && delta < -0.001)
        {
            AddEvent(TsCheckSeverity.Error, TsCheckEventType.PtsBackward, pid, _packetIndex, fileOffset,
                TsCheckMessageCode.PtsBackward, [-delta], ptsToSeconds(pts), false);
        }
        else if ((isVideo || isAudio) && delta > TimestampJumpThresholdSeconds)
        {
            AddEvent(TsCheckSeverity.Error, TsCheckEventType.PtsJump, pid, _packetIndex, fileOffset,
                TsCheckMessageCode.PtsJump, [delta], ptsToSeconds(pts), false);
        }
        else if (delta > 2 && isAudio)
        {
            AddEvent(TsCheckSeverity.Warning, TsCheckEventType.StreamGap, pid, _packetIndex, fileOffset,
                TsCheckMessageCode.AudioGap, [delta], ptsToSeconds(pts), false);
        }
    }

    private void UpdateStreamClock(TsCheckPidSummary stream, long pts, long decodeTimestamp)
    {
        // PTS 差反映复用调度，不能单独证明音画错位；同时跟踪各轨道自己的时间戳步进。
        var pid = stream.Pid;
        if (stream.StreamType is not { } streamType ||
            !_streamPidPrograms.TryGetValue(pid, out var programNumber) ||
            !_programClocks.TryGetValue(programNumber, out var clock) ||
            !_result.Programs.TryGetValue(programNumber, out var program) ||
            !program.StreamDefinitions.ContainsKey(pid))
            return;

        if (TsStreamTypes.IsVideo(streamType))
        {
            if (clock.VideoPid >= 0 && clock.VideoPid != pid)
                return;
            clock.VideoTiming.Observe(decodeTimestamp);
            clock.VideoComposition90k = pts - decodeTimestamp;
            if (!clock.CompositionReferenceReady)
            {
                clock.MinimumVideoComposition90k = Math.Min(clock.MinimumVideoComposition90k, clock.VideoComposition90k);
                clock.MaximumVideoComposition90k = Math.Max(clock.MaximumVideoComposition90k, clock.VideoComposition90k);
            }
            if (clock.VideoPts90k != pts)
            {
                clock.VideoPid = pid;
                clock.VideoPts90k = pts;
                clock.VideoPtsPacketIndex = _packetIndex;
            }
        }
        else if (TsStreamTypes.IsAudio(streamType, stream.SupplementaryStreamType))
        {
            if (!clock.AudioSyncStates.TryGetValue(pid, out var audio))
            {
                audio = new AudioSyncState();
                clock.AudioSyncStates.Add(pid, audio);
            }
            audio.Timing.Observe(pts);
            if (audio.Pts90k != pts)
            {
                audio.Pts90k = pts;
                audio.PtsPacketIndex = _packetIndex;
            }
        }
    }

    private void CheckAvSyncAtPcr(int programNumber, long pcr, long fileOffset)
    {
        if (!_programClocks.TryGetValue(programNumber, out var clock) ||
            (clock.LastSyncSamplePcr90k != long.MinValue && pcr - clock.LastSyncSamplePcr90k < 90_000))
            return;

        var previousSample = clock.LastSyncSamplePacketIndex;
        clock.LastSyncSamplePcr90k = pcr;
        clock.LastSyncSamplePacketIndex = _packetIndex;
        var freshVideo = clock.VideoPtsPacketIndex >= previousSample && clock.VideoPtsPacketIndex >= 0;
        foreach (var (pid, audio) in clock.AudioSyncStates)
        {
            // 音轨开始较晚或提前结束时，只有同一采样区间内双方的新 PTS 才能用于比较。
            if (!freshVideo || audio.PtsPacketIndex < previousSample)
            {
                audio.ResetWindow();
                continue;
            }
            var clockDifference = audio.Timing.Deviation90k is { } audioDeviation &&
                                  clock.VideoTiming.Deviation90k is { } videoDeviation
                ? (long?)(audioDeviation - videoDeviation - clock.VideoCompositionDeviation90k) : null;
            if (audio.TryGetDrift(audio.Pts90k - clock.VideoPts90k, clockDifference, out var baseline, out var current))
                AddEvent(TsCheckSeverity.Warning, TsCheckEventType.AvSyncDrift, pid, _packetIndex, fileOffset,
                    TsCheckMessageCode.AvSyncDrift, [baseline / 90.0, current / 90.0, (current - baseline) / 90.0],
                    ptsToSeconds(pcr), false);
            if (audio.HasBaseline)
                clock.CompositionReferenceReady = true;
        }
    }

    private PidState GetPidState(int pid)
    {
        var state = _pidStateLookup[pid];
        if (state is not null)
            return state;

        var summary = new TsCheckPidSummary { Pid = pid };
        _result.Pids[pid] = summary;
        state = new PidState(summary);
        _pidStates[pid] = state;
        _pidStateLookup[pid] = state;
        return state;
    }

    private void AddEvent(
        TsCheckSeverity severity, TsCheckEventType type, int pid, long packetIndex,
        long fileOffset, TsCheckMessageCode messageCode, object[] messageArguments, double? timeSeconds, bool estimated,
        double? timelineTimeSeconds = null)
    {
        if (_options.InventoryOnly)
            return;

        // 其他异常会使候选边界失去可靠性，先按原始类别结算暂存的 CC 事件。
        if (_segmentReset is not null && severity != TsCheckSeverity.Info)
            FinishSegmentReset(confirmed: false);
        if (type.IsTransportDamage())
        {
            if (pid < 0 || pid == _timelineMediaPid || pid == _timelineReferencePcrPid ||
                _streamPidPrograms.TryGetValue(pid, out var timelineProgram) && timelineProgram == _timelineProgramNumber)
                _timelineClock.MarkDamage(packetIndex);
            if (pid < 0)
                _lastGlobalTransportDamagePacket = packetIndex;
            else
            {
                GetPidState(pid).LastTransportDamagePacket = packetIndex;
                if ((_streamPidPrograms.TryGetValue(pid, out var programNumber) ||
                     _pcrPidPrograms.TryGetValue(pid, out programNumber)) &&
                    _programClocks.TryGetValue(programNumber, out var clock))
                    clock.LastTransportDamagePacket = packetIndex;
            }
        }

        if (severity == TsCheckSeverity.Error)
            _errorCount++;
        else if (severity == TsCheckSeverity.Warning)
            _warningCount++;

        if (pid >= 0)
        {
            var summary = GetPidState(pid).Summary;
            if (severity == TsCheckSeverity.Error)
                summary.ErrorCount++;
            else if (severity == TsCheckSeverity.Warning)
                summary.WarningCount++;
        }
        else if (severity == TsCheckSeverity.Error)
        {
            _globalErrorCount++;
        }
        else if (severity == TsCheckSeverity.Warning)
        {
            _globalWarningCount++;
        }

        if (!HasFeature(TsStreamAnalyzeFeatures.DetailedEvents))
        {
            ReportProgress(null, force: false);
            return;
        }

        TsCheckEvent? item = null;
        var isNewEvent = false;
        var mergeKey = (severity, type, pid);
        if (type != TsCheckEventType.SegmentContinuityReset &&
            _lastMergeableEvents.TryGetValue(mergeKey, out var previous))
        {
            // 同一损坏区域内的各 PID 会交错出现。按“级别、类型、PID”分别记住最近事件，
            // 可跨过其他 PID 的行继续合并，避免连续 TEI 尾段被拆成上千条详情。
            if (packetIndex - previous.EndPacket <= 256)
            {
                previous.EndPacket = packetIndex;
                previous.Occurrences++;
                item = previous;
            }
        }

        if (item is null)
        {
            if (_result.Events.Count >= MaxStoredEvents)
            {
                _result.OmittedEventCount++;
                return;
            }

            item = new TsCheckEvent
            {
                Severity = severity,
                Type = type,
                Pid = pid,
                StartPacket = packetIndex,
                EndPacket = packetIndex,
                FileOffset = fileOffset,
                SourceTimeSeconds = timeSeconds is { } value
                    ? value + (_timelineOrigin90k == long.MinValue ? 0 : _timelineOrigin90k / 90_000.0)
                    : null,
                TimeSeconds = timeSeconds,
                TimelineTimeSeconds = timelineTimeSeconds ?? GetTimelineDisplayTime(),
                IsEstimatedTime = estimated,
                MessageCode = messageCode,
                MessageArguments = messageArguments
            };
            _result.Events.Add(item);
            _lastMergeableEvents[mergeKey] = item;
            isNewEvent = true;
        }

        // 暂存一个新事件，在下一次 10 Hz 进度回调中交给 UI，错误风暴也不会突破刷新上限。
        if (isNewEvent)
            _pendingProgressEvent ??= item;
        ReportProgress(null, force: false);
    }

    private void ReportProgress(TsCheckEvent? newEvent, bool force)
    {
        if (_progress is null)
            return;

        var elapsedTicks = _stopwatch.ElapsedTicks;
        if (!force && elapsedTicks - _lastProgressTicks < Stopwatch.Frequency / 10)
            return;

        _lastProgressTicks = elapsedTicks;
        var bytesScanned = _syncOffset < 0 ? 0 : Math.Min(_result.FileSize, _syncOffset + _packetIndex * PacketStride);
        _result.BytesScanned = bytesScanned;
        var progressEvent = newEvent ?? _pendingProgressEvent;
        _pendingProgressEvent = null;
        // PID 数量通常很少，每 100 ms 复制一次轻量快照可让摘要准确实时更新，且不暴露后台字典给 UI 线程。
        var pidSnapshot = new TsCheckPidProgress[_result.Pids.Count + (_globalErrorCount + _globalWarningCount > 0 ? 1 : 0)];
        var snapshotIndex = 0;
        if (_globalErrorCount + _globalWarningCount > 0)
        {
            pidSnapshot[snapshotIndex++] = new TsCheckPidProgress(
                -1, 0, _globalErrorCount, _globalWarningCount, null, null, null, null, null,
                false, false, true);
        }
        foreach (var pid in _result.Pids.Values)
        {
            pidSnapshot[snapshotIndex++] = new TsCheckPidProgress(
                pid.Pid, pid.PacketCount, pid.ErrorCount, pid.WarningCount, pid.ProgramNumber,
                pid.StreamType, pid.MpegAudioLayer, pid.SupplementaryStreamType, pid.Language,
                pid.IsPcrPid, pid.IsPmtPid, false);
        }
        _progress.Report(new TsCheckProgress(
            bytesScanned, _result.FileSize, _packetIndex, _errorCount, _warningCount,
            bytesScanned / Math.Max(0.001, _stopwatch.Elapsed.TotalSeconds), _stopwatch.Elapsed,
            pidSnapshot, progressEvent, _result.Timeline.ToArray()));
    }

    private void CompleteResult(long bytesScanned, bool cancelled)
    {
        CompleteTimeline();
        UpdatePidBitrates();
        _result.PacketCount = _packetIndex;
        _result.BytesScanned = Math.Min(_result.FileSize, bytesScanned);
        _result.Elapsed = _stopwatch.Elapsed;
        _result.WasCancelled = cancelled;
        _result.TotalErrorCount = _errorCount;
        _result.TotalWarningCount = _warningCount;
        _result.GlobalErrorCount = _globalErrorCount;
        _result.GlobalWarningCount = _globalWarningCount;
    }

    private void UpdateTimeline(int pid, long pcr90k, bool discontinuity)
    {
        // 码率以首个已确认的节目 PCR 为参考时钟，避免多个节目交错 PCR 导致时间轴来回跳动。
        if (_timelineReferencePcrPid < 0)
        {
            if (!_pcrPidPrograms.ContainsKey(pid))
                return;
            _timelineReferencePcrPid = pid;
            _result.TimelineReferencePcrPid = pid;
            StartTimeline(pcr90k);
            return;
        }
        if (pid != _timelineReferencePcrPid || !_timelineStarted)
            return;

        if (_timelineClock.TryAdvance(pcr90k, _packetIndex, discontinuity,
                _timelineSecondsPerPacket, out var interval))
            ApplyTimelineInterval(interval);
    }

    private void SelectTimelineMedia(TsCheckProgramSummary program)
    {
        var selected = -1;
        if (program.PcrPid == _timelineReferencePcrPid)
        {
            // Streams 保留已见 PID，当前 PMT 的轨道以 StreamDefinitions 为准。
            foreach (var streamPid in program.StreamDefinitions.Keys)
            {
                var type = program.Streams[streamPid];
                if (TsStreamTypes.IsVideo(type))
                {
                    selected = streamPid;
                    break;
                }
                if (selected < 0 && TsStreamTypes.IsAudio(type, _pidStates[streamPid].Summary.SupplementaryStreamType))
                    selected = streamPid;
            }
        }
        if (selected == _timelineMediaPid)
            return;
        _timelineMediaPid = selected;
        _timelineClock.ResetMedia();
    }

    private void ApplyTimelineInterval(TsTimelineClock.Interval interval)
    {
        _result.TimelineUsesEstimatedClock |= interval.Estimated;
        _result.TimelineUsesMediaClock |= interval.MediaClock;
        _result.TimelineClockUnreliable |= interval.Unreliable;
        if (interval.Seconds > 0 && _timelineIntervalPacketCount > 0)
        {
            var secondsPerPacket = interval.Seconds / _timelineIntervalPacketCount;
            _timelineSecondsPerPacket = _timelineSecondsPerPacket <= 0 ? secondsPerPacket
                : _timelineSecondsPerPacket * 0.875 + secondsPerPacket * 0.125;
        }
        AppendTimelineInterval(interval.Seconds);
        _timelineLastDisplaySeconds += Math.Max(0, interval.Seconds);
        if (interval.Break)
            _timelineSegment++;
    }

    private void AppendTimelineInterval(double intervalDuration)
    {
        if (intervalDuration <= 0)
        {
            ResetTimelineIntervalCounters();
            return;
        }

        var cursor = _timelineLastDisplaySeconds;
        var intervalEnd = cursor + intervalDuration;
        while (cursor < intervalEnd)
        {
            var bucketEnd = _timelineBucketStartSeconds + _timelineBucketDurationSeconds;
            var overlap = Math.Min(intervalEnd, bucketEnd) - cursor;
            if (overlap <= 0)
                break;

            var ratio = overlap / intervalDuration;
            _timelineBucketPacketCount += _timelineIntervalPacketCount * ratio;
            _timelineBucketAvPayloadBytes += _timelineIntervalAvPayloadBytes * ratio;
            foreach (var state in _pidStates.Values)
                state.TimelineBucketPacketCount += state.TimelineIntervalPacketCount * ratio;

            cursor += overlap;
            if (cursor >= bucketEnd - 0.000_001)
                SealTimelineBucket(_timelineBucketDurationSeconds);
        }

        ResetTimelineIntervalCounters();
    }

    private void StartTimeline(long pcr90k)
    {
        _timelineStarted = true;
        // 多节目可共用 PCR PID，固定使用首个匹配节目，避免后续 PMT 覆盖映射后混入另一节目的 DTS。
        foreach (var program in _result.Programs.Values)
        {
            if (program.PcrPid != _timelineReferencePcrPid)
                continue;
            _timelineProgramNumber = program.ProgramNumber;
            SelectTimelineMedia(program);
            break;
        }
        _timelineClock.Start(pcr90k, _packetIndex);
        _timelineLastDisplaySeconds = 0;
        _timelineBucketStartSeconds = 0;
        ResetTimelineCounters();
    }

    private void CompleteTimeline()
    {
        if (!_timelineStarted)
            return;
        ApplyTimelineInterval(_timelineClock.Finish(_packetIndex - 1, _timelineSecondsPerPacket));
        FlushTimelineBucket(_timelineLastDisplaySeconds - _timelineBucketStartSeconds);
        ResetTimelineIntervalCounters();
        _timelineStarted = false;
    }

    private void FlushTimelineBucket(double durationSeconds)
    {
        if (durationSeconds <= 0 || _timelineBucketPacketCount <= 0)
            return;
        SealTimelineBucket(durationSeconds);
    }

    private void SealTimelineBucket(double durationSeconds)
    {
        var sampleCount = 0;
        foreach (var state in _pidStates.Values)
        {
            if (state.TimelineBucketPacketCount > 0)
                sampleCount++;
        }

        var samples = new TsCheckTimelinePidSample[sampleCount];
        var index = 0;
        foreach (var state in _pidStates.Values)
        {
            if (state.TimelineBucketPacketCount > 0)
            {
                samples[index++] = new TsCheckTimelinePidSample(
                    state.Summary.Pid, state.TimelineBucketPacketCount);
            }
            state.TimelineBucketPacketCount = 0;
        }
        Array.Sort(samples, static (left, right) => left.Pid.CompareTo(right.Pid));

        _result.Timeline.Add(new TsCheckTimelineBucket
        {
            StartSeconds = _timelineBucketStartSeconds,
            DurationSeconds = durationSeconds,
            TotalPacketCount = _timelineBucketPacketCount,
            AvPayloadBytes = _timelineBucketAvPayloadBytes,
            Segment = _timelineSegment,
            Pids = samples
        });
        _timelineBucketStartSeconds += durationSeconds;
        _timelineBucketPacketCount = 0;
        _timelineBucketAvPayloadBytes = 0;

        if (_result.Timeline.Count >= _timelineCompactionThreshold)
            CompactTimeline();
    }

    private void CompactTimeline()
    {
        var source = _result.Timeline;
        var compacted = new List<TsCheckTimelineBucket>((source.Count + 1) / 2);
        for (var index = 0; index < source.Count;)
        {
            var first = source[index++];
            if (index < source.Count && source[index].Segment == first.Segment)
            {
                compacted.Add(MergeTimelineBuckets(first, source[index++]));
            }
            else
            {
                compacted.Add(first);
            }
        }

        source.Clear();
        source.AddRange(compacted);
        _timelineBucketDurationSeconds *= 2;
        // 如果异常分段过多导致本轮无法充分压缩，推迟下一轮，避免每增加一个桶都重复整理。
        _timelineCompactionThreshold = source.Count < MaxTimelineBuckets
            ? MaxTimelineBuckets
            : source.Count + MaxTimelineBuckets;
    }

    private static TsCheckTimelineBucket MergeTimelineBuckets(
        TsCheckTimelineBucket first, TsCheckTimelineBucket second)
    {
        var merged = new TsCheckTimelinePidSample[first.Pids.Length + second.Pids.Length];
        var firstIndex = 0;
        var secondIndex = 0;
        var outputIndex = 0;
        while (firstIndex < first.Pids.Length || secondIndex < second.Pids.Length)
        {
            if (secondIndex >= second.Pids.Length ||
                firstIndex < first.Pids.Length && first.Pids[firstIndex].Pid < second.Pids[secondIndex].Pid)
            {
                merged[outputIndex++] = first.Pids[firstIndex++];
            }
            else if (firstIndex >= first.Pids.Length ||
                     second.Pids[secondIndex].Pid < first.Pids[firstIndex].Pid)
            {
                merged[outputIndex++] = second.Pids[secondIndex++];
            }
            else
            {
                merged[outputIndex++] = new TsCheckTimelinePidSample(
                    first.Pids[firstIndex].Pid,
                    first.Pids[firstIndex].PacketCount + second.Pids[secondIndex].PacketCount);
                firstIndex++;
                secondIndex++;
            }
        }
        if (outputIndex != merged.Length)
            Array.Resize(ref merged, outputIndex);

        return new TsCheckTimelineBucket
        {
            StartSeconds = first.StartSeconds,
            DurationSeconds = first.DurationSeconds + second.DurationSeconds,
            TotalPacketCount = first.TotalPacketCount + second.TotalPacketCount,
            AvPayloadBytes = first.AvPayloadBytes + second.AvPayloadBytes,
            Segment = first.Segment,
            Pids = merged
        };
    }

    private double? GetTimelineDisplayTime()
    {
        if (!_timelineStarted)
            return null;
        var pendingDuration = _timelineSecondsPerPacket > 0
            ? _timelineIntervalPacketCount * _timelineSecondsPerPacket
            : 0;
        return _timelineLastDisplaySeconds + pendingDuration;
    }

    private void ResetTimelineCounters()
    {
        _timelineBucketPacketCount = 0;
        _timelineBucketAvPayloadBytes = 0;
        foreach (var state in _pidStates.Values)
            state.TimelineBucketPacketCount = 0;
        ResetTimelineIntervalCounters();
    }

    private void ResetTimelineIntervalCounters()
    {
        _timelineIntervalPacketCount = 0;
        _timelineIntervalAvPayloadBytes = 0;
        foreach (var state in _pidStates.Values)
            state.TimelineIntervalPacketCount = 0;
    }

    private bool HasFeature(TsStreamAnalyzeFeatures features) =>
        (_options.Features & features) != 0;

    private void ValidateCompletedScan(long fileSize)
    {
        // 完整扫描后再判断结构性缺失，避免在 PAT/PMT 尚未出现时提前误报。
        if (_result.Programs.Count == 0)
        {
            AddEvent(TsCheckSeverity.Error, TsCheckEventType.MissingProgramTable, 0, _packetIndex,
                fileSize, TsCheckMessageCode.MissingPat, [], GetEstimatedTime(), true);
            return;
        }

        foreach (var program in _result.Programs.Values)
        {
            if (program.Streams.Count == 0)
            {
                AddEvent(TsCheckSeverity.Error, TsCheckEventType.MissingProgramTable, program.PmtPid, _packetIndex,
                    fileSize, TsCheckMessageCode.MissingPmt, [program.ProgramNumber], GetEstimatedTime(), true);
                continue;
            }

            if (program.PcrPid >= 0 &&
                (!_pidStates.TryGetValue(program.PcrPid, out var pcrState) || pcrState.LastPcr90k == long.MinValue))
            {
                AddEvent(TsCheckSeverity.Warning, TsCheckEventType.MissingPcr, program.PcrPid, _packetIndex,
                    fileSize, TsCheckMessageCode.MissingPcr, [program.ProgramNumber], GetEstimatedTime(), true);
            }

            foreach (var stream in program.Streams)
            {
                if (!TsStreamTypes.IsVideo(stream.Value) && !TsStreamTypes.IsAudio(stream.Value))
                    continue;
                if (_pidStates.TryGetValue(stream.Key, out var state) &&
                    state.Summary.PayloadPacketCount > 0 && state.LastPts90k == long.MinValue)
                {
                    AddEvent(TsCheckSeverity.Warning, TsCheckEventType.MissingTimestamp, stream.Key, _packetIndex,
                        fileSize, TsCheckMessageCode.MissingTimestamp, [], GetEstimatedTime(), true);
                }
            }
        }
    }

    private double? GetPacketEventTime(PidState state)
    {
        var pid = state.Summary.Pid;
        int programNumber;
        var hasProgram = _streamPidPrograms.TryGetValue(pid, out programNumber) ||
                         _pcrPidPrograms.TryGetValue(pid, out programNumber);
        if (!hasProgram && state.Summary.IsPmtPid && state.Summary.ProgramNumber is { } pmtProgram)
        {
            programNumber = pmtProgram;
            hasProgram = true;
        }
        if (hasProgram &&
            _result.Programs.TryGetValue(programNumber, out var program) &&
            _pidStates.TryGetValue(program.PcrPid, out var pcrState) &&
            pcrState.LastPcr90k != long.MinValue)
        {
            return ptsToSeconds(pcrState.LastPcr90k);
        }

        // PAT 等全局 PID 没有所属节目，使用文件中最近的 PCR 保持包级事件时间单调。
        if (_lastKnownPcr90k != long.MinValue)
            return ptsToSeconds(_lastKnownPcr90k);
        if (state.LastPts90k != long.MinValue)
            return ptsToSeconds(state.LastPts90k);
        return GetEstimatedTime();
    }

    private double? GetEstimatedTime()
    {
        var clock = _lastKnownPcr90k != long.MinValue ? _lastKnownPcr90k : _lastKnownClock90k;
        return clock == long.MinValue ? null : ptsToSeconds(clock);
    }

    private double ptsToSeconds(long value) => _timelineOrigin90k == long.MinValue
        ? value / 90_000.0
        : Math.Max(0, (value - _timelineOrigin90k) / 90_000.0);

    private void SetTimelineOrigin(long value)
    {
        if (_timelineOrigin90k == long.MinValue)
            _timelineOrigin90k = value;
    }

    private static bool HasValidPsiCrc(ReadOnlySpan<byte> section)
    {
        uint crc = uint.MaxValue;
        foreach (var value in section)
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return crc == 0;
    }

    private sealed class PidState(TsCheckPidSummary summary)
    {
        public TsCheckPidSummary Summary { get; } = summary;
        public bool HasContinuity;
        public int LastContinuityCounter;
        // -2 等待当前候选的首包，-1 未参与；非负数为已核对的首包索引。
        public long SegmentResetPacket = -1;
        public long SegmentResetPayloadCount;
        public byte[] LastPsiSection = [];
        public long LastDecodeTimestamp90k = long.MinValue;
        public long DecodeInterval90k;
        public int StableDecodeIntervals;
        public byte[] LastPacketBody { get; } = new byte[PacketSize - 4];
        public long LastRawPcr = long.MinValue;
        public long PcrWrapOffset;
        public long LastPcr90k = long.MinValue;
        public long LastPcrPacketIndex = -1;
        public long LastTransportDamagePacket = -1;
        public long? LastPcrDecodeTimestamp;
        public TsPcrCadence PcrCadence { get; } = new();
        public long LastRawPts = long.MinValue;
        public long PtsWrapOffset;
        public long LastPts90k = long.MinValue;
        public long LastRawDts = long.MinValue;
        public long DtsWrapOffset;
        public long LastDts90k = long.MinValue;
        public byte[] PesHeader { get; } = new byte[64];
        public int PesHeaderLength;
        public bool PesActive;
        public long PesStartPacket;
        public long PesStartFileOffset;
        public int PesExpectedLength = -1;
        public long PesActualLength;
        public ulong PesPrefix;
        public int PesPrefixLength;
        public double? PesStartTimeSeconds;
        public byte[] MpegAudioProbeTail { get; } = new byte[3];
        public int MpegAudioProbeTailLength;
        public int MpegAudioProbeBytes;
        public int TimelineAvProgramCount;
        // 时间轴仅在 PCR 到达时汇总，逐包热路径只做整数累加，不创建采样对象。
        public long TimelineIntervalPacketCount;
        public double TimelineBucketPacketCount;

        public void ResetContinuity() => HasContinuity = false;

        public void ObserveDecodeTimestamp(long timestamp)
        {
            var interval = timestamp - LastDecodeTimestamp90k;
            if (LastDecodeTimestamp90k != long.MinValue && interval > 0 && interval <= 22_500)
            {
                StableDecodeIntervals = Math.Abs(interval - DecodeInterval90k) <= 90
                    ? Math.Min(StableDecodeIntervals + 1, 3) : 1;
                DecodeInterval90k = interval;
            }
            else
            {
                StableDecodeIntervals = 0;
            }
            LastDecodeTimestamp90k = timestamp;
        }

        public void DiscardUnreliablePayload()
        {
            // TEI 包不能作为下一包的连续性基线，也不能保留跨包 PES/音频探测的半成品；
            // 时间戳基线仍保留，使恢复后的可靠 PTS/PCR 若确有跳变仍能被正常报告。
            ResetContinuity();
            StableDecodeIntervals = 0;
            PesHeaderLength = 0;
            DiscardPes();
            MpegAudioProbeTailLength = 0;
        }

        public void ResetTimestamps()
        {
            LastDecodeTimestamp90k = long.MinValue;
            StableDecodeIntervals = 0;
            LastRawPcr = LastRawPts = LastRawDts = long.MinValue;
            LastPcr90k = LastPts90k = LastDts90k = long.MinValue;
            PcrWrapOffset = PtsWrapOffset = DtsWrapOffset = 0;
            LastPcrPacketIndex = -1;
            LastPcrDecodeTimestamp = null;
            PcrCadence.Reset();
            PesHeaderLength = 0;
            DiscardPes();
            MpegAudioProbeTailLength = 0;
        }

        public void DiscardPes()
        {
            PesActive = false;
            PesExpectedLength = -1;
            PesActualLength = 0;
            PesPrefix = 0;
            PesPrefixLength = 0;
            PesStartTimeSeconds = null;
        }
    }

    private sealed class ProgramClockState
    {
        public int VideoPid = -1;
        public long VideoPts90k = long.MinValue;
        public long VideoPtsPacketIndex = -1;
        public SyncTimestampCadence VideoTiming { get; } = new();
        public long VideoComposition90k;
        public long MinimumVideoComposition90k = long.MaxValue;
        public long MaximumVideoComposition90k = long.MinValue;
        public bool CompositionReferenceReady;
        public long VideoCompositionDeviation90k => CompositionReferenceReady
            ? VideoComposition90k - Math.Clamp(VideoComposition90k, MinimumVideoComposition90k, MaximumVideoComposition90k) : 0;
        public Dictionary<int, AudioSyncState> AudioSyncStates { get; } = [];
        public long LastSyncSamplePcr90k = long.MinValue;
        public long LastSyncSamplePacketIndex;
        public long LastTransportDamagePacket = -1;

        public void ResetSync()
        {
            VideoPts90k = long.MinValue;
            VideoPtsPacketIndex = -1;
            AudioSyncStates.Clear();
            VideoTiming.Reset();
            CompositionReferenceReady = false;
            MinimumVideoComposition90k = long.MaxValue;
            MaximumVideoComposition90k = long.MinValue;
            LastSyncSamplePcr90k = long.MinValue;
            LastSyncSamplePacketIndex = 0;
        }
    }

    private sealed class AudioSyncState
    {
        private readonly long[] _samples = new long[AvSyncWindowSize];
        private int _count;
        private int _next;
        private long? _baseline90k;
        private long? _baselineClockDifference90k;
        private int _direction;
        private int _consecutive;
        public long Pts90k = long.MinValue;
        public long PtsPacketIndex = -1;
        public SyncTimestampCadence Timing { get; } = new();
        public bool HasBaseline => _baseline90k.HasValue;

        public void ResetWindow()
        {
            _count = 0;
            _next = 0;
            _direction = 0;
            _consecutive = 0;
        }

        public bool TryGetDrift(long offset, long? clockDifference, out long baseline, out long median)
        {
            baseline = _baseline90k.GetValueOrDefault();
            median = 0;
            _samples[_next] = offset;
            _next = (_next + 1) % _samples.Length;
            if (_count < _samples.Length)
                _count++;

            if (_baseline90k.HasValue)
            {
                var drift = offset - baseline;
                var direction = Math.Abs(drift) >= AvDriftThreshold90k ? Math.Sign(drift) : 0;
                _consecutive = direction == 0 ? 0 : direction == _direction ? _consecutive + 1 : 1;
                _direction = direction;
            }
            if (_count < _samples.Length || _baseline90k.HasValue && _consecutive < AvSyncConfirmationSamples)
                return false;

            Span<long> sorted = stackalloc long[AvSyncWindowSize];
            _samples.CopyTo(sorted);
            sorted.Sort();
            median = sorted[AvSyncWindowSize / 2];
            if (!_baseline90k.HasValue)
            {
                _baseline90k = median;
                _baselineClockDifference90k = clockDifference;
                return false;
            }
            // 两条流的时间戳步进都未改变时，文件位置上的 PTS 差变化只是调度证据，不足以报告音画漂移。
            if (clockDifference is { } difference && _baselineClockDifference90k is { } reference &&
                (difference - reference) * _direction < AvDriftThreshold90k)
                return false;
            // 连续同向变化由中位数确认。以确认后的偏移为新基线，同一音轨的持续错位只提示一次。
            if ((median - baseline) * _direction < AvDriftThreshold90k)
                return false;
            _baseline90k = median;
            _baselineClockDifference90k = clockDifference;
            _consecutive = 0;
            return true;
        }
    }

    // 只在 PES 时间戳到达时维护固定状态，不按文件位置配对音视频，也不缓存或解码 ES。
    private sealed class SyncTimestampCadence
    {
        private long _previous = long.MinValue;
        private long _minimum = long.MaxValue;
        private long _maximum;
        private int _stableIntervals;
        private long _origin;
        private long _intervals;
        private bool _unreliable;

        public long? Deviation90k
        {
            get
            {
                if (_unreliable || _stableIntervals < 4)
                    return null;
                var elapsed = _previous - _origin;
                // 保留参考区间，容纳分数帧率等情况下正常的 tick 取整，不把小数误差累计为漂移。
                return elapsed - Math.Clamp(elapsed, _minimum * _intervals, _maximum * _intervals);
            }
        }

        public void Observe(long timestamp)
        {
            if (timestamp == _previous || _unreliable)
                return;
            if (_previous == long.MinValue)
            {
                _previous = timestamp;
                return;
            }
            var interval = timestamp - _previous;
            _previous = timestamp;
            if (interval <= 0)
            {
                // 没有 DTS 的重排序画面不能建立可靠步进参考，继续沿用原来的偏移检查。
                _unreliable = true;
                return;
            }
            if (_stableIntervals >= 4)
            {
                _intervals++;
                return;
            }
            var minimum = Math.Min(_minimum, interval);
            var maximum = Math.Max(_maximum, interval);
            if (maximum - minimum > 90)
            {
                _minimum = _maximum = interval;
                _stableIntervals = 1;
                return;
            }
            _minimum = minimum;
            _maximum = maximum;
            _stableIntervals++;
            _origin = timestamp;
        }

        public void Reset()
        {
            _previous = long.MinValue;
            _minimum = long.MaxValue;
            _maximum = _stableIntervals = 0;
            _origin = _intervals = 0;
            _unreliable = false;
        }
    }

}
