using System.ComponentModel.DataAnnotations;

namespace CareerConnect.Application.Auth.Requests;

public class ResendCandidateOtpRequestDto
{
    [Required, StringLength(128)]
    public string RegistrationToken { get; set; } = string.Empty;
}

public sealed class ChangeCandidateRegistrationEmailRequestDto : ResendCandidateOtpRequestDto
{
    [Required, EmailAddress]
    public string Email { get; set; } = string.Empty;
}
