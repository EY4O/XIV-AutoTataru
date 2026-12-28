namespace MarketPilot.Core.Tasks;

/// <summary>
/// What a logout means for the plugin's runs (D-130). A character that logs out mid-run and back in must not find the run
/// carrying on. A world visit that the run itself started may log the character out and in as part of the trip; the
/// game's behaviour there has not been recorded, so that one case is noted and left to the travel step's own checks.
/// </summary>
public static class LogoutRule
{
    public static bool Halts(bool runActive, bool changingWorld) => runActive && !changingWorld;
}
