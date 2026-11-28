namespace CareerConnect.Domain.Entities;

public sealed class JobOffer
{
    public long Id { get; set; }
    public long ApplicationId { get; set; }
    public Guid SentByUserId { get; set; }
    public long GrossSalaryVnd { get; set; }
    public DateOnly StartDate { get; set; }
    public DateTimeOffset RespondBy { get; set; }
    public string? Terms { get; set; }
    public string Status { get; set; } = "PENDING";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RespondedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public JobApplication Application { get; set; } = null!;
    public User SentByUser { get; set; } = null!;
}
