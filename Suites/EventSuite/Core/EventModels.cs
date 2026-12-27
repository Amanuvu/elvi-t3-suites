namespace Elvi.EventSuite.Core;

public sealed record EventInboxItem(
    long Sequence,
    string Source,
    string Kind,
    string Priority,
    string Title,
    string Content,
    DateTime CreatedAt);

public sealed record EmitEventRequest(
    string? Source,
    string? Kind,
    string? Priority,
    string? Title,
    string Content,
    bool DirectQQ = false,
    long? TargetQQ = null,
    string? Mode = null);

public enum BombardTaskStatus
{
    Pending = 0,
    Bombarding = 1,
    Resolved = 2,
    Exhausted = 3,
    Stopped = 4,
}

public sealed class BombardTaskItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string TaskName { get; set; } = "";
    public string? Prompt { get; set; }
    public int IntervalSeconds { get; set; } = 30;
    public int MaxRounds { get; set; } = 5;
    public int CurrentRound { get; set; }
    public int EscalateRound { get; set; } = 3;
    public BombardTaskStatus Status { get; set; } = BombardTaskStatus.Bombarding;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime NextTriggerAt { get; set; } = DateTime.Now.AddSeconds(30);
    public DateTime? LastTriggeredAt { get; set; }
    public string? ResolveReason { get; set; }
}
