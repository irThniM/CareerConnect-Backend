using System.ComponentModel.DataAnnotations;

namespace CareerConnect.Application.Auth.Requests;

public sealed class ResetPasswordRequestDto
{
    [Required, StringLength(64, MinimumLength = 64)]
    public string Token { get; set; } = string.Empty;
    [Required, StringLength(72, MinimumLength = 8)]
    public string NewPassword { get; set; } = string.Empty;
}
