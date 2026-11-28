namespace CareerConnect.Domain.Entities;

/// <summary>Optional planned employer package and quota definition.</summary>
public sealed class Package
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int DurationDays { get; set; }
    public int? MemberLimit { get; set; }
    public int? JobPostLimit { get; set; }
    public int UpgradeDiscountPercent { get; set; } = 10;
    public string? PromotionName { get; set; }
    public int PromotionDiscountPercent { get; set; }
    public DateTimeOffset? PromotionStartsAt { get; set; }
    public DateTimeOffset? PromotionEndsAt { get; set; }
    public bool PromotionIsActive { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
