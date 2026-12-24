using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

public sealed class EditorHistoryTests
{
    [Fact]
    public void UndoAndRedoExchangeTheCurrentState()
    {
        var history = new EditorHistory();
        Assert.Null(history.Undo(_ => State(9)));

        history.Record(State(1));
        history.Record(State(2));
        Assert.True(history is { CanUndo: true, CanRedo: false });

        Assert.Equal((2L, 3L), Revisions(history.Undo(_ => State(3))));
        Assert.Equal((1L, 2L), Revisions(history.Undo(_ => State(2))));
        Assert.True(history is { CanUndo: false, CanRedo: true });
        Assert.Equal((2L, 1L), Revisions(history.Redo(_ => State(1))));

        // 撤销后重新编辑，不能再重做。
        history.Record(State(4));
        Assert.False(history.CanRedo);
        Assert.Equal((4L, 5L), Revisions(history.Undo(_ => State(5))));
    }

    [Fact]
    public void KeepsTheLatestHundredStates()
    {
        var history = new EditorHistory();
        for (var index = 1; index <= 120; index++)
            history.Record(State(index));

        var count = 0;
        long oldest = 0;
        while (history.Undo(_ => State(0)) is { } step)
        {
            count++;
            oldest = step.Target.ExportSettingsRevision;
        }
        Assert.Equal((100, 21L), (count, oldest));
    }

    [Fact]
    public void ResumingRestoresTheSuspendedStatesAndDropsNewerOnes()
    {
        var history = new EditorHistory();
        history.Record(State(1));
        history.Record(State(2));
        history.Undo(_ => State(3));

        var suspended = history.Suspend();
        Assert.True(history is { CanUndo: false, CanRedo: false });
        history.Record(State(8));
        history.Resume(suspended);

        Assert.Equal((3L, 2L), Revisions(history.Redo(_ => State(2))));
        Assert.Equal((2L, 3L), Revisions(history.Undo(_ => State(3))));
        Assert.Equal((1L, 2L), Revisions(history.Undo(_ => State(2))));
        Assert.False(history.CanUndo);
    }

    // 用设置版本号标识各条记录。
    private static EditorStateSnapshot State(long revision) => new([], null, null, revision);

    private static (long Target, long Current) Revisions((EditorStateSnapshot Target, EditorStateSnapshot Current)? step) =>
        (step!.Value.Target.ExportSettingsRevision, step.Value.Current.ExportSettingsRevision);
}
