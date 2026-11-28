namespace CareerConnect.Application.Billing.Responses;

public sealed record CompanyPaymentHistoryDto(
    string CompanyName, string? TaxCode, IReadOnlyList<CompanyPaymentStatusDto> Items, int TotalCount);
