namespace CareerConnect.Application.Employer.Responses;

public sealed class EmployerDashboardDto
{
    public string CompanyName { get; set; } = string.Empty;
    public string? CompanyLogoUrl { get; set; }
    public string? MemberAvatarUrl { get; set; }
    public string MemberRole { get; set; } = string.Empty;
    public string CompanyStatus { get; set; } = string.Empty;
    public bool CompanyVerified { get; set; }
    public int JobPostCreditsRemaining { get; set; }
    public bool HasUnlimitedJobPosts { get; set; }
    public int TotalJobs { get; set; }
    public int OpenJobs { get; set; }
    public int PendingJobs { get; set; }
    public int ExpiredJobs { get; set; }
    public int ClosedJobs { get; set; }
    public List<EmployerDashboardJobDto> RecentJobs { get; set; } = new();
}

public sealed class EmployerDashboardJobDto
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Position { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? ApplicationDeadline { get; set; }
    public int ApplicationCount { get; set; }
}
