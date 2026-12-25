using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.TransportStream.Analysis;

public enum TsCheckSeverity
{
    Info,
    Warning,
    Error
}

public enum TsCheckVerdict
{
    Pass,
    Warning,
    Error,
    Incomplete
}

public enum TsCheckEventType
{
    SyncLoss,
    TrailingBytes,
    TransportError,
    ContinuityGap,
    PesSizeMismatch,
    DuplicatePacket,
    ConflictingDuplicate,
    PsiCrcError,
    PsiMalformed,
    PcrBackward,
    PcrJump,
    PcrGap,
    PtsBackward,
    PtsJump,
    DtsBackward,
    DtsAfterPts,
    AvSyncDrift,
    StreamGap,
    MissingProgramTable,
    MissingPcr,
    MissingTimestamp,
    InvalidPacketHeader,
    SegmentContinuityReset
}

public static class TsCheckEventTypeExtensions
{
    /// <summary>传输层损坏：失步、传输错误、计数不连续、冲突重复包或包头无效。其后的时间戳不能作为可靠依据。</summary>
    public static bool IsTransportDamage(this TsCheckEventType type) =>
        type is TsCheckEventType.ContinuityGap or TsCheckEventType.ConflictingDuplicate or
            TsCheckEventType.TransportError or TsCheckEventType.SyncLoss or TsCheckEventType.InvalidPacketHeader;
}

public enum TsCheckMessageCode
{
    NoSync,
    TrailingBytes,
    SyncRecovered,
    TransportError,
    InvalidAdaptationLength,
    DuplicatePacket,
    ConflictingDuplicate,
    ContinuityGap,
    PesSizeMismatch,
    PcrBackward,
    PcrJump,
    PcrGap,
    PsiCrcError,
    PmtInfoLength,
    DtsBackward,
    DtsAfterPts,
    PtsBackward,
    PtsJump,
    AudioGap,
    AvSyncDrift,
    SyncLostAtEnd,
    MissingPat,
    MissingPmt,
    MissingPcr,
    MissingTimestamp,
    InvalidAdaptationControl,
    SegmentContinuityReset
}

public enum TsMpegAudioLayer
{
    LayerI,
    LayerII,
    LayerIII
}

public enum TsSupplementaryStreamType
{
    DvbSubtitle,
    DvbTeletext,
    AribCaption,
    Ac4,
    Opus,
    Smpte302M,
    Dra,
    SmpteKlv,
    Smpte2038,
    TimedId3
}

public sealed class TsCheckEvent
{
    public required TsCheckSeverity Severity { get; init; }
    public required TsCheckEventType Type { get; init; }
    public required int Pid { get; init; }
    public required long StartPacket { get; init; }
    public long EndPacket { get; set; }
    public required long FileOffset { get; init; }
    public double? SourceTimeSeconds { get; init; }
    public double? TimeSeconds { get; init; }
    public double? TimelineTimeSeconds { get; init; }
    public bool IsEstimatedTime { get; init; }
    public required TsCheckMessageCode MessageCode { get; init; }
    public object[] MessageArguments { get; init; } = [];
    public int Occurrences { get; set; } = 1;

    public string PidText => Pid >= 0 ? $"0x{Pid:X4}" : "-";

    public static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}";
    }
}

public sealed class TsCheckPidSummary
{
    public required int Pid { get; init; }
    public long PacketCount { get; set; }
    public double Bitrate { get; set; }
    public long PayloadPacketCount { get; set; }
    public long ScrambledPayloadPacketCount { get; set; }
    public long ContinuityErrors { get; set; }
    public long TransportErrors { get; set; }
    public long PesSizeErrors { get; set; }
    public long DuplicatePackets { get; set; }
    public int ErrorCount { get; set; }
    public int WarningCount { get; set; }
    public byte? StreamType { get; set; }
    public TsMpegAudioLayer? MpegAudioLayer { get; set; }
    public TsSupplementaryStreamType? SupplementaryStreamType { get; set; }
    public string? Language { get; set; }
    public int? ProgramNumber { get; set; }
    public bool IsPcrPid { get; set; }
    public bool IsPmtPid { get; set; }
    public string PidText => $"0x{Pid:X4}";
}

