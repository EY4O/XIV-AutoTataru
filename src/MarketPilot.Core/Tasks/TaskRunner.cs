namespace MarketPilot.Core.Tasks;

public enum StepResult { Wait, Done, Retry }
public sealed record RunStep(string Name, Func<StepResult> Poll, TimeSpan Timeout, int Retries = 0);

/// <summary>One game-thread poll per tick. Mutating steps must have zero retries.</summary>
public sealed class TaskRunner(HaltSwitch halt, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Queue<RunStep> steps = new();
    private RunStep? current;
    private DateTimeOffset deadline;
    private int attempts;
    private CancellationToken token;
    public bool Running { get; private set; }
    public string Status { get; private set; } = "Idle";
    public event Action<string>? Changed;

    public void Start(IEnumerable<RunStep> work)
    {
        if (Running || halt.IsHalted) throw new InvalidOperationException("Runner busy or halted.");
        steps.Clear(); foreach (var step in work) steps.Enqueue(step);
        token = halt.Token; current = null; Running = true;
        SetStatus("Starting");
    }

    public void Tick()
    {
        if (!Running) return;
        if (token.IsCancellationRequested || halt.IsHalted) { Stop("Stopped"); return; }
        try
        {
            if (current == null)
            {
                if (!steps.TryDequeue(out current)) { Stop("Complete"); return; }
                attempts = 0; deadline = now() + current.Timeout; SetStatus(current.Name);
            }
            if (now() >= deadline) throw new TimeoutException($"Timed out: {current.Name}. Check the game before restarting.");
            var result = current.Poll();
            if (result == StepResult.Done) current = null;
            else if (result == StepResult.Retry)
            {
                if (attempts++ >= current.Retries) throw new InvalidOperationException("Retry limit: " + current.Name);
                deadline = now() + current.Timeout;
            }
        }
        catch (Exception ex) { Stop("Failed: " + ex.Message); halt.Halt(Status); }
    }

    /// <summary>Stops and records the reason; only raises <see cref="Changed"/> when a run was actually active.</summary>
    public void Stop(string reason)
    {
        var wasRunning = Running;
        Running = false; steps.Clear(); current = null; Status = reason;
        if (wasRunning) Changed?.Invoke(reason);
    }
    private void SetStatus(string value) { Status = value; Changed?.Invoke(value); }
}
