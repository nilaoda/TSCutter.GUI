using System;
using System.Collections.Generic;
using TSCutter.Core.TransportStream.Analysis;

namespace TSCutter.Core.TransportStream.Processing;

public enum TsRemuxOutputMode
{
    Compact,
    PreservePacketCount
}

public enum TsRemuxTransferCharacteristic : byte
{
    Bt709 = 1,
    Bt601 = 6,
    Srgb = 13,
    Pq = 16,
    Hlg = 18
}

/// <summary>写入 PMT 的编码声明；AC-3 与 E-AC-3 使用 DVB 私有流及对应描述符。</summary>
public enum TsRemuxStreamCodec : byte
{
    Mpeg1Video = TsStreamTypes.Mpeg1Video,
    Mpeg2Video = TsStreamTypes.Mpeg2Video,
    Mpeg4Video = TsStreamTypes.Mpeg4Video,
    H264 = TsStreamTypes.H264,
    Hevc = TsStreamTypes.Hevc,
    Cavs = TsStreamTypes.Cavs,
    Avs2 = TsStreamTypes.Avs2,
    Avs3 = TsStreamTypes.Avs3,
    Mpeg1Audio = TsStreamTypes.Mpeg1Audio,
    Mpeg2Audio = TsStreamTypes.Mpeg2Audio,
    Aac = TsStreamTypes.Aac,
    AacLatm = TsStreamTypes.AacLatm,
    Ac3 = TsStreamTypes.Ac3,
    Eac3 = TsStreamTypes.Eac3Atsc,
    Dts = TsStreamTypes.Dts,
    Av3a = TsStreamTypes.Av3a,
    // 以下值仅标识编辑选项。两种字幕均写为私有 PES，具体格式由描述符区分。
    DvbSubtitle = 0x59,
    DvbTeletext = 0x56
}

/// <summary>DVB 字幕的合成页和辅助页。图文电视使用杂志号及 BCD 页码。</summary>
public readonly record struct TsRemuxSubtitlePage(ushort PageId, ushort AncillaryPageId);

public enum TsRemuxErrorCode
{
    SameFile,
    SyncLost,
    NoServiceSelected,
    NoTrackSelected,
    InvalidServiceId,
    InvalidPid,
    DuplicateServiceId,
    DuplicatePid,
    SharedPmtPid,
    InvalidLanguage,
    MissingProgram,
    EncryptedServiceUnsupported,
    PatTooLarge,
    PmtTooLarge,
    SdtTooLarge,
    MetadataRequiresServiceInformationSlots,
    /// <summary>输出中有轨道或节目表占用 SDT 的 PID，无法写入节目名称等服务信息。</summary>
    ServiceInformationPidInUse,
    PreserveEpgRequiresUnchangedServices,
    InsufficientPsiPacketSlots,
    InvalidTransferCharacteristic,
    ConflictingTransferCharacteristics,
    TransferCharacteristicRewriteFailed,
    ProgramTableChanged,
    InvalidStreamCodec,
    InvalidStreamDescriptors,
    ConflictingStreamCodecs,
    MissingSubtitlePage
}

public sealed class TsRemuxException(TsRemuxErrorCode code, params object[] arguments) : Exception
{
    public TsRemuxErrorCode Code { get; } = code;
    public object[] Arguments { get; } = arguments;

    /// <summary><see cref="TsRemuxErrorCode.ProgramTableChanged"/> 时源节目表的具体变化。</summary>
    public TsRemuxTableChange? TableChange { get; init; }
}

/// <summary>写出途中源节目表与编辑计划依据的结构不再一致的方式。</summary>
public enum TsRemuxTableChangeKind
{
    /// <summary>PAT 不再列出保留的节目。</summary>
    ProgramRemoved,
    /// <summary>PAT 为保留的节目改用另一个 PMT PID（<see cref="TsRemuxTableChange.Pid"/> 改为 <see cref="TsRemuxTableChange.NewPid"/>）。</summary>
    PmtPidChanged,
    /// <summary>PAT 列出了编辑计划之外的新节目（PMT PID 为 <see cref="TsRemuxTableChange.Pid"/>）。</summary>
    ProgramAdded,
    /// <summary>保留节目的 PCR PID 改变。</summary>
    PcrPidChanged,
    /// <summary>保留的基本流从 PMT 中消失。</summary>
    StreamRemoved,
    /// <summary>保留的基本流从 PMT 中消失，同时出现了相同 stream_type 的新 PID。</summary>
    StreamPidChanged,
    /// <summary>PMT 中出现了编辑计划之外的基本流（类型为 <see cref="TsRemuxTableChange.NewStreamType"/>）。</summary>
    StreamAdded,
    /// <summary>保留的基本流的 stream_type 改变。</summary>
    StreamTypeChanged,
    /// <summary>节目级描述符改变，输出 PMT 会沿用旧内容。</summary>
    ProgramDescriptorsChanged,
    /// <summary>保留的基本流的描述符改变，且编辑后的输出与计划写出的不同。</summary>
    StreamDescriptorsChanged
}

