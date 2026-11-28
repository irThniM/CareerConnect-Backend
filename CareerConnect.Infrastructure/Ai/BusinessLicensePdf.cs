using System.Text;
using System.Text.RegularExpressions;
using CareerConnect.Application.Companies.Exceptions;
using CareerConnect.Domain.Common;
using UglyToad.PdfPig;

namespace CareerConnect.Infrastructure.Ai;

internal static class BusinessLicensePdf
{
    private static readonly Regex TaxCodePattern = new(
        @"(?:Mã\s*số\s*doanh\s*nghiệp|Mã\s*số\s*thuế|MST)[\s:.]*([0-9]{10}(?:(?:\s*[-.]\s*)?[0-9]{3})?)(?![0-9]|\s*[-.]\s*[0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string ReadTaxCode(Stream stream, CancellationToken token = default)
    {
        var text = new StringBuilder();
        try
        {
            token.ThrowIfCancellationRequested();
            using var pdf = PdfDocument.Open(stream);
            foreach (var page in pdf.GetPages())
            {
                token.ThrowIfCancellationRequested();
                text.AppendLine(page.Text);
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            throw new CompanyVerificationException("Không đọc được giấy phép PDF. Hãy chọn bản PDF hợp lệ, không đặt mật khẩu.",
                innerException: exception);
        }

        return ReadTaxCodeFromText(text.ToString());
    }

    internal static string ReadMatchingTaxCode(Stream stream, string? companyTaxCode, CancellationToken token)
    {
        var documentTaxCode = ReadTaxCode(stream, token);
        if (documentTaxCode != TaxCodeNormalizer.Normalize(companyTaxCode))
            throw new CompanyVerificationException("Mã số thuế trên giấy phép không khớp với doanh nghiệp đã chọn.");
        return documentTaxCode;
    }

    internal static string ReadTaxCodeFromText(string text)
    {
        var codes = TaxCodePattern.Matches(text.Normalize()).Select(match => TaxCodeNormalizer.Normalize(match.Groups[1].Value))
            .OfType<string>().Where(TaxCodeNormalizer.IsValid).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (codes.Length == 0)
            throw new CompanyVerificationException("Không tìm thấy mã số doanh nghiệp trong PDF. Hãy chọn bản PDF có văn bản đọc được.");
        if (codes.Length > 1)
            throw new CompanyVerificationException("PDF có nhiều mã số doanh nghiệp. Hãy tải giấy phép của doanh nghiệp đã chọn.");
        return codes[0];
    }
}
