using System.Text;

namespace CareerConnect.Application.Auth;

public static class NewPasswordPolicy
{
    public const int MinimumLength = 8;
    public const int MaximumBytes = 72;
    public const string ErrorMessage = "Mật khẩu mới cần ít nhất 8 ký tự và không quá 72 byte UTF-8.";

    public static bool IsValid(string? password) =>
        !string.IsNullOrWhiteSpace(password) && password.Length >= MinimumLength &&
        Encoding.UTF8.GetByteCount(password) <= MaximumBytes;
}
