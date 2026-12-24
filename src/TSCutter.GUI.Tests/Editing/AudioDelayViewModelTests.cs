using TSCutter.GUI.ViewModels.Editing.Export;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

public sealed class AudioDelayViewModelTests
{
    [Fact]
    public void OnlyEffectiveChangesAreReported()
    {
        var delay = new AudioDelayViewModel();
        var changed = 0;
        var effective = new List<int>();
        delay.Changed += () => changed++;
        delay.EffectiveChanged += () => effective.Add(delay.EffectiveMs);

        // 未启用时只记住数值。
        delay.Milliseconds = 120;
        Assert.Equal((1, 0), (changed, delay.EffectiveMs));
        Assert.Empty(effective);

        delay.IsEnabled = true;
        delay.Milliseconds = -80;
        Assert.Equal([120, -80], effective);

        delay.ClearCommand.Execute(null);
        Assert.True(delay is { IsEnabled: true, EffectiveMs: 0 });
        Assert.Equal([120, -80, 0], effective);
    }

    [Fact]
    public void ValuesAreLimitedToTheSupportedRange()
    {
        var delay = new AudioDelayViewModel { Milliseconds = int.MaxValue };
        Assert.Equal(delay.Maximum, delay.Milliseconds);
        delay.Milliseconds = int.MinValue + 1;
        Assert.Equal(delay.Minimum, delay.Milliseconds);
    }

    [Fact]
    public void RestoringIsMarkedOnlyWhileItRuns()
    {
        var delay = new AudioDelayViewModel();
        var restoring = new List<bool>();
        delay.EffectiveChanged += () => restoring.Add(delay.IsRestoring);
        delay.Restore(200, enabled: true);
        delay.Reset();
        Assert.Equal([true, false], restoring);
        Assert.True(delay is { IsEnabled: false, Milliseconds: 0 });
    }
}
