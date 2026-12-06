namespace TSCutter.GUI.Models.TransportStream.Repair;

public sealed class TsTimelineRepairIssueView
{
    public required TsTimelineRepairIssue Item { get; init; }
    public required string TimeText { get; init; }
    public required string KindText { get; init; }
    public required string PcrPidText { get; init; }
    public required string RangeText { get; init; }
    public required string CorrectionText { get; init; }
    public required string TimestampText { get; init; }
    public required string RepairableText { get; init; }
}
