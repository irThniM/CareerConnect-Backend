using System.ComponentModel.DataAnnotations;

namespace CareerConnect.Application.Auth.Requests;

public sealed class ForgotPasswordRequestDto
{
    [Required, StringLength(255)]
    public string Email { get; set; } = string.Empty;
}
