using System.Globalization;
using System.Text.Json;
using CareerConnect.Application.Billing.Responses;
using CareerConnect.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using static CareerConnect.Infrastructure.Persistence.VnpaySigning;

namespace CareerConnect.Infrastructure.Persistence;

public sealed record CandidateAiPackage(string Id, int Credits, long Price);
public sealed record CandidateAiCartLine(string PackageId, int Quantity);
public sealed record CandidateAiOrderView(string Reference, string Status, long Amount, int Credits, DateTimeOffset CreatedAt);
public sealed record CandidateAiCheckout(string Reference, string CheckoutUrl);

public sealed class CandidateAiBilling(AppDbContext db, IConfiguration config, VnpayTransactionQuery transactionQuery)
{
    public const string ReferencePrefix = "CAI";
    public static IReadOnlyList<CandidateAiPackage> Packages { get; } =
        Array.AsReadOnly(new CandidateAiPackage[] { new("three", 3, 15000), new("ten", 10, 40000) });

    public async Task<int> GetCreditsAsync(Guid userId, CancellationToken ct) =>
        await db.CandidateAiWallets.Where(wallet => wallet.UserId == userId).Select(wallet => (int?)wallet.Credits)
            .SingleOrDefaultAsync(ct) ?? 1;

    public Task<List<CandidateAiOrderView>> GetOrdersAsync(Guid userId, CancellationToken ct) =>
        db.CandidateAiOrders.Where(order => order.UserId == userId).OrderByDescending(order => order.CreatedAt)
            .Take(50).Select(order => new CandidateAiOrderView(order.Reference, order.Status, order.Amount, order.Credits, order.CreatedAt))
            .ToListAsync(ct);

    public Task<CandidateAiOrderView?> GetOrderAsync(Guid userId, string reference, CancellationToken ct) =>
        db.CandidateAiOrders.Where(order => order.UserId == userId && order.Reference == reference)
            .Select(order => new CandidateAiOrderView(order.Reference, order.Status, order.Amount, order.Credits, order.CreatedAt))
            .SingleOrDefaultAsync(ct);

    public async Task<(CandidateAiOrderView? Order, bool LookupUnavailable)> ReconcileAsync(
        Guid userId, string reference, string serverIp, CancellationToken ct)
    {
        var order = await db.CandidateAiOrders.AsNoTracking()
            .SingleOrDefaultAsync(item => item.UserId == userId && item.Reference == reference, ct);
        if (order is null) return (null, false);
        if (order.Status != "PENDING")
            return (new CandidateAiOrderView(order.Reference, order.Status, order.Amount, order.Credits, order.CreatedAt), false);

        var result = await transactionQuery.GetStatusAsync(SandboxPaymentUrl(config["Vnpay:PaymentUrl"]), Required("Vnpay:TmnCode"),
            Required("Vnpay:HashSecret"), order.Reference, order.Amount, order.CreatedAt, serverIp, ct);
        if (result == VnpayQueryResult.Paid)
            await CompletePendingOrderAsync(order, success: true, ct);

        return (await GetOrderAsync(userId, reference, ct), result == VnpayQueryResult.Unavailable);
    }

