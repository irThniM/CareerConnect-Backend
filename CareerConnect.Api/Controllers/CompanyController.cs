using CareerConnect.Infrastructure.Ai; // Khai báo đường dẫn tới thư mục Ai
using CareerConnect.Application.Companies;
using CareerConnect.Application.Companies.Exceptions;
using CareerConnect.Application.Companies.Requests;
using CareerConnect.Application.Companies.Responses;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http; // Thêm thư viện để nhận file upload
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Globalization;
using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CareerConnect.Api.Controllers // Gói vào namespace cho chuẩn
{
    [ApiController]
    [Route("api/[controller]")]
    public class CompanyController : ControllerBase
    {
        private const long MaxLicenseBytes = 10 * 1024 * 1024;
        private readonly IHttpClientFactory _httpClientFactory;

        public CompanyController(IHttpClientFactory httpClientFactory)
        {
            _httpClientFactory = httpClientFactory;
        }

        [HttpGet("lookup-tax/{taxCode}")]
        public async Task<IActionResult> LookupTaxCode(string taxCode)
        {
            try
            {
                taxCode = TaxCodeNormalizer.Normalize(taxCode) ?? string.Empty;
                if (!TaxCodeNormalizer.IsValid(taxCode))
                {
                    return BadRequest(new { message = "Mã số thuế phải gồm 10 hoặc 13 chữ số." });
                }

                var client = _httpClientFactory.CreateClient();
                var response = await client.GetAsync($"https://api.vietqr.io/v2/business/{taxCode}");

                if (!response.IsSuccessStatusCode)
                {
                    return StatusCode(500, new { message = "Lỗi kết nối máy chủ VietQR." });
                }

                var content = await response.Content.ReadAsStringAsync();
                using var jsonDoc = JsonDocument.Parse(content);
                var root = jsonDoc.RootElement;

                if (root.TryGetProperty("code", out var codeEl) && codeEl.GetString() == "00")
                {
                    if (root.TryGetProperty("data", out var data))
                    {
                        string status = data.TryGetProperty("status", out var statusEl) ? statusEl.GetString() ?? "" : "";

                        if (!status.Contains("đang hoạt động", StringComparison.OrdinalIgnoreCase))
                        {
                            return BadRequest(new
                            {
                                message = $"Mã số thuế không hợp lệ hoặc đã đóng cửa. Trạng thái: {status}"
                            });
                        }

                        return Content(content, "application/json");
                    }
                }

                return BadRequest(new { message = "Không tìm thấy thông tin doanh nghiệp." });
            }
            catch (Exception)
            {
                return StatusCode(503, new { message = "Chưa tra cứu được thông tin doanh nghiệp. Vui lòng thử lại sau." });
            }
        }

        [HttpPost("verify-kyb")]
        [Authorize] // Bắt buộc user phải gửi Token hợp lệ
        [RequestSizeLimit(MaxLicenseBytes + 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxLicenseBytes + 1024 * 1024)]
        public async Task<IActionResult> VerifyCompanyKYB([FromServices] IKybPdfService kybPdfService,
            [FromServices] AppDbContext context, IFormFile? document, CancellationToken cancellationToken)
        {
            var denied = ValidateEmployer(out var userId);
            if (denied is not null) return denied;
            if (document is null || document.Length < 5 || document.Length > MaxLicenseBytes)
                return BadRequest(new { message = "Vui lòng chọn giấy phép PDF tối đa 10 MB." });
            if (document.ContentType != "application/pdf" || !string.Equals(Path.GetExtension(document.FileName), ".pdf", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Giấy phép cần là file PDF." });

            var signature = new byte[5];
            await using (var stream = document.OpenReadStream())
            {
                await stream.ReadExactlyAsync(signature, cancellationToken);
                if (!signature.AsSpan().SequenceEqual("%PDF-"u8))
                    return BadRequest(new { message = "File giấy phép không có định dạng PDF hợp lệ." });
            }

            var member = await FindMyMemberAsync(context, userId, cancellationToken);
            if (member is null) return NotFound(new { message = "Bạn chưa có hồ sơ doanh nghiệp." });
            if (!IsUsableMember(member) || member.CompanyProfile.Status == "BANNED")
                return StatusCode(403, new { message = "Hồ sơ doanh nghiệp đang bị tạm khóa." });
            if (member.MemberRole != "OWNER")
                return StatusCode(403, new { message = "Chỉ chủ doanh nghiệp được xác minh giấy phép." });

            try
            {
                bool result = await kybPdfService.AutoVerifyPdfAsync(userId, document);

                if (result)
                {
                    return Ok(new { message = "Hệ thống đã xác minh tài liệu thành công. Tài khoản doanh nghiệp đã được KÍCH HOẠT!" });
                }

                return BadRequest(new { message = "Tài liệu không hợp lệ." });
            }
            catch (CompanyVerificationException exception)
            {
                return StatusCode(exception.IsConflict ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest,
                    new { message = exception.Message });
            }
            catch (Exception)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new { message = "Chưa thể hoàn tất xác minh giấy phép. Hãy tải lại hồ sơ để kiểm tra và thử lại sau." });
            }
        }

        [HttpGet("my-profile")]
        [Authorize]
        public async Task<IActionResult> GetMyCompanyProfile([FromServices] AppDbContext context, CancellationToken cancellationToken)
        {
            var denied = ValidateEmployer(out var userId);
            if (denied is not null) return denied;
            var member = await FindMyMemberAsync(context, userId, cancellationToken);
            if (member is null) return NotFound(new { message = "Bạn chưa có hồ sơ doanh nghiệp." });
            if (!IsUsableMember(member)) return StatusCode(403, new { message = "Tài khoản doanh nghiệp đang bị tạm khóa." });
            return Ok(await BuildProfileResponseAsync(context, member, cancellationToken));
        }

        [HttpPut("my-profile")]
        [Authorize]
        public async Task<IActionResult> UpdateMyCompanyProfile(
            [FromServices] AppDbContext context, [FromBody] UpdateCompanyProfileRequestDto? request,
            CancellationToken cancellationToken)
        {
            var denied = ValidateEmployer(out var userId);
            if (denied is not null) return denied;
            if (request is null) return BadRequest(new { message = "Thiếu thông tin hồ sơ công ty." });
            if (!TryReadExpectedVersion(out var expected))
                return BadRequest(new { message = "Hãy tải lại hồ sơ trước khi lưu thay đổi." });

            var website = Normalize(request.Website);
            var industry = Normalize(request.Industry);
            var companySize = Normalize(request.CompanySize);
            var contactEmail = Normalize(request.ContactEmail);
            var phone = Normalize(request.PhoneNumber);
            var description = Normalize(request.Description);
            if (website?.Length > 500 || website is not null && !IsWebUrl(website))
                return BadRequest(new { message = "Website cần là địa chỉ HTTP(S) hợp lệ, tối đa 500 ký tự." });
            if (industry?.Length > 160 || companySize?.Length > 80 || description?.Length > 5000)
                return BadRequest(new { message = "Ngành nghề, quy mô hoặc mô tả vượt quá độ dài cho phép." });
            if (contactEmail?.Length > 254 || contactEmail is not null && !IsEmail(contactEmail))
                return BadRequest(new { message = "Email liên hệ không hợp lệ." });
            if (phone?.Length > 30 || phone is not null && !IsPhone(phone))
                return BadRequest(new { message = "Số điện thoại liên hệ không hợp lệ." });

            var member = await FindMyMemberAsync(context, userId, cancellationToken);
            if (member is null) return NotFound(new { message = "Bạn chưa có hồ sơ doanh nghiệp." });
            if (!IsUsableMember(member) || member.CompanyProfile.Status == "BANNED")
                return StatusCode(403, new { message = "Hồ sơ doanh nghiệp đang bị tạm khóa." });
            if (member.MemberRole != "OWNER")
                return StatusCode(403, new { message = "Chỉ chủ doanh nghiệp được sửa thông tin công ty." });
            if (member.CompanyProfile.UpdatedAt != expected) return Conflict(ProfileChanged());

            var now = NextVersion(member.CompanyProfile.UpdatedAt);
            var changed = await context.CompanyProfiles
                .Where(company => company.Id == member.CompanyId && company.UpdatedAt == expected
                    && company.Status != "BANNED" && context.CompanyMembers.Any(owner => owner.CompanyId == company.Id
                        && owner.Id == member.Id && owner.UserId == userId && owner.MemberRole == "OWNER"
                        && (owner.Status == "PENDING" || owner.Status == "ACTIVE")))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(company => company.Website, website)
                    .SetProperty(company => company.Industry, industry)
                    .SetProperty(company => company.CompanySize, companySize)
                    .SetProperty(company => company.ContactEmail, contactEmail)
                    .SetProperty(company => company.PhoneNumber, phone)
                    .SetProperty(company => company.Description, description)
                    .SetProperty(company => company.UpdatedAt, now), cancellationToken);
            if (changed != 1) return Conflict(ProfileChanged());
            var updatedMember = await FindMyMemberAsync(context, userId, cancellationToken);
            return Ok(await BuildProfileResponseAsync(context, updatedMember!, cancellationToken));
        }

        [HttpPut("my-member-settings")]
        [Authorize]
        public async Task<IActionResult> UpdateMyMemberSettings(
            [FromServices] AppDbContext context, [FromBody] UpdateCompanyMemberSettingsRequestDto? request,
            CancellationToken cancellationToken)
        {
            var denied = ValidateEmployer(out var userId);
            if (denied is not null) return denied;
            if (request is null) return BadRequest(new { message = "Thiếu thông tin người phụ trách." });
            if (!TryReadExpectedVersion(out var expected))
                return BadRequest(new { message = "Hãy tải lại hồ sơ trước khi lưu thay đổi." });

            var fullName = Normalize(request.FullName);
            var contactEmail = Normalize(request.ContactEmail);
            var zaloNumber = Normalize(request.ZaloNumber);
            var facebookUrl = Normalize(request.FacebookUrl);
            if (fullName is null || fullName.Length > 150)
                return BadRequest(new { message = "Tên người phụ trách phải có từ 1 đến 150 ký tự." });
            if (contactEmail?.Length > 254 || contactEmail is not null && !IsEmail(contactEmail))
                return BadRequest(new { message = "Email người phụ trách không hợp lệ." });
            if (zaloNumber?.Length > 30 || zaloNumber is not null && !IsPhone(zaloNumber))
                return BadRequest(new { message = "Số Zalo không hợp lệ." });
            if (facebookUrl?.Length > 500 || facebookUrl is not null && !IsFacebookUrl(facebookUrl))
                return BadRequest(new { message = "Đường dẫn Facebook không hợp lệ." });

            var member = await FindMyMemberAsync(context, userId, cancellationToken);
            if (member is null) return NotFound(new { message = "Bạn chưa có hồ sơ doanh nghiệp." });
            if (!IsUsableMember(member) || member.CompanyProfile.Status == "BANNED")
                return StatusCode(403, new { message = "Hồ sơ doanh nghiệp đang bị tạm khóa." });
            if (member.CompanyProfile.UpdatedAt != expected) return Conflict(ProfileChanged());

            var visibility = ContactVisibilityPolicy.Serialize(new CompanyContactVisibility(
                request.ShowEmail, request.ShowZalo, request.ShowFacebook,
                request.ShowZaloOnJobs ?? ContactVisibilityPolicy.Parse(member.ContactVisibility).ShowZaloOnJobs));
            var now = NextVersion(member.CompanyProfile.UpdatedAt);
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            var claimed = await context.CompanyProfiles
                .Where(company => company.Id == member.CompanyId && company.UpdatedAt == expected
                    && company.Status != "BANNED" && context.CompanyMembers.Any(ownMember => ownMember.CompanyId == company.Id
                        && ownMember.UserId == userId && ownMember.Id == member.Id
                        && (ownMember.Status == "PENDING" || ownMember.Status == "ACTIVE")))
                .ExecuteUpdateAsync(setters => setters.SetProperty(company => company.UpdatedAt, now), cancellationToken);
            if (claimed != 1) return Conflict(ProfileChanged());
            var changed = await context.CompanyMembers
                .Where(ownMember => ownMember.Id == member.Id && ownMember.UserId == userId && ownMember.CompanyId == member.CompanyId
                    && (ownMember.Status == "PENDING" || ownMember.Status == "ACTIVE"))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(ownMember => ownMember.FullName, fullName)
                    .SetProperty(ownMember => ownMember.ContactEmail, contactEmail)
                    .SetProperty(ownMember => ownMember.ZaloNumber, zaloNumber)
                    .SetProperty(ownMember => ownMember.FacebookUrl, facebookUrl)
                    .SetProperty(ownMember => ownMember.ContactVisibility, visibility), cancellationToken);
            if (changed != 1) return Conflict(ProfileChanged());
            await transaction.CommitAsync(cancellationToken);
            var updatedMember = await FindMyMemberAsync(context, userId, cancellationToken);
            return Ok(await BuildProfileResponseAsync(context, updatedMember!, cancellationToken));
        }

        private IActionResult? ValidateEmployer(out Guid userId)
        {
            userId = Guid.Empty;
            if (User.FindFirst("account_type")?.Value != AccountType.Employer.ToString())
                return StatusCode(403, new { message = "Chỉ tài khoản nhà tuyển dụng mới được xem hồ sơ công ty." });
            var claim = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")
                ?? User.FindFirstValue("id") ?? User.FindFirstValue("UserId");
            return Guid.TryParse(claim, out userId) && userId != Guid.Empty
                ? null : Unauthorized(new { message = "Phiên đăng nhập không hợp lệ." });
        }

        private bool TryReadExpectedVersion(out DateTime expected)
        {
            expected = default;
            var value = Request.Headers["X-Company-Updated-At"].ToString();
            if (value.Length is 0 or > 80 || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)) return false;
            expected = parsed.UtcDateTime;
            return true;
        }

        private static async Task<CompanyMember?> FindMyMemberAsync(AppDbContext context, Guid userId,
            CancellationToken cancellationToken) => await context.CompanyMembers.AsNoTracking()
            .Include(member => member.CompanyProfile)
            .ForEmployerProfile(userId)
            .FirstOrDefaultAsync(cancellationToken);

        private static bool IsUsableMember(CompanyMember member) => member.Status is "PENDING" or "ACTIVE";
        private static object ProfileChanged() => new { message = "Hồ sơ vừa thay đổi. Hãy tải lại trước khi lưu." };
        private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        private static bool IsWebUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "http" && uri.Host.Length > 0 && string.IsNullOrEmpty(uri.UserInfo);
        private static bool IsFacebookUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme == "https" && string.IsNullOrEmpty(uri.UserInfo)
            && (uri.Host.Equals("facebook.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".facebook.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("fb.com", StringComparison.OrdinalIgnoreCase));
        private static bool IsEmail(string value) => MailAddress.TryCreate(value, out var parsed)
            && string.Equals(parsed.Address, value, StringComparison.OrdinalIgnoreCase);
        private static bool IsPhone(string value) => Regex.IsMatch(value, @"^\+?[0-9][0-9\s().-]{5,29}$", RegexOptions.CultureInvariant);

        private static DateTime NextVersion(DateTime previous)
        {
            var now = DateTime.UtcNow;
            now = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
            return now > previous ? now : previous.AddTicks(10);
        }

        private static async Task<MyCompanyProfileResponseDto> BuildProfileResponseAsync(
            AppDbContext context, CompanyMember member, CancellationToken cancellationToken)
        {
            var company = member.CompanyProfile;
            var now = DateTimeOffset.UtcNow;
            var paidQuotas = await context.CompanySubscriptions.AsNoTracking()
                .Where(subscription => subscription.CompanyId == company.Id && subscription.Status == "ACTIVE"
                    && subscription.StartAt <= now && subscription.EndAt > now)
                .Select(subscription => subscription.RemainingJobPosts)
                .ToListAsync(cancellationToken);
            var visible = ContactVisibilityPolicy.Parse(member.ContactVisibility);
            return new MyCompanyProfileResponseDto
            {
                Status = company.Status,
                LicensePdfUrl = company.LicensePdfUrl,
                LogoUrl = company.LogoUrl,
                CompanyName = company.CompanyName,
                TaxCode = company.TaxCode,
                TaxStatus = company.TaxStatus,
                Address = company.Address,
                Website = company.Website,
                Industry = company.Industry,
                CompanySize = company.CompanySize,
                ContactEmail = company.ContactEmail,
                PhoneNumber = company.PhoneNumber,
                Description = company.Description,
                UpdatedAt = company.UpdatedAt,
                JobPostCreditsRemaining = company.JobPostCreditsRemaining + paidQuotas.Where(quota => quota.HasValue).Sum(quota => quota!.Value),
                HasUnlimitedJobPosts = paidQuotas.Any(quota => quota is null),
                MemberFullName = member.FullName,
                MemberRole = member.MemberRole,
                MemberStatus = member.Status,
                MemberContactEmail = member.ContactEmail,
                MemberZaloNumber = member.ZaloNumber,
                MemberFacebookUrl = member.FacebookUrl,
                MemberAvatarUrl = member.AvatarUrl,
                MemberShowEmail = visible.ShowEmail,
                MemberShowZalo = visible.ShowZalo,
                MemberShowZaloOnJobs = visible.ShowZaloOnJobs,
                MemberShowFacebook = visible.ShowFacebook
            };
        }
    }
}
