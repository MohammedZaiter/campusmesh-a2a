namespace Concierge;

/// <summary>One student conversation on one channel. Its CaseId is the A2A contextId shared by every task.</summary>
public sealed class Session(string id, string channel)
{
    public enum IdentityStep { None, AskStudentId, AskCode }

    public string Id { get; } = id;
    public string Channel { get; } = channel;
    public string CaseId { get; } = $"case-{Random.Shared.Next(1000, 9999)}";
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public string Language { get; set; } = "en";
    public string? StudentRef { get; set; }

    // Identity check (one-time code)
    public IdentityStep Step { get; set; }
    public string? CandidateId { get; set; }
    public string? ExpectedCode { get; set; }
    public int FailedCodes { get; set; }

    /// <summary>Request waiting for the identity check to finish.</summary>
    public PendingRequest? Waiting { get; set; }

    /// <summary>An agent task paused in input-required, waiting for the student's answer.</summary>
    public PausedTask? Paused { get; set; }

    /// <summary>Every A2A task in this case. Staff get this full history on handoff (Phase 5).</summary>
    public List<CaseEvent> History { get; } = [];
}

public sealed record PendingRequest(string Text, List<string> Skills);
public sealed record PausedTask(string Skill, string TaskId, string AgentName);
public sealed record CaseEvent(DateTimeOffset At, string Agent, string Skill, string TaskId, string State, string Note);
public sealed record LinkOut(string Label, string Url);

/// <summary>What one student message produced: replies, links, and the A2A trace shown in the demo panel.</summary>
public sealed class Turn(Action<string>? liveTrace = null)
{
    private readonly Lock _gate = new();
    public List<string> Messages { get; } = [];
    public List<string> Trace { get; } = [];
    public List<LinkOut> Links { get; } = [];

    public void Say(string text) { lock (_gate) Messages.Add(text); }
    public void Link(string label, string url) { lock (_gate) Links.Add(new(label, url)); }
    public void Log(string line)
    {
        lock (_gate) Trace.Add(line);
        liveTrace?.Invoke(line);
    }
}