public sealed class TsCheckProgramSummary
{
    public required int ProgramNumber { get; init; }
    public required int PmtPid { get; set; }
    public int PcrPid { get; set; } = -1;
    public byte PmtVersion { get; set; }
    public byte[] ProgramDescriptors { get; set; } = [];
    public Dictionary<int, byte> Streams { get; } = [];
    public Dictionary<int, TsStreamDefinition> StreamDefinitions { get; } = [];

    /// <summary>该 PID 是本节目的 PMT、PCR 或 PMT 列出的流。</summary>
    public bool Uses(int pid) => pid == PmtPid || pid == PcrPid && pid != 0x1FFF || StreamDefinitions.ContainsKey(pid);

    /// <summary>当前 PMT 中的视频流 PID，按数值排序。</summary>
    public int[] GetVideoPids() =>
        StreamDefinitions.Where(item => item.Value.IsVideo).Select(item => item.Key).Order().ToArray();

    /// <summary>当前 PMT 中的音频流 PID（含 DVB 私有流按 descriptor 识别的音频），按数值排序。</summary>
    public int[] GetAudioPids() =>
        StreamDefinitions.Where(item => item.Value.IsAudio).Select(item => item.Key).Order().ToArray();
}

public sealed class TsServiceSummary
{
    public required int ServiceId { get; init; }
    public string ServiceName { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    public byte ServiceType { get; set; }
    public byte SdtVersion { get; set; }
    public int OriginalNetworkId { get; set; }
    public bool EitSchedule { get; set; }
    public bool EitPresentFollowing { get; set; }
    public byte RunningStatus { get; set; }
    public bool FreeCaMode { get; set; }
    public byte[] Descriptors { get; set; } = [];
}

public sealed class TsStreamDefinition
{
    /// <summary>PMT 中的原始 stream_type。</summary>
    public required byte StreamType { get; init; }
    public byte[] Descriptors { get; init; } = [];

    /// <summary>结合 descriptor 还原的流类型（如 DVB 私有流 0x06 加 AC-3 descriptor 为 0x81）；为 null 时按原始类型判断。</summary>
    public byte? ResolvedStreamType { get; init; }

    /// <summary>由 descriptor 识别的补充类型（如 AC-4、DRA）。</summary>
    public TsSupplementaryStreamType? SupplementaryStreamType { get; init; }

    public bool IsVideo => TsStreamTypes.IsVideo(ResolvedStreamType ?? StreamType);

    public bool IsAudio => TsStreamTypes.IsAudio(ResolvedStreamType ?? StreamType, SupplementaryStreamType);

    public bool IsSubtitle => StreamType is TsStreamTypes.HdmvPgsSubtitle or TsStreamTypes.HdmvTextSubtitle ||
        SupplementaryStreamType is TsSupplementaryStreamType.DvbSubtitle or TsSupplementaryStreamType.DvbTeletext or
            TsSupplementaryStreamType.AribCaption;

