namespace MarketPilot.Core.Tasks;

public static class Cleanup
{
    /// <summary>Independent stop operations must all be attempted, even if an earlier one fails.</summary>
    public static Exception? Attempt(params Action[] operations)
    {
        List<Exception>? errors = null;
        foreach (var operation in operations)
        {
            try { operation(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        return errors == null ? null : new AggregateException(errors);
    }
}
