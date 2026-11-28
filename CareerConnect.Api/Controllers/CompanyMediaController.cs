using CareerConnect.Application.Companies.Services;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Infrastructure.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Security.Claims;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/Company/me")]
public sealed class CompanyMediaController(
    AppDbContext context,
    ICompanyMediaStorageService storage,
    ILogger<CompanyMediaController> logger) : ControllerBase
{
    [HttpPost("logo")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(AvatarImageNormalizer.MaxBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = AvatarImageNormalizer.MaxBytes + 1024 * 1024)]
    public async Task<IActionResult> UploadLogo(IFormFile? file, CancellationToken cancellationToken)
    {
        var denied = ValidateEmployer(out var userId);
        if (denied is not null) return denied;
        var invalidFile = ValidateFile(file);
        if (invalidFile is not null) return invalidFile;
        var company = await FindOwnedCompanyAsync(userId, cancellationToken);
        if (company is null) return ForbidOrMissing();
        var stale = ValidateCompanyVersion(company.UpdatedAt);
        if (stale is not null) return stale;

        StoredCompanyImage asset;
        try
        {
            await using var image = file!.OpenReadStream();
            asset = await storage.UploadLogoAsync(company.Id, image, cancellationToken);
        }
        catch (InvalidDataException exception) { return BadRequest(new { message = exception.Message }); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Company logo upload failed for company {CompanyId}.", company.Id);
            return StatusCode(502, new { message = "Chưa lưu được logo. Logo hiện tại được giữ nguyên." });
        }

        var now = NextVersion(company.UpdatedAt);
        try
        {
            var changed = await context.CompanyProfiles.Where(item => item.Id == company.Id && item.Status != "BANNED"
                    && item.UpdatedAt == company.UpdatedAt && item.LogoUrl == company.LogoUrl
                    && context.CompanyMembers.Any(member => member.Id == company.MemberId && member.CompanyId == item.Id && member.UserId == userId
                        && member.MemberRole == "OWNER" && (member.Status == "ACTIVE" || member.Status == "PENDING")))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.LogoUrl, asset.SecureUrl)
                    .SetProperty(item => item.UpdatedAt, now), cancellationToken);
            if (changed != 1)
            {
                await CleanupLogoAsync(company.Id, asset.SecureUrl);
                return Conflict(new { message = "Hồ sơ công ty vừa thay đổi. Hãy tải lại trước khi đổi logo." });
            }
        }
        catch (Exception exception)
        {
            await CleanupLogoAsync(company.Id, asset.SecureUrl);
            if (exception is OperationCanceledException) throw;
            logger.LogError(exception, "Company logo metadata update failed for company {CompanyId}.", company.Id);
            return StatusCode(500, new { message = "Chưa xác nhận được logo mới. Hãy tải lại hồ sơ." });
        }
        await CleanupLogoAsync(company.Id, company.LogoUrl);
        return Ok(new { logoUrl = asset.SecureUrl, updatedAt = now });
    }

    [HttpDelete("logo")]
    public async Task<IActionResult> DeleteLogo(CancellationToken cancellationToken)
    {
        var denied = ValidateEmployer(out var userId);
        if (denied is not null) return denied;
        var company = await FindOwnedCompanyAsync(userId, cancellationToken);
        if (company is null) return ForbidOrMissing();
        var stale = ValidateCompanyVersion(company.UpdatedAt);
        if (stale is not null) return stale;
        if (company.LogoUrl is null) return Ok(new { logoUrl = (string?)null, updatedAt = company.UpdatedAt });

        var now = NextVersion(company.UpdatedAt);
        int changed;
        try
        {
            changed = await context.CompanyProfiles.Where(item => item.Id == company.Id && item.Status != "BANNED"
                    && item.UpdatedAt == company.UpdatedAt && item.LogoUrl == company.LogoUrl
                    && context.CompanyMembers.Any(member => member.Id == company.MemberId && member.CompanyId == item.Id && member.UserId == userId
                        && member.MemberRole == "OWNER" && (member.Status == "ACTIVE" || member.Status == "PENDING")))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.LogoUrl, (string?)null)
                    .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Company logo removal failed for company {CompanyId}.", company.Id);
            return StatusCode(500, new { message = "Chưa xác nhận được việc xóa logo. Hãy tải lại hồ sơ." });
        }
        if (changed != 1) return Conflict(new { message = "Hồ sơ công ty vừa thay đổi. Hãy tải lại trước khi xóa logo." });
        await CleanupLogoAsync(company.Id, company.LogoUrl);
        return Ok(new { logoUrl = (string?)null, updatedAt = now });
    }

    [HttpPost("member-avatar")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(AvatarImageNormalizer.MaxBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = AvatarImageNormalizer.MaxBytes + 1024 * 1024)]
    public async Task<IActionResult> UploadMemberAvatar(IFormFile? file, CancellationToken cancellationToken)
    {
        var denied = ValidateEmployer(out var userId);
        if (denied is not null) return denied;
        var invalidFile = ValidateFile(file);
        if (invalidFile is not null) return invalidFile;
        var member = await FindOwnMemberAsync(userId, cancellationToken);
        if (member is null) return ForbidOrMissing();

        StoredCompanyImage asset;
        try
        {
            await using var image = file!.OpenReadStream();
            asset = await storage.UploadMemberAvatarAsync(member.Id, image, cancellationToken);
        }
        catch (InvalidDataException exception) { return BadRequest(new { message = exception.Message }); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Recruiter avatar upload failed for member {MemberId}.", member.Id);
            return StatusCode(502, new { message = "Chưa lưu được ảnh người phụ trách. Ảnh hiện tại được giữ nguyên." });
        }

        try
        {
            var changed = await context.CompanyMembers.Where(item => item.Id == member.Id && item.UserId == userId
                    && (item.Status == "ACTIVE" || item.Status == "PENDING") && item.AvatarUrl == member.AvatarUrl
                    && context.CompanyProfiles.Any(company => company.Id == item.CompanyId && company.Status != "BANNED"))
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.AvatarUrl, asset.SecureUrl), cancellationToken);
            if (changed != 1)
            {
                await CleanupMemberAsync(member.Id, asset.SecureUrl);
                return Conflict(new { message = "Ảnh người phụ trách vừa thay đổi. Hãy tải lại trước khi đổi ảnh." });
            }
        }
        catch (Exception exception)
        {
            await CleanupMemberAsync(member.Id, asset.SecureUrl);
            if (exception is OperationCanceledException) throw;
            logger.LogError(exception, "Recruiter avatar metadata update failed for member {MemberId}.", member.Id);
            return StatusCode(500, new { message = "Chưa xác nhận được ảnh mới. Hãy tải lại hồ sơ." });
        }
        await CleanupMemberAsync(member.Id, member.AvatarUrl);
        return Ok(new { memberAvatarUrl = asset.SecureUrl });
    }

    [HttpDelete("member-avatar")]
    public async Task<IActionResult> DeleteMemberAvatar(CancellationToken cancellationToken)
    {
        var denied = ValidateEmployer(out var userId);
        if (denied is not null) return denied;
        var member = await FindOwnMemberAsync(userId, cancellationToken);
        if (member is null) return ForbidOrMissing();
        if (member.AvatarUrl is null) return Ok(new { memberAvatarUrl = (string?)null });

        int changed;
        try
        {
            changed = await context.CompanyMembers.Where(item => item.Id == member.Id && item.UserId == userId
                    && (item.Status == "ACTIVE" || item.Status == "PENDING") && item.AvatarUrl == member.AvatarUrl
                    && context.CompanyProfiles.Any(company => company.Id == item.CompanyId && company.Status != "BANNED"))
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.AvatarUrl, (string?)null), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Recruiter avatar removal failed for member {MemberId}.", member.Id);
            return StatusCode(500, new { message = "Chưa xác nhận được việc xóa ảnh. Hãy tải lại hồ sơ." });
        }
        if (changed != 1) return Conflict(new { message = "Ảnh người phụ trách vừa thay đổi. Hãy tải lại trước khi xóa ảnh." });
        await CleanupMemberAsync(member.Id, member.AvatarUrl);
        return Ok(new { memberAvatarUrl = (string?)null });
    }

    private IActionResult? ValidateEmployer(out Guid userId)
    {
        userId = Guid.Empty;
        if (!string.Equals(User.FindFirst("account_type")?.Value, AccountType.Employer.ToString(), StringComparison.Ordinal))
            return StatusCode(403, new { message = "Chỉ tài khoản doanh nghiệp mới được đổi ảnh hồ sơ." });
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return Guid.TryParse(id, out userId) && userId != Guid.Empty
            ? null : Unauthorized(new { message = "Phiên đăng nhập không hợp lệ." });
    }

    private IActionResult? ValidateFile(IFormFile? file)
        => file is null || file.Length == 0 || file.Length > AvatarImageNormalizer.MaxBytes
            ? BadRequest(new { message = "Vui lòng chọn ảnh PNG, JPG hoặc WebP có dung lượng tối đa 5 MB." }) : null;

    private IActionResult? ValidateCompanyVersion(DateTime current)
    {
        var value = Request.Headers["X-Company-Updated-At"].ToString();
        if (value.Length is 0 or > 80 || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expected))
            return BadRequest(new { message = "Hãy tải lại hồ sơ công ty trước khi đổi logo." });
        return expected.UtcDateTime == current
            ? null : Conflict(new { message = "Hồ sơ công ty vừa thay đổi. Hãy tải lại trước khi đổi logo." });
    }

    private async Task<CompanyImageRow?> FindOwnedCompanyAsync(Guid userId, CancellationToken cancellationToken)
    {
        var member = await context.CompanyMembers.AsNoTracking()
            .ForEmployerProfile(userId)
            .Select(item => new { item.Id, item.MemberRole, item.Status,
                CompanyStatus = item.CompanyProfile.Status, item.CompanyId,
                item.CompanyProfile.UpdatedAt, item.CompanyProfile.LogoUrl })
            .FirstOrDefaultAsync(cancellationToken);
        if (member is null || member.MemberRole != "OWNER" || member.Status is not ("ACTIVE" or "PENDING")
            || member.CompanyStatus == "BANNED") return null;
        return new CompanyImageRow(member.CompanyId, member.Id, member.UpdatedAt, member.LogoUrl);
    }

    private async Task<MemberImageRow?> FindOwnMemberAsync(Guid userId, CancellationToken cancellationToken)
    {
        var member = await context.CompanyMembers.AsNoTracking()
            .ForEmployerProfile(userId)
            .Select(item => new { item.Id, item.Status, item.AvatarUrl,
                CompanyStatus = item.CompanyProfile.Status })
            .FirstOrDefaultAsync(cancellationToken);
        if (member is null || member.Status is not ("ACTIVE" or "PENDING") || member.CompanyStatus == "BANNED")
            return null;
        return new MemberImageRow(member.Id, member.AvatarUrl);
    }

    private IActionResult ForbidOrMissing()
        => StatusCode(403, new { message = "Bạn không có quyền thay đổi ảnh của doanh nghiệp này." });

    private async Task CleanupLogoAsync(long companyId, string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            if (await context.CompanyProfiles.AsNoTracking().AnyAsync(item => item.LogoUrl == url, CancellationToken.None)) return;
            await storage.DeleteOwnedLogoAsync(companyId, url, CancellationToken.None);
        }
        catch (Exception exception) { logger.LogWarning(exception, "Company logo cleanup failed for {CompanyId}.", companyId); }
    }

    private async Task CleanupMemberAsync(long memberId, string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            if (await context.CompanyMembers.AsNoTracking().AnyAsync(item => item.AvatarUrl == url, CancellationToken.None)) return;
            await storage.DeleteOwnedMemberAvatarAsync(memberId, url, CancellationToken.None);
        }
        catch (Exception exception) { logger.LogWarning(exception, "Recruiter avatar cleanup failed for {MemberId}.", memberId); }
    }

    private static DateTime NextVersion(DateTime previous)
    {
        var now = DateTime.UtcNow;
        now = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
        return now > previous ? now : previous.AddTicks(10);
    }

    private sealed record CompanyImageRow(long Id, long MemberId, DateTime UpdatedAt, string? LogoUrl);
    private sealed record MemberImageRow(long Id, string? AvatarUrl);
}
