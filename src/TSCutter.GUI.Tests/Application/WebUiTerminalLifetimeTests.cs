using Microsoft.Extensions.Hosting;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

/// <summary>在终端按 Ctrl+C 停止网页端：有人正在使用时先询问，限时内再按一次才停止；没有人使用或没有终端可以询问时直接停止。</summary>
public sealed class WebUiTerminalLifetimeTests
{
    private readonly Host _host = new();
    private readonly StringWriter _terminal = new();
    private readonly Clock _clock = new();

    [Fact]
    public async Task IdleServiceStopsAtOnce()
    {
        await Create(_terminal).InterruptAsync(() => Task.FromResult<string?>(null));
        Assert.True(_host.Stopped);
        Assert.Empty(_terminal.ToString());
    }

    [Fact]
    public async Task ServiceInUseStopsOnlyWhenConfirmedInTime()
    {
        using var lifetime = Create(_terminal);
        await lifetime.InterruptAsync(InUse);
        Assert.False(_host.Stopped);
        Assert.Contains("In use by tester.", _terminal.ToString());
        Assert.Contains("Ctrl+C again", _terminal.ToString());

        // 超过时限后再按，重新询问。
        _clock.Advance(WebUiTerminalLifetime.ConfirmationPeriod);
        await lifetime.InterruptAsync(InUse);
        Assert.False(_host.Stopped);

        _clock.Advance(WebUiTerminalLifetime.ConfirmationPeriod - TimeSpan.FromSeconds(1));
        await lifetime.InterruptAsync(InUse);
        Assert.True(_host.Stopped);
    }

    [Fact]
    public async Task PressingBeforeTheQuestionAppearsDoesNotConfirm()
    {
        using var lifetime = Create(_terminal);
        var use = new TaskCompletionSource<string?>();
        var first = lifetime.InterruptAsync(() => use.Task);
        await lifetime.InterruptAsync(InUse);
        Assert.False(_host.Stopped);
        use.SetResult("In use by tester.");
        await first;
        Assert.False(_host.Stopped);
        Assert.Contains("Ctrl+C again", _terminal.ToString());
    }

    [Fact]
    public async Task ServiceWithoutATerminalStopsAtOnce()
    {
        await Create(null).InterruptAsync(InUse);
        Assert.True(_host.Stopped);
    }

    private static Task<string?> InUse() => Task.FromResult<string?>("In use by tester.");

    private WebUiTerminalLifetime Create(TextWriter? terminal) => new(_host, InUse, terminal, _clock);

    private sealed class Host : IHostApplicationLifetime
    {
        public bool Stopped { get; private set; }
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() => Stopped = true;
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan time) => _ticks += time.Ticks;
    }
}
