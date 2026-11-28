using CareerConnect.Application.Candidates.Services;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Infrastructure.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Globalization;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/CandidateProfile/me/avatar")]
public sealed class CandidateAvatarController(AppDbContext context, IAvatarStorageService storage, ILogger<CandidateAvatarController> logger) : ControllerBase
{
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(AvatarImageNormalizer.MaxBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = AvatarImageNormalizer.MaxBytes + 1024 * 1024)]
    public async Task<IActionResult> Upload(IFormFile? file, CancellationToken cancellationToken)
    {
        var denied = ValidateCandidate(out var userId);
        if (denied is not null) return denied;
        if (file is null || file.Length == 0 || file.Length > AvatarImageNormalizer.MaxBytes)
            return BadRequest(new { message = "Vui lòng chọn ảnh PNG, JPG hoặc WebP có dung lượng tối đa 5 MB." });
        byte[] normalized;
        try
        {
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, cancellationToken);
            normalized = AvatarImageNormalizer.Normalize(buffer.ToArray());
        }
        catch (InvalidDataException exception) { return BadRequest(new { message = exception.Message }); }
        var profile = await context.CandidateProfiles.AsNoTracking().Where(item => item.UserId == userId)
            .Select(item => new { item.Id, item.UserId, item.UpdatedAt, item.AvatarUrl }).FirstOrDefaultAsync(cancellationToken);
        if (profile is null) return NotFound(new { message = "Chưa tìm thấy hồ sơ ứng viên." });
        var stale = ValidateVersion(profile.UpdatedAt);
        if (stale is not null) return stale;
        StoredAvatarAsset asset;
        try
        {
            using var image = new MemoryStream(normalized, writable: false);
            asset = await storage.UploadAsync(profile.Id, image, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Avatar upload failed for candidate profile {ProfileId}.", profile.Id);
            return StatusCode(502, new { message = "Chưa lưu được ảnh đại diện. Ảnh hiện tại được giữ nguyên." });
        }
        var now = NextVersion(profile.UpdatedAt);
        try
        {
            var changed = await context.CandidateProfiles.Where(item => item.Id == profile.Id && item.UserId == userId
                    && item.UpdatedAt == profile.UpdatedAt && item.AvatarUrl == profile.AvatarUrl)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.AvatarUrl, asset.SecureUrl).SetProperty(item => item.UpdatedAt, now), cancellationToken);
            if (changed != 1)
            {
                await Cleanup(profile.Id, asset.SecureUrl);
                return Conflict(new { message = "Hồ sơ vừa thay đổi. Hãy tải lại trước khi đổi ảnh đại diện." });
            }
        }
        catch (Exception exception)
        {
            await Cleanup(profile.Id, asset.SecureUrl);
            if (exception is OperationCanceledException) throw;
            logger.LogError(exception, "Avatar metadata update failed for profile {ProfileId}.", profile.Id);
            return StatusCode(500, new { message = "Chưa xác nhận được việc lưu ảnh đại diện. Hãy tải lại hồ sơ trước khi thử lại." });
        }
        await Cleanup(profile.Id, profile.AvatarUrl);
        return Ok(new { avatarUrl = asset.SecureUrl, updatedAt = now });
    }

    [HttpDelete]
    public async Task<IActionResult> Delete(CancellationToken cancellationToken)
    {
        var denied = ValidateCandidate(out var userId);
        if (denied is not null) return denied;
        var profile = await context.CandidateProfiles.AsNoTracking().Where(item => item.UserId == userId)
            .Select(item => new { item.Id, item.UserId, item.UpdatedAt, item.AvatarUrl }).FirstOrDefaultAsync(cancellationToken);
        if (profile is null) return NotFound(new { message = "Chưa tìm thấy hồ sơ ứng viên." });
        var stale = ValidateVersion(profile.UpdatedAt);
        if (stale is not null) return stale;
        if (profile.AvatarUrl is null) return Ok(new { avatarUrl = (string?)null, updatedAt = profile.UpdatedAt });
        var now = NextVersion(profile.UpdatedAt);
        int changed;
        try
        {
            changed = await context.CandidateProfiles.Where(item => item.Id == profile.Id && item.UserId == userId
                    && item.UpdatedAt == profile.UpdatedAt && item.AvatarUrl == profile.AvatarUrl)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.AvatarUrl, (string?)null).SetProperty(item => item.UpdatedAt, now), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Avatar removal failed for profile {ProfileId}.", profile.Id);
            return StatusCode(500, new { message = "Chưa xác nhận được việc xóa ảnh đại diện. Hãy tải lại hồ sơ." });
        }
        if (changed != 1) return Conflict(new { message = "Hồ sơ vừa thay đổi. Hãy tải lại trước khi xóa ảnh đại diện." });
        await Cleanup(profile.Id, profile.AvatarUrl);
        return Ok(new { avatarUrl = (string?)null, updatedAt = now });
    }

    private IActionResult? ValidateCandidate(out Guid userId)
    {
        userId = Guid.Empty;
        var role = User.FindFirst("account_type")?.Value ?? User.FindFirst("AccountType")?.Value;
        if (!string.Equals(role, AccountType.Candidate.ToString(), StringComparison.OrdinalIgnoreCase))
            return StatusCode(403, new { message = "Chỉ tài khoản ứng viên mới được đổi ảnh đại diện." });
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub") ?? User.FindFirstValue("id") ?? User.FindFirstValue("UserId");
        return Guid.TryParse(id, out userId) && userId != Guid.Empty ? null : Unauthorized(new { message = "Phiên đăng nhập không hợp lệ." });
    }

    private async Task Cleanup(long profileId, string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            // A cancelled/failed response can race a successful database commit. Never delete
            // the image when the database might already be referencing it.
            if (await context.CandidateProfiles.AsNoTracking().AnyAsync(item => item.AvatarUrl == url, CancellationToken.None)) return;
            await storage.DeleteOwnedAsync(profileId, url, CancellationToken.None);
        }
        catch (Exception exception) { logger.LogWarning(exception, "Avatar cleanup failed for candidate profile {ProfileId}.", profileId); }
    }

    private IActionResult? ValidateVersion(DateTime current)
    {
        var value = Request.Headers["X-Profile-Updated-At"].ToString();
        if (value.Length is 0 or > 80 || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expected))
            return BadRequest(new { message = "Hãy tải lại hồ sơ trước khi đổi ảnh đại diện." });
        return expected.UtcDateTime == current ? null : Conflict(new { message = "Hồ sơ vừa thay đổi. Hãy tải lại trước khi đổi ảnh đại diện." });
    }

    private static DateTime NextVersion(DateTime previous)
    {
        var now = DateTime.UtcNow;
        now = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
        return now > previous ? now : previous.AddTicks(10);
    }
}
