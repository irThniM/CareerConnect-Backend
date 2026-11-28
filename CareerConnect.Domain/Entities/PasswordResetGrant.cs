namespace CareerConnect.Domain.Entities;

public sealed class PasswordResetGrant
{
    public Guid UserId { get; set; }
    public string? TokenHash { get; set; }
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset AccountUpdatedAt { get; set; }
    public User User { get; set; } = null!;
}
