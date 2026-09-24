namespace MarketPilot.Core.Tasks;

public enum PostprocessState { Idle, Requested, Granted, Running, Restoring, Failed }

/// <summary>Tracks one character-scoped IPC handoff. Reset never revives a cancelled token.</summary>
public sealed class PostprocessGate
{
    private ulong character;
    private CancellationToken token;
    public PostprocessState State { get; private set; }
    public bool Pending => State != PostprocessState.Idle;
    public bool OwnsTurn { get; private set; }

    public bool Request(ulong contentId, CancellationToken cancellation)
    {
        if (Pending || contentId == 0 || cancellation.IsCancellationRequested) return false;
        character = contentId; token = cancellation; State = PostprocessState.Requested;
        return true;
    }

    public bool Grant()
    {
        if (State != PostprocessState.Requested) return false;
        OwnsTurn = true; State = PostprocessState.Granted;
        return true;
    }

    public void Check(ulong? contentId, bool enabled)
    {
        if (!Pending || State == PostprocessState.Failed || token.IsCancellationRequested ||
            contentId != character || !enabled)
            throw new InvalidOperationException("Handoff cancelled, character changed, or integration disabled.");
    }

    public void BeginRun() { Require(PostprocessState.Granted); State = PostprocessState.Running; }
    public void BeginRestore() { Require(PostprocessState.Running); State = PostprocessState.Restoring; }
    public void Complete() { Require(PostprocessState.Restoring); ClearAfterAbort(); }
    public void Fail() => State = PostprocessState.Failed;
    // Call only after external tasks are disabled/aborted successfully, or completion acknowledged.
    public void ClearAfterAbort() { State = PostprocessState.Idle; OwnsTurn = false; character = 0; }
    private void Require(PostprocessState expected)
    {
        if (State != expected || token.IsCancellationRequested)
            throw new InvalidOperationException("Unexpected or cancelled handoff phase: " + State);
    }
}
