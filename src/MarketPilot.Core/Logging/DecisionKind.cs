namespace MarketPilot.Core.Logging;

/// <summary>What a log entry amounts to for the player: the log is coloured and filtered by it (D-132).</summary>
public enum DecisionKind { Info, Done, Skipped, Problem }

/// <summary>
/// Reads the kind from an entry's decision wording, so the many places that record decisions need not state it. Words
/// that report trouble win over the rest; a wording not known here is plain information, never an alarm.
/// </summary>
public static class DecisionKinds
{
    private static readonly string[] Problems =
    [
        "stopped", "failed", "not started", "did not start", "unverified", "refused", "rejected", "error", "unreadable",
        "unreconciled", "exceeded", "unavailable",
    ];

    private static readonly string[] Skips =
        ["skipped", "not bought", "stocked", "stock elsewhere", "left unset", "not set", "not read", "already listed", "cancelled"];

    private static readonly string[] Results =
        ["observed complete", "exchanged", "recorded", "inferred", "complete", "completed", "entry done", "bought before the stop"];

    public static DecisionKind Of(DecisionEntry entry) => Of(entry.Decision);

    public static DecisionKind Of(string decision)
    {
        bool Has(string word) => decision.Contains(word, StringComparison.OrdinalIgnoreCase);
        // "Scan complete" and the like report a step, so a result has to match the whole wording.
        return Problems.Any(Has) ? DecisionKind.Problem
            : Skips.Any(Has) ? DecisionKind.Skipped
            : Results.Any(r => r.Equals(decision, StringComparison.OrdinalIgnoreCase)) ? DecisionKind.Done
            : DecisionKind.Info;
    }
}
