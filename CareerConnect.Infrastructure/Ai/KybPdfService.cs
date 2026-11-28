using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Common;
using CareerConnect.Application.Companies.Exceptions;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using CloudinaryDotNet;
using CloudinaryDotNet.Actions;
using Microsoft.Extensions.Configuration;

namespace CareerConnect.Infrastructure.Ai
{
    public interface IKybPdfService
    {
        Task<bool> AutoVerifyPdfAsync(Guid userId, IFormFile documentFile);
    }

    public class KybPdfService : IKybPdfService
    {
        private readonly AppDbContext _context;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _config; // Thêm config để đọc API Key

        public KybPdfService(AppDbContext context, IHttpClientFactory httpClientFactory, IConfiguration config)
        {
            _context = context;
            _httpClientFactory = httpClientFactory;
            _config = config;
        }

        public async Task<bool> AutoVerifyPdfAsync(Guid userId, IFormFile documentFile)
        {
            if (documentFile.ContentType != "application/pdf")
            {
                throw new CompanyVerificationException("Hệ thống hiện tại chỉ hỗ trợ kiểm duyệt file PDF.");
            }

            string extractedTaxCode;
            using (var stream = documentFile.OpenReadStream())
                extractedTaxCode = BusinessLicensePdf.ReadTaxCode(stream);

            // 3. Gọi VietQR kiểm tra trạng thái và lấy thông tin Tên, Địa chỉ chuẩn
            var (isValid, apiCompanyName, apiCompanyAddress, apiTaxStatus) = await GetVietQrCompanyInfo(extractedTaxCode);
            if (!isValid)
            {
                throw new CompanyVerificationException($"Mã số thuế {extractedTaxCode} không tồn tại hoặc đã ngừng hoạt động trên hệ thống Thuế.");
            }

            // 4. Xử lý Logic Database
            var companyMember = await _context.CompanyMembers
                .Include(cm => cm.CompanyProfile)
                .ForEmployerProfile(userId)
                .FirstOrDefaultAsync();

            if (companyMember == null || companyMember.CompanyProfile == null)
                throw new CompanyVerificationException("Không tìm thấy hồ sơ doanh nghiệp.");

            var company = companyMember.CompanyProfile;
            if (company.Status == "BANNED" || companyMember.Status is not ("PENDING" or "ACTIVE")
                || companyMember.MemberRole != "OWNER")
            {
                throw new CompanyVerificationException("Hồ sơ doanh nghiệp hoặc thành viên đang bị khóa. Vui lòng liên hệ quản trị viên.");
            }

            // Kiểm tra khớp mã số thuế (nếu đã có)
            var registeredTaxCode = TaxCodeNormalizer.Normalize(company.TaxCode);
            if (registeredTaxCode is not null && registeredTaxCode != extractedTaxCode)
            {
                throw new CompanyVerificationException($"Mã số thuế trên giấy phép ({extractedTaxCode}) không khớp với hệ thống ({registeredTaxCode}).");
            }

            var taxCodeBelongsToAnotherCompany = await _context.CompanyProfiles
                .AnyAsync(otherCompany => otherCompany.Id != company.Id && otherCompany.TaxCode == extractedTaxCode);
            if (taxCodeBelongsToAnotherCompany)
            {
                throw new CompanyVerificationException("Mã số thuế này đã được liên kết với một công ty khác.");
            }

            // ================== UPLOAD PDF LÊN CLOUDINARY ==================
            var account = new Account(
                _config["CloudinarySettings:CloudName"],
                _config["CloudinarySettings:ApiKey"],
                _config["CloudinarySettings:ApiSecret"]
            );
            var cloudinary = new Cloudinary(account);

            // Phải mở lại Stream mới vì Stream cũ đã bị PdfPig đọc đến cuối file rồi
            string licenseUrl;
            using (var stream = documentFile.OpenReadStream())
            {
                var uploadParams = new ImageUploadParams()
                {
                    File = new FileDescription(documentFile.FileName, stream),
                    Folder = "CareerConnect/KYB_Licenses"
                };

                var uploadResult = await cloudinary.UploadAsync(uploadParams);

                if (uploadResult.Error != null || uploadResult.SecureUrl is null)
                    throw new InvalidOperationException("Chưa lưu được giấy phép vào kho lưu trữ.");

                // Gán link Cloudinary trả về vào Database
                licenseUrl = uploadResult.SecureUrl.ToString();
            }
            // ===============================================================

            return await SaveVerificationAsync(company, companyMember, userId, extractedTaxCode,
                apiCompanyName, apiCompanyAddress, apiTaxStatus, licenseUrl);
        }

