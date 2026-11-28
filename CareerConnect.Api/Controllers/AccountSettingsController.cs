using System.Security.Claims;
using System.Text;
using CareerConnect.Application.Auth.Requests;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Auth;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/Auth")]
public sealed class AccountSettingsController(
    AppDbContext context,
    PasswordHasher passwordHasher,
    ILogger<AccountSettingsController> logger) : ControllerBase
{
    [HttpPut("change-password")]
    public async Task<IActionResult> ChangePassword(
        [FromBody] ChangePasswordRequestDto? request,
        CancellationToken cancellationToken)
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (!Guid.TryParse(id, out var userId) || userId == Guid.Empty)
            return Unauthorized(new { message = "Phiên đăng nhập không hợp lệ." });

        if (request is null || string.IsNullOrWhiteSpace(request.CurrentPassword)
            || request.CurrentPassword.Length > ChangePasswordRequestDto.MaximumCurrentPasswordLength)
            return BadRequest(new { message = "Vui lòng nhập mật khẩu hiện tại hợp lệ." });
        if (string.IsNullOrWhiteSpace(request.NewPassword) || request.NewPassword.Length < 8
            || request.NewPassword.Length > ChangePasswordRequestDto.MaximumNewPasswordBytes
            || Encoding.UTF8.GetByteCount(request.NewPassword) > ChangePasswordRequestDto.MaximumNewPasswordBytes)
            return BadRequest(new { message = "Mật khẩu mới cần ít nhất 8 ký tự và không quá 72 byte UTF-8." });

        try
        {
            var account = await context.Users.AsNoTracking()
                .Where(user => user.Id == userId)
                .Select(user => new { user.PasswordHash, user.Status })
                .FirstOrDefaultAsync(cancellationToken);
            if (account is null || account.Status != UserStatus.Active)
                return Unauthorized(new { message = "Tài khoản không còn hoạt động. Vui lòng đăng nhập lại." });
            var currentHash = account.PasswordHash;
            if (string.IsNullOrWhiteSpace(currentHash))
                return BadRequest(new { message = "Tài khoản này chưa có mật khẩu để thay đổi." });

            try
            {
                if (!passwordHasher.VerifyPassword(request.CurrentPassword, currentHash))
                    return BadRequest(new { message = "Mật khẩu hiện tại không đúng." });
                if (passwordHasher.VerifyPassword(request.NewPassword, currentHash))
                    return BadRequest(new { message = "Mật khẩu mới phải khác mật khẩu hiện tại." });
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A legacy or malformed stored hash must not expose hashing errors to the caller.
                logger.LogWarning("Stored password could not be verified for account {UserId} ({ErrorType}).",
                    userId, exception.GetType().Name);
                return BadRequest(new { message = "Không thể xác minh mật khẩu hiện tại. Vui lòng dùng chức năng quên mật khẩu." });
            }

            var now = DateTimeOffset.UtcNow;
            var newHash = passwordHasher.HashPassword(request.NewPassword);
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            var changed = await context.Users
                .Where(user => user.Id == userId && user.Status == UserStatus.Active && user.PasswordHash == currentHash)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(user => user.PasswordHash, newHash)
                    .SetProperty(user => user.UpdatedAt, now), cancellationToken);
            if (changed != 1)
                return Conflict(new { message = "Thông tin tài khoản vừa thay đổi. Hãy đăng nhập lại." });

            await context.UserSessions
                .Where(session => session.UserId == userId && session.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.RevokedAt, now.UtcDateTime),
                    cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Password change failed for account {UserId}.", userId);
            return StatusCode(500, new { message = "Chưa đổi được mật khẩu. Vui lòng thử lại sau." });
        }

        return Ok(new { message = "Đã đổi mật khẩu. Hãy đăng nhập lại. Các phiên khác sẽ cần đăng nhập lại khi phiên truy cập hiện tại hết hạn." });
    }
}
