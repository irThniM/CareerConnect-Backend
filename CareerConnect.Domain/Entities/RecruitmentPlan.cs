namespace CareerConnect.Domain.Entities;

public sealed class RecruitmentPlan
{
    public long Id { get; set; }
    public long CompanyId { get; set; }
    public CompanyProfile Company { get; set; } = null!;
    public long? JobId { get; set; }
    public Job? Job { get; set; }
    public string Position { get; set; } = string.Empty;
    public string? Level { get; set; }
    public int Headcount { get; set; }
    public DateOnly? TargetDate { get; set; }
    public decimal? BudgetVnd { get; set; }
    public string? Note { get; set; }
    public string Status { get; set; } = "OPEN";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
