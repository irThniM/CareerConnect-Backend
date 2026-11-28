using System.ComponentModel.DataAnnotations;

namespace CareerConnect.Application.Auth.Requests;

public sealed class ChangePasswordRequestDto
{
    // Keep legacy passwords readable; only newly chosen passwords use BCrypt's 72-byte limit.
    public const int MaximumCurrentPasswordLength = 1024;
    public const int MaximumNewPasswordBytes = 72;

    [Required(ErrorMessage = "Vui lòng nhập mật khẩu hiện tại.")]
    [StringLength(MaximumCurrentPasswordLength, ErrorMessage = "Mật khẩu hiện tại quá dài.")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập mật khẩu mới.")]
    [StringLength(MaximumNewPasswordBytes, MinimumLength = 8,
        ErrorMessage = "Mật khẩu mới cần ít nhất 8 ký tự và không quá 72 byte UTF-8.")]
    public string NewPassword { get; set; } = string.Empty;
}
