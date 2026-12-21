namespace CareerConnect.Application.Companies.Responses;

public sealed class MyCompanyProfileResponseDto
{
    public string Status { get; set; } = string.Empty;
    public string? LicensePdfUrl { get; set; }
    public string? LogoUrl { get; set; }
    public string CompanyName { get; set; } = string.Empty;
    public string? TaxCode { get; set; }
    public string? TaxStatus { get; set; }
    public string? Address { get; set; }
    public string? Website { get; set; }
    public string? Industry { get; set; }
    public string? CompanySize { get; set; }
    public string? ContactEmail { get; set; }
    public string? PhoneNumber { get; set; }
    public string? Description { get; set; }
    public DateTime UpdatedAt { get; set; }
    public int JobPostCreditsRemaining { get; set; }
    public bool HasUnlimitedJobPosts { get; set; }

    public string MemberFullName { get; set; } = string.Empty;
    public string MemberRole { get; set; } = string.Empty;
    public string MemberStatus { get; set; } = string.Empty;
    public string? MemberContactEmail { get; set; }
    public string? MemberZaloNumber { get; set; }
    public string? MemberFacebookUrl { get; set; }
    public string? MemberAvatarUrl { get; set; }
    public bool MemberShowEmail { get; set; }
    public bool MemberShowZalo { get; set; }
    public bool MemberShowZaloOnJobs { get; set; }
    public bool MemberShowFacebook { get; set; }
}
