using System.Net.Mail;
using System.Text;
using CareerConnect.Application.Auth.Requests;
using CareerConnect.Application.Auth.Services;
using CareerConnect.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CareerConnect.Api.Controllers;

[ApiController]
[AllowAnonymous]
[EnableRateLimiting("password-recovery")]
[Route("api/auth/{portal:regex(^(candidate|employer)$)}")]
public sealed class PasswordRecoveryController(IAuthRecoveryService recovery, ILogger<PasswordRecoveryController> logger) : ControllerBase
{
    [HttpPost("forgot-password")]
    public async Task<IActionResult> Forgot(string portal, ForgotPasswordRequestDto request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var email = request.Email.Trim();
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email)
            return BadRequest(new { message = "Vui lòng nhập địa chỉ email hợp lệ." });

        if (!recovery.IsConfigured)
            return StatusCode(503, new { message = "Chức năng gửi email đặt lại mật khẩu tạm thời chưa sẵn sàng." });

        try
        {
            await recovery.RequestPasswordResetAsync(AccountFor(portal), email, cancellationToken);
            return Ok(new { message = "Nếu email đủ điều kiện, hệ thống sẽ gửi liên kết đặt lại mật khẩu." });
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError("Password recovery request failed ({ErrorType}).", error.GetType().Name);
            return StatusCode(503, new { message = "Chức năng gửi email đặt lại mật khẩu tạm thời chưa sẵn sàng." });
        }
    }

    [HttpPost("reset-password")]
    public async Task<IActionResult> Reset(string portal, ResetPasswordRequestDto request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (string.IsNullOrWhiteSpace(request.NewPassword) || request.NewPassword.Length < 8
            || Encoding.UTF8.GetByteCount(request.NewPassword) > ChangePasswordRequestDto.MaximumNewPasswordBytes)
            return BadRequest(new { message = "Mật khẩu mới cần ít nhất 8 ký tự và không quá 72 byte UTF-8." });

        if (request.Token.Length != 64 || !request.Token.All(Uri.IsHexDigit))
            return InvalidLink();

        try
        {
            if (!await recovery.ResetPasswordAsync(AccountFor(portal), request.Token, request.NewPassword, cancellationToken))
                return InvalidLink();
            return Ok(new { message = "Đã đặt lại mật khẩu. Hãy đăng nhập bằng mật khẩu mới." });
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError("Password reset failed ({ErrorType}).", error.GetType().Name);
            return StatusCode(503, new { message = "Chưa đặt lại được mật khẩu. Vui lòng thử lại sau." });
        }
    }

    private IActionResult InvalidLink() => BadRequest(new { message = "Liên kết không hợp lệ hoặc đã hết hạn. Hãy yêu cầu liên kết mới." });

    private static AccountType AccountFor(string portal) => string.Equals(portal, "employer", StringComparison.OrdinalIgnoreCase)
        ? AccountType.Employer : AccountType.Candidate;
}
