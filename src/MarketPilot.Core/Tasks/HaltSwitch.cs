namespace MarketPilot.Core.Tasks;

/// <summary>
/// Global emergency stop. Once halted, nothing may act until <see cref="Reset"/> is called
/// explicitly by the user. The task runner (Milestone 4) checks this before every step.
/// </summary>
public sealed class HaltSwitch
{
    private readonly object gate = new();
    private CancellationTokenSource cts = new();

    public bool IsHalted { get; private set; }

    public string? Reason { get; private set; }

    /// <summary>Cancelled when a halt is triggered. Get a fresh token after each reset.</summary>
    public CancellationToken Token
    {
        get { lock (gate) return cts.Token; }
    }

    public event Action<string>? Halted;

    /// <summary>Returns false if already halted (the first reason is kept).</summary>
    public bool Halt(string reason)
    {
        lock (gate)
        {
            if (IsHalted) return false;
            IsHalted = true;
            Reason = reason;
            cts.Cancel();
        }
        Halted?.Invoke(reason);
        return true;
    }

    public void Reset()
    {
        lock (gate)
        {
            if (!IsHalted) return;
            cts.Dispose();
            cts = new CancellationTokenSource();
            IsHalted = false;
            Reason = null;
        }
    }
}
