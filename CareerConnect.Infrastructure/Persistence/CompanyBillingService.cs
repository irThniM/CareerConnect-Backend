using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using static CareerConnect.Infrastructure.Persistence.VnpaySigning;
using System.Text.Json;
using CareerConnect.Application.Billing.Responses;
using CareerConnect.Application.Billing.Services;
using CareerConnect.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CareerConnect.Infrastructure.Persistence;

public sealed class CompanyBillingService : ICompanyBillingService
{
    private const string VnpayProvider = "VNPAY";
    private readonly AppDbContext _context;
    private readonly IConfiguration _configuration;

    public CompanyBillingService(AppDbContext context, IConfiguration configuration)
    {
        _context = context;
        _configuration = configuration;
    }

    public async Task<IReadOnlyList<CompanyPackageDto>> GetActivePackagesAsync(CancellationToken cancellationToken = default)
    {
        return await _context.Packages
            .AsNoTracking()
            .Where(package => package.IsActive)
            .OrderBy(package => package.Price)
            .Select(package => new CompanyPackageDto
            {
                Id = package.Id,
                Name = package.Name,
                Description = package.Description,
                Price = package.Price,
                DurationDays = package.DurationDays,
                MemberLimit = package.MemberLimit,
                JobPostLimit = package.JobPostLimit,
                UpgradeDiscountPercent = package.UpgradeDiscountPercent,
                PromotionName = package.PromotionName,
                PromotionDiscountPercent = package.PromotionDiscountPercent,
                PromotionStartsAt = package.PromotionStartsAt,
                PromotionEndsAt = package.PromotionEndsAt,
                PromotionIsActive = package.PromotionIsActive
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<CompanyCheckoutDto> CreateSandboxCheckoutAsync(
        Guid companyUserId,
        long packageId,
        string clientIpAddress,
        CancellationToken cancellationToken = default,
        decimal? expectedAmount = null)
    {
        var company = await GetActiveCompanyForUserAsync(companyUserId, cancellationToken, requireOwner: true);
        var package = await _context.Packages
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == packageId && item.IsActive, cancellationToken)
            ?? throw new InvalidOperationException("Gói dịch vụ không tồn tại hoặc đã ngừng bán.");

        if (package.Price < 5_000m)
        {
            throw new InvalidOperationException("Số tiền thanh toán Sandbox tối thiểu là 5.000 VND.");
        }
        if (package.Price != decimal.Truncate(package.Price) || package.DurationDays <= 0
            || package.JobPostLimit is <= 0 || package.MemberLimit is <= 0)
        {
            throw new InvalidOperationException("Cấu hình gói dịch vụ không hợp lệ. Hãy kiểm tra giá, thời hạn và các hạn mức.");
        }

        var now = DateTimeOffset.UtcNow;
        var currentSubscription = await _context.CompanySubscriptions
            .Include(item => item.Package)
            .Where(item => item.CompanyId == company.Id
                && item.Status == "ACTIVE"
                && item.StartAt <= now
                && item.EndAt > now)
            .OrderByDescending(item => item.EndAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (currentSubscription is not null && package.Price <= currentSubscription.Package.Price)
        {
            throw new InvalidOperationException(
                $"Doanh nghiệp đang sử dụng gói {currentSubscription.Package.Name}. Chỉ có thể nâng cấp lên gói có giá cao hơn.");
        }

        var promotionIsAvailable = package.PromotionIsActive
            && package.PromotionDiscountPercent > 0
            && package.PromotionStartsAt <= now
            && package.PromotionEndsAt > now;
        var discountPercent = (currentSubscription is null ? 0 : package.UpgradeDiscountPercent)
            + (promotionIsAvailable ? package.PromotionDiscountPercent : 0);
        var maximumDiscountForVnpay = (int)Math.Floor((package.Price - 5_000m) * 100m / package.Price);
        discountPercent = Math.Min(discountPercent, Math.Clamp(maximumDiscountForVnpay, 0, 90));
        var checkoutAmount = Math.Round(
            package.Price * (100m - discountPercent) / 100m,
            0,
            MidpointRounding.AwayFromZero);
        if (checkoutAmount < 5_000m)
        {
            throw new InvalidOperationException("Giá sau ưu đãi không thể thấp hơn mức thanh toán tối thiểu 5.000 VND của VNPay Sandbox.");
        }
        if (expectedAmount.HasValue && expectedAmount.Value != checkoutAmount)
            throw new InvalidOperationException("Giá gói đã thay đổi. Hãy tải lại giỏ hàng và kiểm tra tổng tiền.");

        var returnUrl = RequiredSetting("Vnpay:ReturnUrl");
        var tmnCode = RequiredSetting("Vnpay:TmnCode");
        var hashSecret = RequiredSetting("Vnpay:HashSecret");
        var paymentUrl = _configuration["Vnpay:PaymentUrl"]
            ?? "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html";

        var transactionRef = $"CC{now:yyyyMMddHHmmss}{RandomNumberGenerator.GetInt32(100000, 999999)}";
        var subscription = new CompanySubscription
        {
            CompanyId = company.Id,
            PackageId = package.Id,
            Status = "PENDING",
            RemainingJobPosts = package.JobPostLimit,
            CreatedAt = now,
            UpdatedAt = now
        };
        var payment = new PaymentTransaction
        {
            CompanyId = company.Id,
            Subscription = subscription,
            Provider = VnpayProvider,
            TransactionRef = transactionRef,
            Amount = checkoutAmount,
            Currency = "VND",
            Status = "PENDING",
            CreatedAt = now
        };

        await using (var databaseTransaction = await _context.Database.BeginTransactionAsync(cancellationToken))
        {
            _context.CompanySubscriptions.Add(subscription);
            _context.PaymentTransactions.Add(payment);
            await _context.SaveChangesAsync(cancellationToken);
            await databaseTransaction.CommitAsync(cancellationToken);
        }

        var localNow = ConvertToVietnamTime(now);
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["vnp_Version"] = "2.1.0",
            ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = tmnCode,
            ["vnp_Amount"] = decimal.ToInt64(checkoutAmount * 100m).ToString(CultureInfo.InvariantCulture),
            ["vnp_CurrCode"] = "VND",
            ["vnp_TxnRef"] = transactionRef,
            ["vnp_OrderInfo"] = $"CareerConnect package {package.Id}",
            ["vnp_OrderType"] = "other",
            ["vnp_Locale"] = "vn",
            ["vnp_ReturnUrl"] = AddTransactionRef(returnUrl, transactionRef),
            ["vnp_IpAddr"] = NormalizeIpAddress(clientIpAddress),
            ["vnp_CreateDate"] = localNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
            ["vnp_ExpireDate"] = localNow.AddMinutes(15).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
        };

        var signData = BuildCanonicalData(parameters);
        parameters["vnp_SecureHash"] = ComputeHmacSha512(hashSecret, signData);
        var checkoutUrl = $"{paymentUrl}?{string.Join("&", parameters.Select(pair =>
            $"{WebUtility.UrlEncode(pair.Key)}={WebUtility.UrlEncode(pair.Value)}"))}";

