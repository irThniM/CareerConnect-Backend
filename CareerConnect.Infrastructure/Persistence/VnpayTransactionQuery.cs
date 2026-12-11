using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using static CareerConnect.Infrastructure.Persistence.VnpaySigning;

namespace CareerConnect.Infrastructure.Persistence;

public enum VnpayQueryResult { Pending, Paid, Unavailable }

public sealed class VnpayTransactionQuery(HttpClient http, ILogger<VnpayTransactionQuery> logger)
{
    private static readonly string[] ResponseFields =
    [
        "vnp_ResponseId", "vnp_Command", "vnp_ResponseCode", "vnp_Message", "vnp_TmnCode",
        "vnp_TxnRef", "vnp_Amount", "vnp_BankCode", "vnp_PayDate", "vnp_TransactionNo",
        "vnp_TransactionType", "vnp_TransactionStatus", "vnp_OrderInfo"
    ];

    public async Task<VnpayQueryResult> GetStatusAsync(Uri paymentUrl, string terminal, string secret, string reference, long amount,
        DateTimeOffset createdAt, string serverIp, CancellationToken ct)
    {
        (string Name, string Value)[] requestFields =
        [
            ("vnp_RequestId", Guid.NewGuid().ToString("N")),
            ("vnp_Version", "2.1.0"),
            ("vnp_Command", "querydr"),
            ("vnp_TmnCode", terminal),
            ("vnp_TxnRef", reference),
            ("vnp_TransactionDate", VietnamTimestamp(createdAt)),
            ("vnp_CreateDate", VietnamTimestamp(DateTimeOffset.UtcNow)),
            ("vnp_IpAddr", NormalizeIpAddress(serverIp)),
            ("vnp_OrderInfo", "CareerConnect CV analysis credits")
        ];
        var request = requestFields.ToDictionary(field => field.Name, field => field.Value);
        request["vnp_SecureHash"] = ComputeHmacSha512(secret, string.Join("|", requestFields.Select(field => field.Value)));

        try
        {
            var queryUrl = new Uri(paymentUrl, "/merchant_webapi/api/transaction");
            using var response = await http.PostAsJsonAsync(queryUrl, request, ct);
            response.EnsureSuccessStatusCode();
            var fields = await response.Content.ReadFromJsonAsync<Dictionary<string, JsonElement>>(cancellationToken: ct);
            if (fields is null) return VnpayQueryResult.Unavailable;

            string Value(string key) => fields.GetValueOrDefault(key) switch
            {
                { ValueKind: JsonValueKind.String } value => value.GetString() ?? "",
                { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
                _ => ""
            };

            var responseCode = Value("vnp_ResponseCode");
            if (responseCode == "91") return VnpayQueryResult.Pending;
            if (responseCode != "00")
            {
                logger.LogWarning("VNPay QueryDR did not confirm order {Reference} (code {ResponseCode}).", reference, responseCode);
                return VnpayQueryResult.Unavailable;
            }
            var payload = string.Join("|", ResponseFields.Select(Value));
            var promotion = $"|{Value("vnp_PromotionCode")}|{Value("vnp_PromotionAmount")}";
            var hash = Value("vnp_SecureHash");
            // Older QueryDR responses leave both optional promotion fields out of the signature.
            var validSignature = FixedTimeHexEquals(ComputeHmacSha512(secret, payload + promotion), hash)
                || (promotion == "||" && FixedTimeHexEquals(ComputeHmacSha512(secret, payload), hash));

            if (!validSignature
                || Value("vnp_Command") != "querydr"
                || Value("vnp_TmnCode") != terminal
                || Value("vnp_TxnRef") != reference
                || !long.TryParse(Value("vnp_Amount"), NumberStyles.None, CultureInfo.InvariantCulture, out var paidAmount)
                || paidAmount != amount * 100)
            {
                logger.LogWarning("VNPay QueryDR returned unverified data for order {Reference}.", reference);
                return VnpayQueryResult.Unavailable;
            }

            var paid = Value("vnp_TransactionStatus") == "00" && Value("vnp_TransactionType") == "01"
                && long.TryParse(Value("vnp_TransactionNo"), NumberStyles.None, CultureInfo.InvariantCulture,
                    out var providerTransaction) && providerTransaction > 0;
            return paid ? VnpayQueryResult.Paid : VnpayQueryResult.Pending;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException
            || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(error, "VNPay QueryDR unavailable for order {Reference}.", reference);
            return VnpayQueryResult.Unavailable;
        }
    }

    private static string VietnamTimestamp(DateTimeOffset value) =>
        ConvertToVietnamTime(value).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
}
