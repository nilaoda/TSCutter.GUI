using TSCutter.Core.Editing;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using Xunit;

namespace TSCutter.CLI.Tests;

public sealed class ClipExportPlannerTests
{
    private static readonly TsClipMergeRange Range = new(188, -1, 2, 8);

    [Theory]
    [InlineData("Copy", 1, false, false, false, false, false, false)]
    [InlineData("Program", 1, true, false, false, false, false, false)]
    [InlineData("Merge", 1, true, true, false, false, false, false)]
    [InlineData("Merge", 1, false, false, true, false, false, false)]
    [InlineData("Merge", 1, false, false, false, true, false, false)]
    [InlineData("Merge", 1, false, false, false, false, true, false)]
    [InlineData("Merge", 2, false, false, false, false, false, false)]
    [InlineData("RawCopy", 1, false, true, false, false, false, true)]
    public void TransportRoutesUseTheResolvedRanges(string route, int count, bool program, bool delay, bool addTables,
        bool recover, bool remove, bool raw)
    {
        var rebuild = new AudioRebuildPlan();
        var plan = ClipExportPlanner.Plan(new TsClipMergeRequest
        {
            SourcePath = "source", OutputPath = "target",
            Ranges = count == 1 ? [Range] : [Range with { EndPosition = 376 }, Range with { StartPosition = 752 }],
            ProgramId = program ? 2 : null, AudioOffset90k = delay ? 10800 : 0, AudioDelayProgramId = 2
        }, new ClipExportOptions([257])
        {
            ClipMode = remove ? ClipListMode.Remove : ClipListMode.Keep,
            IsRawByteRange = raw, AddProgramTables = addTables, RecoveredProgramId = recover ? 3 : null,
            AudioRebuild = rebuild, OutputProcessing = TsOutputProcessing.ZeroStartTime
        });
        Assert.Equal(route, plan.Route.ToString());
        Assert.Equal(recover ? 3 : program ? 2 : null, plan.ProgramId);
        Assert.Equal(addTables, plan.AddProgramTables);
        Assert.Equal(recover, plan.UseRecoveredProgram);
        Assert.Equal(!raw, plan.ProducesTs);
        Assert.Equal(raw ? null : rebuild, plan.AudioRebuild);
        Assert.Equal(raw ? [] : [257], plan.ExcludedPids);
        Assert.Equal(raw ? TsOutputProcessing.None : TsOutputProcessing.ZeroStartTime, plan.OutputProcessing);
        Assert.Equal(delay ? 10800 : 0, plan.Transport!.AudioOffset90k);
        Assert.Equal(2, plan.Transport.AudioDelayProgramId);
        var singleRewrite = route == "Merge" && count == 1 && !remove;
        Assert.Equal(singleRewrite ? 0 : 2, plan.Transport.Ranges[0].StartTimeSeconds);
        Assert.Equal(singleRewrite ? 1 : 8, plan.Transport.Ranges[0].EndTimeSeconds);
    }

    [Theory]
    [InlineData("ts", true, TsOutputProcessing.RemoveStuffingPackets | TsOutputProcessing.ZeroStartTime)]
    [InlineData("m2ts", true, TsOutputProcessing.ZeroStartTime)]
    [InlineData("mp4", false, TsOutputProcessing.None)]
    public void FrameAccurateAppliesTransportOptionsOnlyToTransportOutputs(string container, bool ts, TsOutputProcessing processing)
    {
        var rebuild = new AudioRebuildPlan();
        var request = new FrameAccurateExportRequest("target",
            [new("source", 20, 40, new FrameAccurateExportSettings { Container = container })], NormalizeTimestamps: true);
        var plan = ClipExportPlanner.Plan(request, new ClipExportOptions([0x1002])
        {
            AudioRebuild = rebuild, OutputProcessing = TsOutputProcessing.RemoveStuffingPackets | TsOutputProcessing.ZeroStartTime
        });
        Assert.Equal(ClipExportRoute.FrameAccurate, plan.Route);
        Assert.Equal(ts, plan.ProducesTs);
        Assert.Equal(ts, plan.CanWriteTransport);
        Assert.Equal(ts ? rebuild : null, plan.AudioRebuild);
        Assert.Equal(ts ? [0x1002] : [], plan.FrameAccurate!.ExcludedSourcePids);
        Assert.True(plan.FrameAccurate.NormalizeTimestamps);
        Assert.Equal(processing, plan.OutputProcessing);
    }

    [Theory]
    [InlineData("mkv", false, TsOutputProcessing.None)]
    [InlineData("m2ts", true, TsOutputProcessing.RemoveNullPackets)]
    public void RemuxKeepsItsSettingsAndOnlyProcessesM2ts(string container, bool ts, TsOutputProcessing processing)
    {
        var request = new RemuxExportRequest("target", [new("source", 2, null, new RemuxExportSettings { Container = container })]);
        var plan = ClipExportPlanner.Plan(request, new ClipExportOptions([257])
        {
            AudioRebuild = new AudioRebuildPlan(),
            OutputProcessing = TsOutputProcessing.RemoveNullPackets | TsOutputProcessing.RemoveStuffingPackets
        });
        Assert.Same(request, plan.Remux);
        Assert.Equal(ClipExportRoute.Remux, plan.Route);
        Assert.Equal(ts, plan.ProducesTs);
        Assert.False(plan.CanWriteTransport);
        Assert.Null(plan.AudioRebuild);
        Assert.Empty(plan.ExcludedPids);
        Assert.Equal(processing, plan.OutputProcessing);
    }

    [Fact]
    public void BoundariesPreserveTheRemovalSeamAndOpenEnd()
    {
        var removed = new RemovedRange(2, 200, 188, "cut", 4, 400, 376, "resume", false);
        var kept = ClipRangePlanner.Complement([removed], new KeptBoundary(0, 0, 0, "origin"), 8);
        Assert.Equal(2, kept.Count);
        var head = ClipExportSegments.FrameAccurate("source", kept[0], new(), endExclusive: true, origin: 100);
        Assert.Equal(100, head.StartPts);
        Assert.Null(head.StartSignature);
        Assert.Equal(200, head.EndPts);
        Assert.Equal("cut", head.EndSignature);
        Assert.True(head.EndExclusive);
        var tail = ClipExportSegments.Remux("source", kept[1], new(), endExclusive: true);
        Assert.Equal("resume", tail.StartSignature);
        Assert.Null(tail.EndSeconds);
        Assert.False(tail.EndExclusive);
        Assert.Equal(new TsClipMergeRange(376, -1, 4, 8), ClipExportSegments.Transport(kept[1], 8));
    }
}
