namespace CareerConnect.Application.Auth.Responses;

public sealed class CandidateOtpResponseDto
{
    public string Email { get; set; } = string.Empty;
    public string RegistrationToken { get; set; } = string.Empty;
    public int RetryAfterSeconds { get; set; }
}
