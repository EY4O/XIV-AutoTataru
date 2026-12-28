namespace MarketPilot.Core.Tasks;

/// <summary>
/// Runs every step of an unload in order, even when an earlier one fails (D-130). One failing step used to skip all the
/// later ones, which could leave a frame handler attached or lose the last settings change.
/// </summary>
public static class Shutdown
{
    /// <returns>The names of the steps that failed.</returns>
    public static IReadOnlyList<string> Run(Action<string, Exception> report, params (string Name, Action Step)[] steps)
    {
        var failed = new List<string>();
        foreach (var (name, step) in steps)
        {
            try { step(); }
            catch (Exception ex)
            {
                failed.Add(name);
                try { report(name, ex); }
                catch { /* A report that cannot be written must not stop the rest of the unload either. */ }
            }
        }
        return failed;
    }
}
