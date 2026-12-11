using System.ComponentModel.DataAnnotations;

namespace CareerConnect.Application.Auth.Requests;

public sealed class ChangePasswordRequestDto
{
    // Keep legacy passwords readable; only newly chosen passwords use BCrypt's 72-byte limit.
    public const int MaximumCurrentPasswordLength = 1024;

    [Required(ErrorMessage = "Vui lòng nhập mật khẩu hiện tại.")]
    [StringLength(MaximumCurrentPasswordLength, ErrorMessage = "Mật khẩu hiện tại quá dài.")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập mật khẩu mới.")]
    [StringLength(NewPasswordPolicy.MaximumBytes, MinimumLength = NewPasswordPolicy.MinimumLength,
        ErrorMessage = NewPasswordPolicy.ErrorMessage)]
    public string NewPassword { get; set; } = string.Empty;
}
