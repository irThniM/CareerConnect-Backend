using System.Security.Claims;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/candidate/ai")]
public sealed class CandidateAiController(CandidateAiBilling billing, CandidateAiAnalysisService analysis) : ControllerBase
{
    [HttpGet("store")]
    public async Task<IActionResult> Store(CancellationToken ct)
    {
        if (CandidateId() is not Guid userId) return Forbid();
        Response.Headers.CacheControl = "no-store";
        return Ok(new { packages = CandidateAiBilling.Packages, credits = await billing.GetCreditsAsync(userId, ct),
            orders = await billing.GetOrdersAsync(userId, ct) });
    }

    [HttpPost("checkout")]
    public async Task<IActionResult> Checkout(CheckoutRequest input, CancellationToken ct)
    {
        if (CandidateId() is not Guid userId) return Forbid();
        try
        {
            return Ok(await billing.CheckoutAsync(userId, input.CheckoutId, input.Lines ?? [], input.ExpectedAmount,
                Request.Headers.Origin, HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1", ct));
        }
        catch (ArgumentException error) { return BadRequest(new { message = error.Message }); }
        catch (InvalidOperationException) { return StatusCode(503, new { message = "Chưa tạo được phiên VNPay Sandbox. Vui lòng thử lại." }); }
    }

    [HttpGet("orders/{reference}")]
    public async Task<IActionResult> Order(string reference, CancellationToken ct)
    {
        if (CandidateId() is not Guid userId) return Forbid();
        Response.Headers.CacheControl = "no-store";
        var order = await billing.GetOrderAsync(userId, reference, ct);
        return order is null ? NotFound(new { message = "Không tìm thấy đơn hàng của bạn." }) : Ok(order);
    }

    [HttpPost("orders/{reference}/reconcile")]
    [EnableRateLimiting("candidate-vnpay-reconcile")]
    public async Task<IActionResult> ReconcileOrder(string reference, CancellationToken ct)
    {
        if (CandidateId() is not Guid userId) return Forbid();
        Response.Headers.CacheControl = "no-store";
        var serverIp = HttpContext.Connection.LocalIpAddress?.ToString() ?? "127.0.0.1";
        CandidateAiOrderView? order;
        bool unavailable;
        try { (order, unavailable) = await billing.ReconcileAsync(userId, reference, serverIp, ct); }
        catch (InvalidOperationException)
        {
            return StatusCode(503, new { message = "Chưa thể kiểm tra giao dịch với VNPay. Vui lòng thử lại sau." });
        }
        if (order is null) return NotFound(new { message = "Không tìm thấy đơn hàng của bạn." });
        if (unavailable && order.Status == "PENDING")
            return StatusCode(503, new { message = "Chưa thể kiểm tra giao dịch với VNPay. Vui lòng thử lại sau." });
        return Ok(order);
    }

    [HttpPost("orders/{reference}/confirm-return")]
    public async Task<IActionResult> ConfirmReturn(string reference, Dictionary<string, string> fields, CancellationToken ct)
    {
        if (CandidateId() is not Guid userId) return Forbid();
        if (fields.GetValueOrDefault("vnp_TxnRef") != reference
            || fields.GetValueOrDefault("vnp_ResponseCode") != "00"
            || fields.GetValueOrDefault("vnp_TransactionStatus") != "00") return BadRequest();
        var order = await billing.GetOrderAsync(userId, reference, ct);
        if (order is null) return NotFound();
        try
        {
            var result = await billing.ProcessIpnAsync(fields, ct);
            if (result.RspCode is not ("00" or "02")) return BadRequest();
            return Ok(await billing.GetOrderAsync(userId, reference, ct));
        }
        catch (InvalidOperationException) { return StatusCode(503); }
    }

    [HttpPost("jobs/{jobId:long}/analysis")]
    public async Task<IActionResult> Analyze(long jobId, AnalysisRequest input, CancellationToken ct)
    {
        if (CandidateId() is not Guid userId) return Forbid();
        if (!input.Consent || input.Language is not ("vi" or "en"))
            return BadRequest(new { message = "Hãy xác nhận sử dụng thông tin nghề nghiệp đã lưu để đối chiếu CV." });
        Response.Headers.CacheControl = "no-store";
        try { return Ok(await analysis.AnalyzeAsync(userId, jobId, input.Language == "en" ? "English" : "Vietnamese", ct)); }
        catch (CandidateAiException error) { return StatusCode(error.Status, new { message = error.Message }); }
    }

    private Guid? CandidateId()
    {
        var type = User.FindFirstValue("account_type") ?? User.FindFirstValue("AccountType");
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return string.Equals(type, AccountType.Candidate.ToString(), StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(id, out var userId) && userId != Guid.Empty ? userId : null;
    }

    public sealed record CheckoutRequest(Guid CheckoutId, CandidateAiCartLine[]? Lines, long ExpectedAmount);
    public sealed record AnalysisRequest(bool Consent, string? Language);
}