    internal bool CountsAsAvPayload { get; init; }
}

public sealed class TsCheckResult
{
    public required string FilePath { get; init; }
    // 文件扫描在构造时已知长度；增量检测会话在收尾时按实际累计写入字节数补齐，因此可写。
    public required long FileSize { get; set; }
    public int TransportStreamId { get; set; } = 1;
    public byte PatVersion { get; set; }
    public long SyncOffset { get; set; }
    public int PacketSize { get; set; } = TsPacket.Size;
    public TsPacketLayout PacketLayout => TsPacketLayout.FromPacketOffset(PacketSize, SyncOffset);
    public long PacketCount { get; set; }
    public long BytesScanned { get; set; }
    public TimeSpan Elapsed { get; set; }
    public bool WasCancelled { get; set; }
    public long OmittedEventCount { get; set; }
    public int TotalErrorCount { get; set; }
    public int TotalWarningCount { get; set; }
    public int GlobalErrorCount { get; set; }
    public int GlobalWarningCount { get; set; }
    public List<TsCheckEvent> Events { get; } = [];
    public List<TsCheckTimelineBucket> Timeline { get; } = [];
    public Dictionary<int, TsCheckPidSummary> Pids { get; } = [];
    public Dictionary<int, TsCheckProgramSummary> Programs { get; } = [];
    public Dictionary<int, TsServiceSummary> Services { get; } = [];
    public TsBroadcastTimeAnchor? FirstBroadcastTime { get; set; }
    public TsBroadcastTimeAnchor? LastBroadcastTime { get; set; }
    public int TimelineReferencePcrPid { get; set; } = -1;
    public bool TimelineUsesEstimatedClock { get; set; }
    // 图表参考同节目 DTS 估算横轴，源时间戳保持不变。
    public bool TimelineUsesMediaClock { get; set; }
    // 缺少可靠时钟的区间按段展示，不增加错误或警告计数。
    public bool TimelineClockUnreliable { get; set; }
    // 仅表示 PCR 相邻样本相对稳定包速率存在明显偏差，不代表所有时钟不连续都可修复。
    public bool TimelineHasRepairCandidate { get; set; }
    public int ErrorCount => TotalErrorCount;
    public int WarningCount => TotalWarningCount;
    public TsCheckVerdict Verdict => WasCancelled
        ? TsCheckVerdict.Incomplete
        : ErrorCount > 0
            ? TsCheckVerdict.Error
            : WarningCount > 0
                ? TsCheckVerdict.Warning
                : TsCheckVerdict.Pass;
}

public readonly record struct TsBroadcastTimeAnchor(
    DateTimeOffset UtcTime,
    long Clock90k,
    long PacketIndex,
    long FileOffset,
    int ProgramNumber = -1);

public readonly record struct TsCheckTimelinePidSample(int Pid, double PacketCount);

public sealed class TsCheckTimelineBucket
{
    private const int TransportPacketBits = 188 * 8;

    public required double StartSeconds { get; init; }
    public required double DurationSeconds { get; init; }
    public required double TotalPacketCount { get; init; }
    public double AvPayloadBytes { get; init; }
    public required int Segment { get; init; }
    public TsCheckTimelinePidSample[] Pids { get; init; } = [];
    public double EndSeconds => StartSeconds + DurationSeconds;
    public double TotalBitrate => DurationSeconds > 0
        ? TotalPacketCount * TransportPacketBits / DurationSeconds
        : 0;

    public double AvPayloadBitrate => DurationSeconds > 0 ? AvPayloadBytes * 8 / DurationSeconds : 0;

    public double GetPidBitrate(int pid)
    {
        if (DurationSeconds <= 0)
            return 0;
        // 每个桶的 PID 采样已排序，绘图时使用二分查找，避免长时间轴反复线性扫描全部 PID。
        var low = 0;
        var high = Pids.Length - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var sample = Pids[middle];
            if (sample.Pid == pid)
                return sample.PacketCount * TransportPacketBits / DurationSeconds;
            if (sample.Pid < pid)
                low = middle + 1;
            else
                high = middle - 1;
        }
        return 0;
    }
}

public sealed class TsStreamAnalyzeOptions
{
    public const long StandardProbeBytes = 20L * 1024 * 1024;

    public bool InventoryOnly { get; init; }
    public bool IncludeServiceMetadata { get; init; }
    public long MinimumBytes { get; init; }
    public long MaxBytes { get; init; } = long.MaxValue;
    public int StablePacketCount { get; init; } = 8_192;
    public TsStreamAnalyzeFeatures Features { get; init; } = TsStreamAnalyzeFeatures.Default;

    /// <summary>
    /// 每处理完一批读取的数据后调用，参数是到目前为止的结果（只含已扫描部分，节目表仅含已通过校验的版本）；
    /// 返回 true 时按已扫描的部分提前结束，与清单稳定后的提前结束相同。只用于按流扫描，不用于增量检测会话。
    /// </summary>
    public Func<TsCheckResult, bool>? StopWhen { get; init; }
}

