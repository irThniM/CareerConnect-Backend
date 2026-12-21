namespace CareerConnect.Application.Companies.Requests;

public sealed class UpdateCompanyMemberSettingsRequestDto
{
    public string FullName { get; set; } = string.Empty;
    public string? ContactEmail { get; set; }
    public string? ZaloNumber { get; set; }
    public string? FacebookUrl { get; set; }
    public bool ShowEmail { get; set; }
    public bool ShowZalo { get; set; }
    public bool? ShowZaloOnJobs { get; set; }
    public bool ShowFacebook { get; set; }
}
