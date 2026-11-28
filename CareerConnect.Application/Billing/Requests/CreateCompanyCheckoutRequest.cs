namespace CareerConnect.Application.Billing.Requests;

public sealed class CreateCompanyCheckoutRequest
{
    public long PackageId { get; set; }
    public decimal? ExpectedAmount { get; set; }
}
