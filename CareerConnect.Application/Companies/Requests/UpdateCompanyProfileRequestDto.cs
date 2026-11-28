namespace CareerConnect.Application.Companies.Requests;

public sealed class UpdateCompanyProfileRequestDto
{
    public string? Website { get; set; }
    public string? Industry { get; set; }
    public string? CompanySize { get; set; }
    public string? ContactEmail { get; set; }
    public string? PhoneNumber { get; set; }
    public string? Description { get; set; }
}
