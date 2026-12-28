namespace MarketPilot.Core.Tasks;

/// <summary>
/// Tells a run that the settings it started with have changed (D-130). Comparing the full text of the settings on every
/// frame was exact but costly with a long list, so the text is made again only when the plugin's settings revision has
/// moved, and every second besides, in case an edit did not announce itself. A step that is about to spend asks with
/// <c>force</c>, so nothing is ever bought or listed on settings that have changed.
/// </summary>
public sealed class SettingsGuard(Func<string> describe, Func<long> revision, Func<DateTimeOffset>? clock = null)
{
    public static readonly TimeSpan Recheck = TimeSpan.FromSeconds(1);

    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    private string baseline = "";
    private long seen;
    private DateTimeOffset next;
    private bool changed;

    /// <summary>Takes the settings as they are now as the ones the run works with.</summary>
    public void Begin()
    {
        baseline = describe();
        changed = false;
        Checked();
    }

    /// <summary>True once the settings differ from those at <see cref="Begin"/>; stays true until the next one.</summary>
    public bool Changed(bool force = false)
    {
        if (changed) return true;
        if (!force && revision() == seen && now() < next) return false;
        changed = describe() != baseline;
        Checked();
        return changed;
    }

    private void Checked() { seen = revision(); next = now() + Recheck; }
}