/// <summary>
/// 源节目表在 <paramref name="Offset"/>（源文件字节位置）处生效的新内容与编辑计划不一致。
/// <paramref name="ProgramNumber"/> 是源节目号；PID 与 stream_type 字段只在相应变化中有值，否则为 -1，描述的是该处的表相对编辑计划的不同。
/// <paramref name="IsFirstTable"/> 为 true 时，源中此前还没有与计划一致的同一张表生效：通常是节目表在探测范围内就变过，
/// 计划依据的是较晚的版本，文件前段的表与之不同。
/// </summary>
public sealed record TsRemuxTableChange(
    int ProgramNumber,
    TsRemuxTableChangeKind Kind,
    long Offset,
    int Pid = -1,
    int NewPid = -1,
    int StreamType = -1,
    int NewStreamType = -1,
    bool IsFirstTable = false);

public sealed class TsRemuxConfiguration
{
    public required IReadOnlyList<TsRemuxServiceConfiguration> Services { get; init; }
    public bool KeepEpg { get; init; } = true;
    public TsRemuxOutputMode OutputMode { get; init; }
}

public sealed class TsRemuxServiceConfiguration
{
    public required int SourceServiceId { get; init; }
    public required int OutputServiceId { get; init; }
    public required int OutputPmtPid { get; init; }
    public byte? OutputServiceType { get; init; }
    public required bool WriteServiceName { get; init; }
    public required string ServiceName { get; init; }
    public required bool WriteProviderName { get; init; }
    public required string ProviderName { get; init; }
    public required IReadOnlyList<TsRemuxTrackConfiguration> Tracks { get; init; }
}

public sealed class TsRemuxTrackConfiguration
{
    public required int SourcePid { get; init; }
    public required int OutputPid { get; init; }
    public required bool Keep { get; init; }
    public string? OutputLanguageCode { get; init; }
    /// <summary>为 null 时保留源轨道的编码声明及编码描述符。</summary>
    public TsRemuxStreamCodec? OutputCodec { get; init; }
    public TsRemuxSubtitlePage? SubtitlePage { get; init; }
    public TsRemuxTransferCharacteristic? OutputTransferCharacteristic { get; init; }
    public int Order { get; init; }
}

internal sealed class TsRemuxPlan
{
    public required TsCheckResult Catalog { get; init; }
    public required TsRemuxOutputMode OutputMode { get; init; }
    public required bool KeepEpg { get; init; }
    public required IReadOnlyList<TsRemuxProgramPlan> Programs { get; init; }
    public required IReadOnlyDictionary<int, int> SourcePidMap { get; init; }
    public required IReadOnlyDictionary<int, int> SourcePidServiceIds { get; init; }
    public required IReadOnlyDictionary<int, TsRemuxTransferCharacteristic> TransferCharacteristicsByOutputPid { get; init; }
    public required IReadOnlySet<int> FullPayloadSourcePids { get; init; }
    public required IReadOnlySet<int> PcrOnlySourcePids { get; init; }
    public required IReadOnlyDictionary<int, byte[]> StaticSectionsBySourcePid { get; init; }
    public required IReadOnlyDictionary<int, int> ServiceIdMap { get; init; }
    public required bool NeedsSdt { get; init; }
    public required bool InjectSdtAfterPat { get; init; }
    public required bool PreserveEitPackets { get; init; }
}

internal sealed class TsRemuxProgramPlan
{
    public required int SourceServiceId { get; init; }
    public required int OutputServiceId { get; init; }
    public required int SourcePmtPid { get; init; }
    public required int OutputPmtPid { get; init; }
    public required int SourcePcrPid { get; init; }
    public required int OutputPcrPid { get; init; }
    public required IReadOnlyList<TsRemuxStreamPlan> Streams { get; init; }
    public required byte[] ServiceDescriptors { get; init; }
    public required TsServiceSummary? SourceService { get; init; }
}

internal sealed class TsRemuxStreamPlan
{
    public required int SourcePid { get; init; }
    public required int OutputPid { get; init; }
    public required TsStreamDefinition Definition { get; init; }
    /// <summary>用户为这条轨道指定的语言；为 null 时输出描述符取自源。</summary>
    public string? OutputLanguageCode { get; init; }
}

public readonly record struct TsRemuxProgress(
    long BytesProcessed,
    long FileSize,
    long BytesWritten,
    long PacketsWritten,
    double BytesPerSecond,
    TimeSpan Elapsed)
{
    public double Percent => FileSize > 0 ? BytesProcessed * 100.0 / FileSize : 0;
}

public sealed class TsRemuxResult
{
    public required long BytesProcessed { get; init; }
    public required long BytesWritten { get; init; }
    public required long PacketsWritten { get; init; }
    public required long TransportErrors { get; init; }
    public required long ContinuityErrors { get; init; }
    public required TimeSpan Elapsed { get; init; }
}
