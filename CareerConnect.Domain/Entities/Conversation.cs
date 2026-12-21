namespace CareerConnect.Domain.Entities;

public sealed class Conversation
{
    public long Id { get; set; }
    public long JobId { get; set; }
    public Guid CandidateUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Job Job { get; set; } = null!;
    public User Candidate { get; set; } = null!;
    public ICollection<Message> Messages { get; set; } = new List<Message>();
}
