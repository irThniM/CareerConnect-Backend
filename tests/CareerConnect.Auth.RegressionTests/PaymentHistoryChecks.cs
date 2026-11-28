using System.Reflection;
using System.Security.Claims;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.Billing.Responses;
using CareerConnect.Application.Billing.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

internal static class PaymentHistoryChecks
{
    public static async Task RunAsync()
    {
        var service = DispatchProxy.Create<ICompanyBillingService, PaymentHistoryProxy>();
        var proxy = (PaymentHistoryProxy)(object)service;
        var controller = new CompanyBillingController(service, NullLogger<CompanyBillingController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var user = Guid.NewGuid();
        controller.HttpContext.User = Principal(user, "Candidate");
        Check(await controller.GetPaymentHistory(null) is ObjectResult { StatusCode: 403 } && proxy.Calls == 0,
            "Candidate accounts cannot query employer payment history.");
        controller.HttpContext.User = Principal(user, "Employer");
        Check(await controller.GetPaymentHistory("anything") is BadRequestObjectResult
            && await controller.GetPaymentHistory(null, int.MaxValue) is BadRequestObjectResult && proxy.Calls == 0,
            "Invalid status and excessive page offsets are rejected before querying billing.");
        Check(await controller.GetPaymentHistory(" success ", 2) is OkObjectResult
            && proxy.Calls == 1 && proxy.User == user && proxy.Status == "SUCCESS" && proxy.Page == 2,
            "Billing history derives the requesting employer from the authenticated identity.");
    }

    private static ClaimsPrincipal Principal(Guid user, string role) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, user.ToString()), new Claim("account_type", role)], "offline"));

    private static void Check(bool condition, string text)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + text);
        Console.WriteLine("PASS: " + text);
    }
}

public class PaymentHistoryProxy : DispatchProxy
{
    public int Calls { get; private set; }
    public Guid User { get; private set; }
    public string? Status { get; private set; }
    public int Page { get; private set; }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name != nameof(ICompanyBillingService.GetPaymentHistoryAsync) || args is null)
            throw new NotSupportedException();
        Calls++;
        User = (Guid)args[0]!;
        Status = (string?)args[1];
        Page = (int)args[2]!;
        return Task.FromResult(new CompanyPaymentHistoryDto("Công ty mẫu", null, [], 0));
    }
}