    public async Task<CandidateAiCheckout> CheckoutAsync(Guid userId, Guid checkoutId,
        CandidateAiCartLine[] lines, long expectedAmount, string? origin, string clientIp, CancellationToken ct)
    {
        if (checkoutId == Guid.Empty || lines.Length is < 1 or > 2 || lines.Any(line => line is null || line.Quantity is < 1 or > 5)
            || lines.Select(line => line.PackageId).Distinct().Count() != lines.Length)
            throw new ArgumentException("Giỏ hàng không hợp lệ.");

        var total = 0L;
        var credits = 0;
        foreach (var line in lines)
        {
            var package = Packages.SingleOrDefault(package => package.Id == line.PackageId)
                ?? throw new ArgumentException("Gói lượt phân tích không hợp lệ.");
            total += package.Price * line.Quantity;
            credits += package.Credits * line.Quantity;
        }
        if (total != expectedAmount) throw new ArgumentException("Tổng thanh toán đã thay đổi. Vui lòng kiểm tra giỏ hàng.");

        var tmnCode = Required("Vnpay:TmnCode");
        var secret = Required("Vnpay:HashSecret");
        var paymentUrl = SandboxPaymentUrl(config["Vnpay:PaymentUrl"]);
        var returnUrl = CandidateReturnUrl(origin);
        var reference = ReferencePrefix + checkoutId.ToString("N").ToUpperInvariant();
        var linesJson = JsonSerializer.Serialize(lines.OrderBy(line => line.PackageId, StringComparer.Ordinal));
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO candidate_ai_orders ("Reference", "UserId", "Credits", "Amount", "LinesJson", "Status", "CreatedAt")
            VALUES ({reference}, {userId}, {credits}, {total}, CAST({linesJson} AS jsonb), 'PENDING', {now})
            ON CONFLICT ("Reference") DO NOTHING
            """, ct);
        var saved = await db.CandidateAiOrders.AsNoTracking().SingleAsync(order => order.Reference == reference, ct);
        if (saved.UserId != userId || saved.Status != "PENDING" || saved.Amount != total || saved.Credits != credits
            || saved.CreatedAt.AddMinutes(15) <= now
            || !JsonSerializer.Deserialize<CandidateAiCartLine[]>(saved.LinesJson)!.SequenceEqual(
                lines.OrderBy(line => line.PackageId, StringComparer.Ordinal)))
            throw new ArgumentException("Phiên thanh toán này không còn dùng được. Vui lòng tạo phiên mới.");

        var localNow = ConvertToVietnamTime(saved.CreatedAt);
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["vnp_Version"] = "2.1.0", ["vnp_Command"] = "pay", ["vnp_TmnCode"] = tmnCode,
            ["vnp_Amount"] = (saved.Amount * 100).ToString(CultureInfo.InvariantCulture),
            ["vnp_CurrCode"] = "VND", ["vnp_TxnRef"] = saved.Reference,
            ["vnp_OrderInfo"] = "CareerConnect CV analysis credits", ["vnp_OrderType"] = "other", ["vnp_Locale"] = "vn",
            ["vnp_ReturnUrl"] = $"{returnUrl}?transactionRef={saved.Reference}",
            ["vnp_IpAddr"] = NormalizeIpAddress(clientIp),
            ["vnp_CreateDate"] = localNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
            ["vnp_ExpireDate"] = localNow.AddMinutes(15).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
        };
        parameters["vnp_SecureHash"] = ComputeHmacSha512(secret, BuildCanonicalData(parameters));
        return new(saved.Reference, $"{paymentUrl}?{BuildCanonicalData(parameters)}");
    }

    public async Task<VnpayIpnResponseDto> ProcessIpnAsync(IReadOnlyDictionary<string, string> fields, CancellationToken ct)
    {
        if (!HasValidSignature(fields, Required("Vnpay:HashSecret"))) return Reply("97", "Invalid checksum");
        if (fields.GetValueOrDefault("vnp_TmnCode") != Required("Vnpay:TmnCode")
            || !long.TryParse(fields.GetValueOrDefault("vnp_Amount"), NumberStyles.None, CultureInfo.InvariantCulture, out var amount))
            return Reply("99", "Invalid payment data");

        var reference = fields.GetValueOrDefault("vnp_TxnRef");
        var order = await db.CandidateAiOrders.AsNoTracking().SingleOrDefaultAsync(item => item.Reference == reference, ct);
        if (order is null) return Reply("01", "Order not found");
        if (order.Amount * 100 != amount) return Reply("04", "Invalid amount");
        var success = fields.GetValueOrDefault("vnp_ResponseCode") == "00" && fields.GetValueOrDefault("vnp_TransactionStatus") == "00";

        return await CompletePendingOrderAsync(order, success, ct)
            ? Reply("00", "Confirm success")
            : Reply("02", "Order already confirmed");
    }

    private async Task<bool> CompletePendingOrderAsync(CandidateAiOrder order, bool success, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var at = DateTimeOffset.UtcNow;
        var changed = await db.CandidateAiOrders.Where(item => item.Reference == order.Reference && item.Status == "PENDING")
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, success ? "SUCCESS" : "FAILED")
                .SetProperty(item => item.CompletedAt, at), ct);
        if (changed == 0) return false;
        if (success)
        {
            await LockWalletAsync(db, order.UserId, ct);
            await db.CandidateAiWallets.Where(wallet => wallet.UserId == order.UserId)
                .ExecuteUpdateAsync(update => update.SetProperty(wallet => wallet.Credits, wallet => wallet.Credits + order.Credits), ct);
        }
        await transaction.CommitAsync(ct);
        return true;
    }

    internal static async Task LockWalletAsync(AppDbContext db, Guid userId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO candidate_ai_wallets ("UserId", "Credits") VALUES ({userId}, 1)
            ON CONFLICT ("UserId") DO NOTHING
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "UserId" FROM candidate_ai_wallets WHERE "UserId" = {userId} FOR UPDATE
            """, ct);
    }

    private string CandidateReturnUrl(string? origin)
    {
        var configured = config["Vnpay:CandidateReturnUrl"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (Uri.TryCreate(configured, UriKind.Absolute, out var url) && IsSafeOrigin(url)
                && url.Query.Length == 0 && url.Fragment.Length == 0 && url.AbsolutePath == "/profile/ai-credits")
                return url.AbsoluteUri;
            throw new InvalidOperationException("URL quay lại cổng ứng viên không hợp lệ.");
        }

        var allowed = (config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? []).Append("http://localhost:5173");
        if (Uri.TryCreate(origin, UriKind.Absolute, out var candidateOrigin) && IsSafeOrigin(candidateOrigin)
            && allowed.Any(item => string.Equals(item.TrimEnd('/'), candidateOrigin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)))
            return candidateOrigin.GetLeftPart(UriPartial.Authority) + "/profile/ai-credits";
        throw new InvalidOperationException("Chưa cấu hình URL quay lại cổng ứng viên sau thanh toán.");
    }

    private static bool IsSafeOrigin(Uri url) => url.UserInfo.Length == 0 &&
        (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback));

    private string Required(string key) =>
        config[key] is { Length: > 0 } value ? value : throw new InvalidOperationException("Chưa cấu hình VNPay Sandbox.");

    private static VnpayIpnResponseDto Reply(string code, string message) => new() { RspCode = code, Message = message };
}
