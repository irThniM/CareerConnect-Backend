namespace CareerConnect.Domain.Entities;

public sealed class CandidateAiWallet
{
    public Guid UserId { get; set; }
    public int Credits { get; set; } = 1;
}

public sealed class CandidateAiOrder
{
    public string Reference { get; set; } = string.Empty;
    public Guid UserId { get; set; }
    public int Credits { get; set; }
    public long Amount { get; set; }
    public string LinesJson { get; set; } = "[]";
    public string Status { get; set; } = "PENDING";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class CandidateAiAnalysis
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public long JobId { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public string? ResultJson { get; set; }
}