[Flags]
public enum TsStreamAnalyzeFeatures
{
    None = 0,
    ContinuityValidation = 1 << 0,
    TimestampValidation = 1 << 1,
    AvSyncValidation = 1 << 2,
    DetailedEvents = 1 << 3,
    Timeline = 1 << 4,
    PesSizeValidation = 1 << 5,
    BroadcastClock = 1 << 6,
    Bitrate = 1 << 7,
    Default = ContinuityValidation | TimestampValidation | AvSyncValidation | DetailedEvents | Timeline |
              PesSizeValidation | BroadcastClock | Bitrate
}

public readonly record struct TsCheckPidProgress(
    int Pid,
    long PacketCount,
    int ErrorCount,
    int WarningCount,
    int? ProgramNumber,
    byte? StreamType,
    TsMpegAudioLayer? MpegAudioLayer,
    TsSupplementaryStreamType? SupplementaryStreamType,
    string? Language,
    bool IsPcrPid,
    bool IsPmtPid,
    bool IsGlobal);

public readonly record struct TsCheckProgress(
    long BytesScanned,
    long FileSize,
    long PacketCount,
    int ErrorCount,
    int WarningCount,
    double BytesPerSecond,
    TimeSpan Elapsed,
    TsCheckPidProgress[] Pids,
    TsCheckEvent? NewEvent,
    TsCheckTimelineBucket[] Timeline)
{
    public double Percent => FileSize > 0 ? BytesScanned * 100.0 / FileSize : 0;
}

public static class TsStreamTypes
{
    // MPEG-TS PMT 的 stream_type 常量；0x80 以上多为厂商或光盘私有分配，需结合规范/描述符理解。
    public const byte Mpeg1Video = 0x01;
    public const byte Mpeg2Video = 0x02;
    public const byte Mpeg1Audio = 0x03;
    public const byte Mpeg2Audio = 0x04;
    public const byte PrivateSection = 0x05;
    public const byte PrivateData = 0x06;
    public const byte Aac = 0x0F;
    public const byte Mpeg4Video = 0x10;
    public const byte AacLatm = 0x11;
    public const byte Mpeg4Systems = 0x12;
    public const byte Mpeg4SystemsSection = 0x13;
    public const byte Metadata = 0x15;
    public const byte H264 = 0x1B;
    public const byte Mpeg4Audio = 0x1C;
    public const byte Mvc = 0x20;
    public const byte Jpeg2000 = 0x21;
    public const byte Hevc = 0x24;
    public const byte JpegXs = 0x32;
    public const byte Vvc = 0x33;
    public const byte Lcevc = 0x36;
    public const byte Cavs = 0x42;
    public const byte BluRayPcm = 0x80;
    public const byte Ac3 = 0x81;
    public const byte Dts = 0x82;
    public const byte TrueHd = 0x83;
    public const byte Eac3 = 0x84;
    public const byte DtsHd = 0x85;
    public const byte DtsHdMaster = 0x86;
    public const byte Eac3Atsc = 0x87;
    public const byte Eac3Secondary = 0xA1;
    public const byte DtsExpressSecondary = 0xA2;
    public const byte HdmvPgsSubtitle = 0x90;
    public const byte HdmvTextSubtitle = 0x92;
    public const byte Dirac = 0xD1;
    public const byte Avs2 = 0xD2;
    public const byte Avs3 = 0xD4;
    public const byte Av3a = 0xD5;
    public const byte Vc1 = 0xEA;

    public static bool IsVideo(byte streamType) => streamType is
        Mpeg1Video or Mpeg2Video or Mpeg4Video or H264 or Mvc or Jpeg2000 or Hevc or
        JpegXs or Vvc or Lcevc or Cavs or Dirac or Avs2 or Avs3 or Vc1;

    public static bool IsAudio(byte streamType, TsSupplementaryStreamType? supplementaryStreamType = null) =>
        supplementaryStreamType is TsSupplementaryStreamType.Ac4 or TsSupplementaryStreamType.Opus or
            TsSupplementaryStreamType.Smpte302M or TsSupplementaryStreamType.Dra || streamType is
        Mpeg1Audio or Mpeg2Audio or Aac or AacLatm or Mpeg4Audio or BluRayPcm or Ac3 or
        Dts or TrueHd or Eac3 or DtsHd or DtsHdMaster or Eac3Atsc or Eac3Secondary or
        DtsExpressSecondary or Av3a;

}