        private async Task<bool> SaveVerificationAsync(CompanyProfile company, CompanyMember companyMember,
            Guid userId, string extractedTaxCode, string apiCompanyName, string apiCompanyAddress,
            string apiTaxStatus, string licenseUrl)
        {
            // No transaction is held across VietQR/Cloudinary. After those slow requests,
            // lock the company then member and reload their current state before granting credits.
            await using var transaction = await _context.Database.BeginTransactionAsync();
            var companyLocked = await _context.CompanyProfiles.Where(item => item.Id == company.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt));
            if (companyLocked != 1) throw VerificationChanged();
            var memberLocked = await _context.CompanyMembers.Where(item => item.Id == companyMember.Id
                    && item.CompanyId == company.Id && item.UserId == userId && item.MemberRole == "OWNER"
                    && (item.Status == "PENDING" || item.Status == "ACTIVE"))
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, item => item.Status));
            if (memberLocked != 1) throw VerificationChanged();

            await _context.Entry(company).ReloadAsync();
            await _context.Entry(companyMember).ReloadAsync();
            if (company.Status is not ("PENDING" or "ACTIVE")
                || companyMember.Status is not ("PENDING" or "ACTIVE") || companyMember.MemberRole != "OWNER"
                || companyMember.UserId != userId || companyMember.CompanyId != company.Id)
                throw VerificationChanged();
            var currentTaxCode = TaxCodeNormalizer.Normalize(company.TaxCode);
            if (currentTaxCode is not null && currentTaxCode != extractedTaxCode) throw VerificationChanged();
            var isFirstVerification = company.Status == "PENDING";
            company.LicensePdfUrl = licenseUrl;

            // 5. TỰ ĐỘNG ĐIỀN THÔNG TIN
            company.TaxCode = extractedTaxCode;
            company.TaxStatus = apiTaxStatus;

            if (!string.IsNullOrEmpty(apiCompanyName))
            {
                company.CompanyName = apiCompanyName;
            }

            if (!string.IsNullOrEmpty(apiCompanyAddress))
            {
                company.Address = apiCompanyAddress;
            }

            // 6. AUTO-APPROVE: Kích hoạt tài khoản
            if (isFirstVerification)
            {
                company.JobPostCreditsRemaining = CompanyProfile.InitialJobPostCredits;
            }
            company.Status = "ACTIVE";
            companyMember.Status = "ACTIVE";
            var profileUpdatedAt = DateTime.UtcNow;
            profileUpdatedAt = new DateTime(profileUpdatedAt.Ticks - profileUpdatedAt.Ticks % 10, DateTimeKind.Utc);
            company.UpdatedAt = profileUpdatedAt > company.UpdatedAt
                ? profileUpdatedAt : company.UpdatedAt.AddTicks(10);

            try
            {
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (DbUpdateException ex) when (DatabaseConstraintErrors.IsTaxCodeUniqueViolation(ex))
            {
                throw new CompanyVerificationException("Mã số thuế này vừa được liên kết với một công ty khác. Vui lòng kiểm tra lại.", true, ex);
            }

            return true;
        }

        private static CompanyVerificationException VerificationChanged() => new(
            "Hồ sơ doanh nghiệp hoặc quyền xác minh vừa thay đổi. Hãy tải lại hồ sơ trước khi thử lại.", true);

        // Hàm gộp: Trả về (Trạng thái, Tên công ty, Địa chỉ)
        private async Task<(bool IsValid, string Name, string Address, string TaxStatus)> GetVietQrCompanyInfo(string taxCode)
        {
            var client = _httpClientFactory.CreateClient();
            var response = await client.GetAsync($"https://api.vietqr.io/v2/business/{taxCode}");

            if (!response.IsSuccessStatusCode) return (false, "", "", "");

            var content = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;

            if (root.TryGetProperty("code", out var code) && code.GetString() == "00")
            {
                if (root.TryGetProperty("data", out var data))
                {
                    string status = data.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
                    bool isValid = status.Contains("đang hoạt động", StringComparison.OrdinalIgnoreCase);

                    // Bóc Tên và Địa chỉ
                    string name = data.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    string address = data.TryGetProperty("address", out var a) ? a.GetString() ?? "" : "";

                    return (isValid, name, address, status);
                }
            }
            return (false, "", "", "");
        }
    }
}
