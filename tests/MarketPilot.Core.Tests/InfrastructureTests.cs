using MarketPilot.Core.Game;
using MarketPilot.Core.Logging;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class DecisionLogTests
{
    [Fact]
    public void Record_StoresEntryWithClockTimeAndRaisesEvent()
    {
        var now = new DateTimeOffset(2026, 9, 21, 12, 0, 0, TimeSpan.Zero);
        var log = new DecisionLog(clock: () => now);
        DecisionEntry? raised = null;
        log.Added += e => raised = e;

        var entry = log.Record("AddItem", "Added", "Hotkey over hovered item", item: "Iron Ingot");

        Assert.Equal(now, entry.Time);
        Assert.Same(entry, raised);
        Assert.Single(log.Snapshot());
        Assert.Equal("Iron Ingot", log.Snapshot()[0].Item);
    }

    [Fact]
    public void Capacity_DropsOldestFirst()
    {
        var log = new DecisionLog(capacity: 3);
        for (var i = 0; i < 5; i++) log.Record("A", i.ToString(), "r");

        var snap = log.Snapshot();
        Assert.Equal(3, snap.Count);
        Assert.Equal("2", snap[0].Decision);
        Assert.Equal("4", snap[2].Decision);
    }

    [Fact]
    public void Clear_Empties()
    {
        var log = new DecisionLog();
        log.Record("A", "B", "C");
        log.Clear();
        Assert.Equal(0, log.Count);
    }
}

public class HaltSwitchTests
{
    [Fact]
    public void Halt_CancelsTokenAndKeepsFirstReason()
    {
        var halt = new HaltSwitch();
        var token = halt.Token;
        string? raised = null;
        halt.Halted += r => raised = r;

        Assert.True(halt.Halt("user"));
        Assert.False(halt.Halt("second"));

        Assert.True(halt.IsHalted);
        Assert.True(token.IsCancellationRequested);
        Assert.Equal("user", halt.Reason);
        Assert.Equal("user", raised);
    }

    [Fact]
    public void Reset_ClearsAndIssuesFreshToken()
    {
        var halt = new HaltSwitch();
        halt.Halt("x");
        halt.Reset();

        Assert.False(halt.IsHalted);
        Assert.Null(halt.Reason);
        Assert.False(halt.Token.IsCancellationRequested);
    }
}

public class HoveredItemIdTests
{
    [Theory]
    [InlineData(0ul, null, false)]
    [InlineData(5057ul, 5057u, false)]
    [InlineData(1_005_057ul, 5057u, true)]
    [InlineData(1_000_000ul, 1_000_000u, false)]
    public void Decode(ulong raw, uint? expectedId, bool expectedHq)
    {
        var decoded = HoveredItemId.Decode(raw);
        if (expectedId is null)
        {
            Assert.Null(decoded);
            return;
        }
        Assert.Equal(expectedId, decoded!.Value.ItemId);
        Assert.Equal(expectedHq, decoded.Value.IsHq);
    }
}
