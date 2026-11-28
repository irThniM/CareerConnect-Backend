using System.ComponentModel.DataAnnotations;

namespace CareerConnect.Application.Auth.Requests;

public sealed class GoogleLoginRequestDto
{
    [Required, MaxLength(16000)] public string Credential { get; set; } = "";
    [MaxLength(1024)] public string? LinkPassword { get; set; }
}

public sealed record VerifiedGoogleAccount(string Subject, string Email, string? Name, bool GoogleOwnsEmail);
