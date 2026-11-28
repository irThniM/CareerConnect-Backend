namespace CareerConnect.Domain.Entities;

public sealed class PostInteraction
{
    public long PostId { get; set; }
    public Guid UserId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public Post Post { get; set; } = null!;
}
