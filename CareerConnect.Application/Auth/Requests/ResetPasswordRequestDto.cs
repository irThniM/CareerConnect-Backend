using System.ComponentModel.DataAnnotations;

namespace CareerConnect.Application.Auth.Requests;

public sealed class ResetPasswordRequestDto
{
    [Required, StringLength(64, MinimumLength = 64)]
    public string Token { get; set; } = string.Empty;
    [Required, StringLength(NewPasswordPolicy.MaximumBytes, MinimumLength = NewPasswordPolicy.MinimumLength,
        ErrorMessage = NewPasswordPolicy.ErrorMessage)]
    public string NewPassword { get; set; } = string.Empty;
}
