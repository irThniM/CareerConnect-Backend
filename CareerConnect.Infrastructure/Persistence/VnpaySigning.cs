using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace CareerConnect.Infrastructure.Persistence;

internal static class VnpaySigning
{
    private const string SandboxPaymentPath = "/paymentv2/vpcpay.html";

    public static Uri SandboxPaymentUrl(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return new Uri("https://sandbox.vnpayment.vn" + SandboxPaymentPath);

        if (Uri.TryCreate(configured.Trim(), UriKind.Absolute, out var url)
            && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0
            && url.Host is ("sandbox.vnpayment.vn" or "sandbox.vnpaytest.vn")
            && url.AbsolutePath == SandboxPaymentPath && url.Query.Length == 0 && url.Fragment.Length == 0)
            return url;

        throw new InvalidOperationException("URL thanh toán VNPay Sandbox không hợp lệ.");
    }

    public static string BuildCanonicalData(IEnumerable<KeyValuePair<string, string>> fields) =>
        string.Join("&", fields.Where(pair => !string.IsNullOrEmpty(pair.Value))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{WebUtility.UrlEncode(pair.Key)}={WebUtility.UrlEncode(pair.Value)}"));

    public static string ComputeHmacSha512(string secret, string data) =>
        Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(data))).ToLowerInvariant();

    public static bool FixedTimeHexEquals(string expected, string actual)
    {
        if (expected.Length != actual.Length) return false;
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual)); }
        catch (FormatException) { return false; }
    }

    public static string NormalizeIpAddress(string value)
    {
        if (!IPAddress.TryParse(value, out var address)) return IPAddress.Loopback.ToString();
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address) ? IPAddress.Loopback.ToString() : address.ToString();
    }

    public static DateTime ConvertToVietnamTime(DateTimeOffset instant)
    {
        var zoneId = OperatingSystem.IsWindows() ? "SE Asia Standard Time" : "Asia/Ho_Chi_Minh";
        return TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(zoneId)).DateTime;
    }

    public static bool HasValidSignature(IReadOnlyDictionary<string, string> fields, string secret)
    {
        var signed = fields.Where(pair => pair.Key.StartsWith("vnp_", StringComparison.Ordinal)
            && pair.Key is not ("vnp_SecureHash" or "vnp_SecureHashType"));
        return fields.TryGetValue("vnp_SecureHash", out var suppliedHash)
            && FixedTimeHexEquals(ComputeHmacSha512(secret, BuildCanonicalData(signed)), suppliedHash);
    }
}