        return new CompanyCheckoutDto { TransactionRef = transactionRef, CheckoutUrl = checkoutUrl };
    }

    public async Task<VnpayIpnResponseDto> ProcessSandboxIpnAsync(
        IReadOnlyDictionary<string, string> fields,
        CancellationToken cancellationToken = default)
    {
        var hashSecret = RequiredSetting("Vnpay:HashSecret");
        if (!fields.TryGetValue("vnp_SecureHash", out var suppliedHash) || string.IsNullOrWhiteSpace(suppliedHash))
        {
            return IpN("97", "Invalid checksum");
        }

        var signedFields = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in fields)
        {
            if (pair.Key.StartsWith("vnp_", StringComparison.Ordinal)
                && pair.Key is not "vnp_SecureHash" and not "vnp_SecureHashType")
            {
                signedFields[pair.Key] = pair.Value;
            }
        }

        var expectedHash = ComputeHmacSha512(hashSecret, BuildCanonicalData(signedFields));
        if (!FixedTimeHexEquals(expectedHash, suppliedHash))
        {
            return IpN("97", "Invalid checksum");
        }

        if (!fields.TryGetValue("vnp_TxnRef", out var transactionRef)
            || !fields.TryGetValue("vnp_Amount", out var amountText)
            || !long.TryParse(amountText, NumberStyles.None, CultureInfo.InvariantCulture, out var returnedAmount))
        {
            return IpN("99", "Invalid payment data");
        }

        var companyId = await _context.PaymentTransactions.AsNoTracking()
            .Where(item => item.TransactionRef == transactionRef && item.Provider == VnpayProvider)
            .Select(item => (long?)item.CompanyId)
            .FirstOrDefaultAsync(cancellationToken);
        if (companyId is null) return IpN("01", "Order not found");

        await using var databaseTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        // Serialize callbacks for both the same payment and different checkouts of one company.
        // An advisory lock avoids locking the company row, which job publication also references.
        // Read the payment only after acquiring the lock: an earlier callback may have committed
        // while this request was waiting. PostgreSQL releases this lock on commit/rollback.
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({companyId.Value})", cancellationToken);
        var payment = await _context.PaymentTransactions
            .Include(item => item.Subscription)
                .ThenInclude(subscription => subscription!.Package)
            .FirstOrDefaultAsync(item => item.TransactionRef == transactionRef && item.Provider == VnpayProvider, cancellationToken);

        if (payment is null) return IpN("01", "Order not found");
        if (payment.Status != "PENDING") return IpN("02", "Order already confirmed");

        var expectedAmount = decimal.ToInt64(payment.Amount * 100m);
        if (returnedAmount != expectedAmount) return IpN("04", "Invalid amount");
        if (payment.Subscription is null) return IpN("01", "Subscription not found");

        var now = DateTimeOffset.UtcNow;
        var responseCode = fields.GetValueOrDefault("vnp_ResponseCode", string.Empty);
        var transactionStatus = fields.GetValueOrDefault("vnp_TransactionStatus", string.Empty);
        var sanitizedCallback = fields
            .Where(pair => pair.Key.StartsWith("vnp_", StringComparison.Ordinal)
                && pair.Key is not "vnp_SecureHash" and not "vnp_SecureHashType")
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        if (responseCode == "00" && transactionStatus == "00")
        {
            // Lock and reread current quotas before carrying them over. A concurrent job post
            // may debit a subscription; its committed debit must not be added back on upgrade.
            var activeSubscriptions = await _context.CompanySubscriptions
                .FromSqlInterpolated($"""
                    SELECT * FROM company_subscriptions
                    WHERE "CompanyId" = {payment.CompanyId} AND "Status" = 'ACTIVE'
                        AND "StartAt" <= {now} AND "EndAt" > {now}
                    ORDER BY "Id" FOR UPDATE
                    """)
                .ToListAsync(cancellationToken);
            var previousEnd = activeSubscriptions
                .Where(subscription => subscription.EndAt.HasValue)
                .Select(subscription => subscription.EndAt!.Value)
                .DefaultIfEmpty(now)
                .Max();
            var previousQuotaIsUnlimited = activeSubscriptions.Any(subscription => subscription.RemainingJobPosts is null);
            var previousRemainingPosts = activeSubscriptions.Sum(subscription => (long)(subscription.RemainingJobPosts ?? 0));
            foreach (var activeSubscription in activeSubscriptions)
            {
                activeSubscription.Status = "UPGRADED";
                activeSubscription.UpdatedAt = now;
            }

            var startsAt = now;
            var package = payment.Subscription.Package;

            payment.Status = "SUCCESS";
            payment.Subscription.Status = "ACTIVE";
            payment.Subscription.StartAt = startsAt;
            payment.Subscription.EndAt = Max(startsAt.AddDays(package.DurationDays), previousEnd);
            payment.Subscription.RemainingJobPosts = package.JobPostLimit is null || previousQuotaIsUnlimited
                ? null
                : checked((int)Math.Min(int.MaxValue, previousRemainingPosts + package.JobPostLimit.Value));
            payment.Subscription.UpdatedAt = now;
            payment.CompletedAt = now;
            payment.ProviderTransactionNo = fields.GetValueOrDefault("vnp_TransactionNo");
            payment.ResponseCode = responseCode;
            payment.RawReturnDataJson = JsonSerializer.Serialize(sanitizedCallback);
            await _context.SaveChangesAsync(cancellationToken);
            await databaseTransaction.CommitAsync(cancellationToken);
            return IpN("00", "Confirm Success");
        }

        payment.Status = "FAILED";
        payment.Subscription.Status = "FAILED";
        payment.Subscription.UpdatedAt = now;
        payment.CompletedAt = now;
        payment.ProviderTransactionNo = fields.GetValueOrDefault("vnp_TransactionNo");
        payment.ResponseCode = responseCode;
        payment.RawReturnDataJson = JsonSerializer.Serialize(sanitizedCallback);
        await _context.SaveChangesAsync(cancellationToken);
        await databaseTransaction.CommitAsync(cancellationToken);
        return IpN("00", "Confirm Success");
    }

    public async Task<CompanySubscriptionDto?> GetCurrentSubscriptionAsync(
        Guid companyUserId,
        CancellationToken cancellationToken = default)
    {
        var company = await GetActiveCompanyForUserAsync(companyUserId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        return await _context.CompanySubscriptions
            .AsNoTracking()
            .Where(subscription => subscription.CompanyId == company.Id
                && subscription.Status == "ACTIVE"
                && subscription.StartAt <= now
                && subscription.EndAt > now)
            .OrderByDescending(subscription => subscription.EndAt)
            .Select(subscription => new CompanySubscriptionDto
            {
                PackagePrice = subscription.Package.Price,
                PackageName = subscription.Package.Name,
                Status = subscription.Status,
                StartAt = subscription.StartAt,
                EndAt = subscription.EndAt,
                RemainingJobPosts = subscription.RemainingJobPosts,
                MemberLimit = subscription.Package.MemberLimit
            })
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<CompanyPaymentHistoryDto> GetPaymentHistoryAsync(
        Guid companyUserId, string? status, int page, CancellationToken cancellationToken)
    {
        const int pageSize = 20;
        var company = await GetActiveCompanyForUserAsync(companyUserId, cancellationToken, requireOwner: true);
        var query = _context.PaymentTransactions.AsNoTracking()
            .Where(payment => payment.CompanyId == company.Id && payment.Provider == VnpayProvider);
        if (status is not null) query = query.Where(payment => payment.Status == status);
        var totalCount = await query.CountAsync(cancellationToken);
        var rows = await PaymentDetails(query.OrderByDescending(payment => payment.CreatedAt)
                .ThenByDescending(payment => payment.TransactionRef).Skip((page - 1) * pageSize).Take(pageSize))
            .ToListAsync(cancellationToken);
        return new CompanyPaymentHistoryDto(company.CompanyName, company.TaxCode, rows, totalCount);
    }

    public async Task<CompanyPaymentStatusDto?> GetPaymentStatusAsync(
        Guid companyUserId,
        string transactionRef,
        CancellationToken cancellationToken = default)
    {
        var company = await GetActiveCompanyForUserAsync(companyUserId, cancellationToken, requireOwner: true);
        var query = _context.PaymentTransactions
            .AsNoTracking()
            .Where(payment => payment.CompanyId == company.Id && payment.TransactionRef == transactionRef)
            .OrderByDescending(payment => payment.CreatedAt);
        return await PaymentDetails(query).FirstOrDefaultAsync(cancellationToken);
    }

    private static IQueryable<CompanyPaymentStatusDto> PaymentDetails(IQueryable<PaymentTransaction> payments)
        => payments.Select(payment => new CompanyPaymentStatusDto
        {
            TransactionRef = payment.TransactionRef,
            Status = payment.Status,
            Amount = payment.Amount,
            Currency = payment.Currency,
            ProviderTransactionNo = payment.ProviderTransactionNo,
            PackageName = payment.Subscription == null ? "Gói dịch vụ" : payment.Subscription.Package.Name,
            CreatedAt = payment.CreatedAt,
            CompletedAt = payment.CompletedAt
        });

    private async Task<CompanyProfile> GetActiveCompanyForUserAsync(Guid userId, CancellationToken cancellationToken, bool requireOwner = false)
    {
        var member = await _context.CompanyMembers
            .Include(item => item.CompanyProfile)
            .ForEmployerProfile(userId)
            .FirstOrDefaultAsync(item => item.Status == "ACTIVE", cancellationToken);

        if (member is null) throw new InvalidOperationException("Tài khoản chưa được liên kết với doanh nghiệp đang hoạt động.");
        if (member.CompanyProfile.Status != "ACTIVE") throw new InvalidOperationException("Doanh nghiệp cần hoàn tất xác minh trước khi sử dụng gói dịch vụ.");
        if (requireOwner && member.MemberRole != "OWNER") throw new UnauthorizedAccessException("Chỉ chủ doanh nghiệp được quản lý thanh toán.");
        return member.CompanyProfile;
    }

    private string RequiredSetting(string key)
    {
        var value = _configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Thiếu cấu hình thanh toán {key}. Hãy thêm giá trị vào User Secrets của CareerConnect.Api.");
        }
        return value;
    }

    private static string AddTransactionRef(string returnUrl, string transactionRef)
    {
        var separator = returnUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{returnUrl}{separator}transactionRef={WebUtility.UrlEncode(transactionRef)}";
    }

    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) => left >= right ? left : right;

    private static VnpayIpnResponseDto IpN(string code, string message) => new() { RspCode = code, Message = message };
}
