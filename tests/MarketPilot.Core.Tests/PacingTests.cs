using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class PacingTests
{
    [Fact] public void DifferentActionsShareIntervalAndNeverCatchUpInABurst()
    {
        var time = TimeSpan.Zero;
        var pacer = new ActionPacer(new(), () => 2000, () => time);
        Assert.True(pacer.TryAcquire("menu"));
        Assert.False(pacer.TryAcquire("search"));
        time = TimeSpan.FromMilliseconds(1999); Assert.False(pacer.TryAcquire("sale"));
        time = TimeSpan.FromSeconds(2); Assert.True(pacer.TryAcquire("search"));
        time = TimeSpan.FromMinutes(1); Assert.True(pacer.TryAcquire("purchase"));
        Assert.False(pacer.TryAcquire("next menu"));
    }

    [Fact] public void HaltAndResumeDoNotBypassCooldownOrDelayStopping()
    {
        var halt = new HaltSwitch(); var time = TimeSpan.Zero;
        var pacer = new ActionPacer(halt, () => 2000, () => time);
        pacer.TryAcquire("first"); halt.Halt("STOP");
        Assert.False(pacer.TryAcquire("blocked"));
        Assert.True(halt.IsHalted);
        halt.Reset(); Assert.False(pacer.TryAcquire("too soon"));
        time = TimeSpan.FromSeconds(2); Assert.True(pacer.TryAcquire("fresh run"));
    }

    [Fact] public void ChangedIntervalCannotShortenAnAlreadyReservedGap()
    {
        var milliseconds = 5000; var time = TimeSpan.Zero;
        var pacer = new ActionPacer(new(), () => milliseconds, () => time);
        pacer.TryAcquire("first"); milliseconds = 1000;
        time = TimeSpan.FromSeconds(1); Assert.False(pacer.TryAcquire("shortened"));
        time = TimeSpan.FromSeconds(5); Assert.True(pacer.TryAcquire("next"));
        milliseconds = 4000; time = TimeSpan.FromSeconds(6);
        Assert.False(pacer.TryAcquire("longer interval"));
        time = TimeSpan.FromSeconds(9); Assert.True(pacer.TryAcquire("ready"));
    }

    [Theory]
    [InlineData(0, 1000)]
    [InlineData(-100, 1000)]
    [InlineData(999999, 5000)]
    public void InvalidSavedIntervalsAreBounded(int configured, int effective)
    {
        var time = TimeSpan.Zero;
        var pacer = new ActionPacer(new(), () => configured, () => time);
        pacer.TryAcquire("first"); time = TimeSpan.FromMilliseconds(effective - 1);
        Assert.False(pacer.TryAcquire("early"));
        time += TimeSpan.FromMilliseconds(1); Assert.True(pacer.TryAcquire("ready"));
    }

    [Fact] public void ExternalHandoffWaitsAndOnlySuccessfulAcquisitionsAreLogged()
    {
        var time = TimeSpan.Zero; var allowed = new List<string>();
        var pacer = new ActionPacer(new(), () => 2000, () => time);
        pacer.Allowed += allowed.Add; pacer.Defer();
        Assert.False(pacer.TryAcquire("open bell")); Assert.Empty(allowed);
        time = TimeSpan.FromSeconds(2); Assert.True(pacer.TryAcquire("open bell"));
        Assert.Equal(["open bell"], allowed);
    }

    [Fact] public void RunnerStillRequiresConfirmationAndCancelledWaitNeverSubmits()
    {
        var halt = new HaltSwitch(); var time = TimeSpan.Zero; var confirmed = false; var submissions = 0;
        var pacer = new ActionPacer(halt, () => 2000, () => time);
        var runner = new TaskRunner(halt);
        runner.Start([
            new("submit", () => { if (!pacer.TryAcquire("sale")) return StepResult.Wait; submissions++; return StepResult.Done; }, TimeSpan.FromMinutes(1)),
            new("confirm", () => confirmed ? StepResult.Done : StepResult.Wait, TimeSpan.FromMinutes(1)),
            new("next", () => { if (!pacer.TryAcquire("next sale")) return StepResult.Wait; submissions++; return StepResult.Done; }, TimeSpan.FromMinutes(1))
        ]);
        runner.Tick(); time = TimeSpan.FromSeconds(20); runner.Tick(); runner.Tick();
        Assert.Equal(1, submissions); // Time alone never substitutes for confirmation.
        confirmed = true; runner.Tick();
        halt.Halt("STOP"); halt.Reset(); runner.Tick();
        Assert.Equal(1, submissions); Assert.False(runner.Running);
    }
}
