namespace CareerConnect.Domain.Entities;

public sealed class Message
{
    public long Id { get; set; }
    public long ConversationId { get; set; }
    public Guid SenderUserId { get; set; }
    public Guid ClientMessageId { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Conversation Conversation { get; set; } = null!;
    public User Sender { get; set; } = null!;
}
