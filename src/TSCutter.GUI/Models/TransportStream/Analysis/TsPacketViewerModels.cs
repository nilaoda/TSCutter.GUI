using System;
using System.Collections.Generic;
using TSCutter.GUI.Utils.TransportStream.Packets;

namespace TSCutter.GUI.Models.TransportStream.Analysis;

public enum TsPacketFieldKind
{
    Header,
    SyncByte,
    TransportErrorIndicator,
    PayloadUnitStartIndicator,
    TransportPriority,
    Pid,
    ScramblingControl,
    AdaptationControl,
    ContinuityCounter,
    Adaptation,
    AdaptationLength,
    DiscontinuityIndicator,
    RandomAccessIndicator,
    ElementaryStreamPriority,
    PcrFlag,
    OpcrFlag,
    SplicingPointFlag,
    PrivateDataFlag,
    AdaptationExtensionFlag,
    Pcr,
    Payload,
    PesHeader,
    StartCodePrefix,
    StreamId,
    PesPacketLength,
    PesFlags,
    PesHeaderLength,
    Pts,
    Dts,
    PointerField,
    TableId,
    SectionLength,
    M2tsHeader,
    CopyPermissionIndicator,
    ArrivalTimestamp
}

internal enum TsPacketFieldValueKind
{
    None,
    AdaptationReserved,
    PayloadOnly,
    AdaptationOnly,
    AdaptationAndPayload
}

internal sealed class TsPacketViewerSession
{
    public required string FilePath { get; init; }
    public required long FileSize { get; init; }
    public required long SyncOffset { get; init; }
    public int PacketSize { get; init; } = TsUtil.TsPacketSize;
    public TsPacketLayout PacketLayout => TsPacketLayout.FromPacketOffset(PacketSize, SyncOffset);
    public int PrefixSize => PacketLayout.PrefixSize;
    public required long TotalPackets { get; init; }
    public required TsCheckResult Catalog { get; init; }
}

internal sealed class TsPacketData
{
    public required long PacketIndex { get; init; }
    public required long FileOffset { get; init; }
    public required byte[] Data { get; init; }
    public required TsPacketInfo Info { get; init; }
    public required string TimestampText { get; init; }
}

public sealed class TsPacketViewerRow
{
    public required TsPacketInfo Info { get; init; }
    public required long PacketIndex { get; init; }
    public required long FileOffset { get; init; }
    public required byte[] Data { get; init; }
    public required string StreamText { get; set; }
    public required string TimestampText { get; init; }
    public TsCheckSeverity Severity { get; init; }
    public string PacketText => PacketIndex.ToString("N0");
    public string OffsetText => $"0x{FileOffset:X}";
    public string PidText => $"0x{Info.Pid:X4}";
    public string TeiText => Info.TransportError ? "1" : "0";
    public string PusiText => Info.PayloadStart ? "1" : "0";
    public string ContinuityText => Info.ContinuityCounter.ToString();
    public string AdaptationText { get; set; } = string.Empty;
    public bool IsInvalid => !Info.IsValid;
    public bool HasError => Severity == TsCheckSeverity.Error;
    public bool HasWarning => Severity == TsCheckSeverity.Warning;
}

internal sealed class TsPacketFieldDefinition
{
    public required TsPacketFieldKind Kind { get; init; }
    public string Value { get; init; } = string.Empty;
    public TsPacketFieldValueKind ValueKind { get; init; }
    public required int StartByte { get; set; }
    public required int ByteLength { get; init; }
    public int? HighBit { get; init; }
    public int? LowBit { get; init; }
    public List<TsPacketFieldDefinition> Children { get; } = [];
}

public sealed class TsPacketFieldItem
{
    public required string Name { get; init; }
    public required string Value { get; init; }
    public required string RangeText { get; init; }
    public required int StartByte { get; init; }
    public required int ByteLength { get; init; }
    public IReadOnlyList<TsPacketFieldItem> Children { get; init; } = [];
}
