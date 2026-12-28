using MarketPilot.Core.Logging;
using Xunit;

namespace MarketPilot.Core.Tests;

public class DecisionKindTests
{
    [Theory]
    [InlineData("Observed complete", DecisionKind.Done)]
    [InlineData("Exchanged", DecisionKind.Done)]
    [InlineData("Bought before the stop", DecisionKind.Done)]
    [InlineData("Skipped", DecisionKind.Skipped)]
    [InlineData("World skipped", DecisionKind.Skipped)]
    [InlineData("Not bought", DecisionKind.Skipped)]
    [InlineData("Stocked", DecisionKind.Skipped)]
    [InlineData("Limits not set", DecisionKind.Skipped)]
    [InlineData("Stopped", DecisionKind.Problem)]
    [InlineData("Not started", DecisionKind.Problem)]
    [InlineData("Unverified purchase", DecisionKind.Problem)]
    [InlineData("Refused by the game", DecisionKind.Problem)]
    [InlineData("Teleport did not start", DecisionKind.Problem)]
    [InlineData("Scan failed", DecisionKind.Problem)]
    [InlineData("Scan complete", DecisionKind.Info)]
    [InlineData("Submitted", DecisionKind.Info)]
    [InlineData("Limits set", DecisionKind.Info)]
    [InlineData("A wording added later", DecisionKind.Info)]
    public void Of_ReadsTheKindFromTheWording(string decision, DecisionKind expected) =>
        Assert.Equal(expected, DecisionKinds.Of(decision));
}
