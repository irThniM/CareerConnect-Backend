using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Api.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize(Policy = EmployerVerificationPolicy.Name)]
[Route("api/notifications")]
public sealed class NotificationsController(AppDbContext db) : ControllerBase
{
    private Guid? Viewer => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id)
        && id != Guid.Empty ? id : null;

    [HttpGet]
    public async Task<IActionResult> List(long? before, bool unread = false, CancellationToken ct = default)
    {
        if (Viewer is not Guid user) return Unauthorized();
        var query = db.Notifications.AsNoTracking().Where(item => item.UserId == user);
        if (unread) query = query.Where(item => !item.IsRead);
        if (before is > 0) query = query.Where(item => item.Id < before);
        var rows = await query.OrderByDescending(item => item.Id).Take(21).Select(item => new
        {
            item.Id, item.Type, item.Title, item.Content, item.TargetUrl, item.IsRead, item.CreatedAt,
        }).ToListAsync(ct);
        return Ok(new { items = rows.Take(20), next = rows.Count > 20 ? rows[19].Id : (long?)null });
    }

    [HttpGet("unread-count")]
    public async Task<IActionResult> UnreadCount(CancellationToken ct)
    {
        if (Viewer is not Guid user) return Unauthorized();
        var count = await db.Notifications.CountAsync(item => item.UserId == user && !item.IsRead, ct);
        return Ok(new { count });
    }

    [HttpPut("{id:long}/read")]
    public async Task<IActionResult> Read(long id, CancellationToken ct)
    {
        if (Viewer is not Guid user) return Unauthorized();
        var changed = await db.Notifications.Where(item => item.UserId == user && item.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.IsRead, true), ct);
        return changed == 1 ? NoContent() : NotFound();
    }

    [HttpPut("read-all")]
    public async Task<IActionResult> ReadAll(CancellationToken ct)
    {
        if (Viewer is not Guid user) return Unauthorized();
        await db.Notifications.Where(item => item.UserId == user && !item.IsRead)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.IsRead, true), ct);
        return NoContent();
    }

    [HttpPost("broadcast")]
    public async Task<IActionResult> Broadcast(BroadcastInput input, CancellationToken ct)
    {
        if (User.FindFirstValue("account_type") != "Admin") return Forbid();
        if (Viewer is not Guid admin) return Unauthorized();
        var title = input.Title.Trim();
        var content = input.Content.Trim();
        if (title.Length == 0 || content.Length == 0 || input.RequestId == Guid.Empty
            || input.Scope is not ("ALL" or "ACTIVE" or "PENDING"))
            return BadRequest(new { message = "Hãy nhập tiêu đề, nội dung và chọn nhóm doanh nghiệp." });

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        // Claim the request in the sender's inbox before delivering it. Retries cannot send it twice.
        var claimed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO notifications ("UserId", "Type", "Title", "Content", "IsRead", "CreatedAt", "RequestId")
            VALUES ({admin}, 'BROADCAST_SENT', {title}, {content}, FALSE, {now}, {input.RequestId})
            ON CONFLICT ("UserId", "RequestId") DO NOTHING
            """, ct);
        if (claimed == 0) return Ok(new { duplicate = true });
        var delivered = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO notifications ("UserId", "Type", "Title", "Content", "IsRead", "CreatedAt")
            SELECT DISTINCT u."Id", 'ADMIN_BROADCAST', {title}, {content}, FALSE, {now}
            FROM users u
            JOIN company_members m ON m."UserId" = u."Id"
            JOIN companies_profile c ON c."Id" = m."CompanyId"
            WHERE u."AccountType" = 'Employer' AND u."Status" = 'Active'
                AND m."Status" IN ('ACTIVE', 'PENDING') AND c."Status" IN ('ACTIVE', 'PENDING')
                AND ({input.Scope} = 'ALL' OR c."Status" = {input.Scope})
            """, ct);
        if (delivered == 0)
            return BadRequest(new { message = "Không có tài khoản doanh nghiệp phù hợp để nhận thông báo." });
        var summary = $"Đã gửi đến {delivered} tài khoản doanh nghiệp.\n\n{content}";
        await db.Notifications.Where(item => item.UserId == admin && item.RequestId == input.RequestId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Content, summary), ct);
        await transaction.CommitAsync(ct);
        return Ok(new { delivered });
    }

    public sealed record BroadcastInput([Required, StringLength(150)] string Title,
        [Required, StringLength(1800)] string Content, [Required] string Scope, Guid RequestId);
}
