namespace CareerConnect.Domain.Entities;

/// <summary>In-app notification belonging to one account.</summary>
public sealed class Notification
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public string Type { get; set; } = "SYSTEM";
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string? TargetUrl { get; set; }
    public Guid? RequestId { get; set; }
    public bool IsRead { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public User User { get; set; } = null!;

    // Older records may contain long company names. Keep those labels within the notification budget.
    public static string Label(string value) => string.Concat(value.EnumerateRunes().Take(300));
}
