namespace CareerConnect.Domain.Entities;

public sealed class EmployerSupportTicket
{
    public long Id { get; set; }
    public Guid RequestId { get; set; }
    public long CompanyId { get; set; }
    public CompanyProfile Company { get; set; } = null!;
    public Guid SubmittedBy { get; set; }
    public User Submitter { get; set; } = null!;
    public string Category { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string? Reply { get; set; }
    public DateTimeOffset? RepliedAt { get; set; }
    public Guid? RepliedBy { get; set; }
    public User? Responder { get; set; }
}
