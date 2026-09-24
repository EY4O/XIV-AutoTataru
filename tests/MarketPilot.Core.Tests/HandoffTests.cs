using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class HandoffTests
{
    [Fact] public void OneCycleNeedsExplicitGrantAndRestorationBeforeCompletion()
    {
        var gate = new PostprocessGate();
        Assert.False(gate.Grant());
        Assert.True(gate.Request(42, CancellationToken.None));
        Assert.False(gate.Request(42, CancellationToken.None));
        Assert.Throws<InvalidOperationException>(gate.BeginRun);
        Assert.True(gate.Grant()); Assert.True(gate.OwnsTurn);
        Assert.False(gate.Grant());
        gate.Check(42, true); gate.BeginRun();
        Assert.Throws<InvalidOperationException>(gate.Complete);
        gate.BeginRestore(); gate.Complete();
        Assert.False(gate.Pending); Assert.False(gate.OwnsTurn);
        Assert.False(gate.Grant()); // duplicate completion event cannot start another run
        Assert.True(gate.Request(42, CancellationToken.None));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(43ul, true)]
    [InlineData(42ul, false)]
    public void ChangedCharacterLogoutOrDisabledIntegrationRejectsFurtherWork(ulong? character, bool enabled)
    {
        var gate = new PostprocessGate(); gate.Request(42, CancellationToken.None); gate.Grant();
        Assert.Throws<InvalidOperationException>(() => gate.Check(character, enabled));
    }

    [Fact] public void StopThenResumeDoesNotRevivePendingOrGrantedHandoff()
    {
        foreach (var granted in new[] { false, true })
        {
            var halt = new HaltSwitch(); var gate = new PostprocessGate();
            gate.Request(42, halt.Token);
            if (granted) gate.Grant();
            halt.Halt("STOP"); halt.Reset();
            Assert.Throws<InvalidOperationException>(() => gate.Check(42, true));
            gate.Fail();
            Assert.True(gate.Pending); Assert.Equal(granted, gate.OwnsTurn);
            Assert.Throws<InvalidOperationException>(gate.Complete);
            Assert.False(gate.Request(42, halt.Token));
            gate.ClearAfterAbort();
            Assert.False(gate.OwnsTurn); Assert.False(gate.Grant());
        }
    }

    [Fact] public void CancelledRestorationCannotAcknowledgeCompletion()
    {
        using var cancellation = new CancellationTokenSource();
        var gate = new PostprocessGate(); gate.Request(42, cancellation.Token);
        gate.Grant(); gate.BeginRun(); gate.BeginRestore(); cancellation.Cancel();
        Assert.Throws<InvalidOperationException>(gate.Complete);
        Assert.True(gate.OwnsTurn);
    }

    [Fact] public void CleanupAttemptsEveryStopAndRetainsEveryError()
    {
        var called = new List<int>();
        var failure = Cleanup.Attempt(
            () => { called.Add(1); throw new InvalidOperationException("cancel path"); },
            () => { called.Add(2); throw new InvalidOperationException("stop movement"); },
            () => called.Add(3));
        Assert.Equal([1, 2, 3], called);
        Assert.Equal(2, Assert.IsType<AggregateException>(failure).InnerExceptions.Count);
        Assert.Null(Cleanup.Attempt(() => called.Add(4)));
    }
}
