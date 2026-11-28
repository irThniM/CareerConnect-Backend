namespace CareerConnect.Application.Admin.Responses;

public sealed class AdminPackagePaymentSummary
{
    public long? PackageId { get; init; }
    public string PackageName { get; init; } = string.Empty;
    public int Total { get; init; }
    public int Successful { get; init; }
    public int Pending { get; init; }
    public int Failed { get; init; }
    public decimal SuccessfulAmount { get; init; }
}
