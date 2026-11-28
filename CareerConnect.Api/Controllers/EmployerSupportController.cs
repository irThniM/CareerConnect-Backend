using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Api.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize(Policy = EmployerVerificationPolicy.Name)]
[Route("api/employer-support")]
public sealed class EmployerSupportController(AppDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(long? before, bool unanswered = false, CancellationToken ct = default)
    {
        if (UserId is not Guid userId) return Unauthorized();
        var query = db.EmployerSupportTickets.AsNoTracking();
        if (AccountTypeClaim == "Employer")
        {
            var companyId = await EmployerCompanyAsync(userId, ct);
            if (!companyId.HasValue) return Forbid();
            query = query.Where(item => item.CompanyId == companyId && item.SubmittedBy == userId);
        }
        else if (!await IsActiveAdminAsync(userId, ct)) return Forbid();

        if (before is > 0) query = query.Where(item => item.Id < before);
        if (unanswered) query = query.Where(item => item.RepliedAt == null);
        var records = await query.OrderByDescending(item => item.Id).Take(21)
            .Select(item => new
            {
                item.Id, item.Company.CompanyName, item.Category, item.Subject, item.Description,
                item.Reply, item.CreatedAt, item.RepliedAt
            }).ToListAsync(ct);
        return Ok(new { items = records.Take(20), next = records.Count > 20 ? (long?)records[19].Id : null });
    }

    [HttpPost]
    public async Task<IActionResult> Submit(TicketInput input, CancellationToken ct)
    {
        if (UserId is not Guid userId) return Unauthorized();
        if (AccountTypeClaim != "Employer") return Forbid();
        var companyId = await EmployerCompanyAsync(userId, ct);
        if (!companyId.HasValue) return Forbid();
        if (input.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(input.Subject) || string.IsNullOrWhiteSpace(input.Description)
            || input.Category is not ("TECHNICAL" or "FEEDBACK" or "CONSULTATION" or "BILLING" or "REPORT"))
            return BadRequest(new { message = "Hãy nhập tiêu đề, nội dung và chọn nhóm hỗ trợ." });

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.EmployerSupportTickets.Add(new EmployerSupportTicket
        {
            RequestId = input.RequestId, SubmittedBy = userId, CompanyId = companyId.Value,
            Category = input.Category, Subject = input.Subject.Trim(), Description = input.Description.Trim(),
            CreatedAt = DateTimeOffset.UtcNow
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_employer_support_tickets_SubmittedBy_RequestId" })
        {
            return NoContent();
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO notifications ("UserId", "Type", "Title", "Content", "TargetUrl", "IsRead", "CreatedAt")
            SELECT "Id", 'EMPLOYER_SUPPORT', 'Doanh nghiệp gửi yêu cầu hỗ trợ', {Notification.Label(input.Subject.Trim())},
                '/admin/support', FALSE, {DateTimeOffset.UtcNow}
            FROM users WHERE "AccountType" = 'Admin' AND "Status" = 'Active'
            """, ct);
        await transaction.CommitAsync(ct);
        return NoContent();
    }

    [HttpPut("{id:long}/reply")]
    public async Task<IActionResult> Reply(long id, ReplyInput input, CancellationToken ct)
    {
        if (UserId is not Guid admin) return Unauthorized();
        if (!await IsActiveAdminAsync(admin, ct)) return Forbid();
        if (string.IsNullOrWhiteSpace(input.Message)) return BadRequest(new { message = "Hãy nhập nội dung phản hồi." });

        var target = await db.EmployerSupportTickets.AsNoTracking().Where(item => item.Id == id)
            .Select(item => new { item.SubmittedBy, item.Subject }).SingleOrDefaultAsync(ct);
        if (target is null) return NotFound();
        var now = DateTimeOffset.UtcNow;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var affected = await db.EmployerSupportTickets.Where(item => item.Id == id && item.RepliedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Reply, input.Message.Trim())
                .SetProperty(item => item.RepliedAt, now).SetProperty(item => item.RepliedBy, admin), ct);
        if (affected != 1) return Conflict(new { message = "Yêu cầu này đã được phản hồi." });
        db.Notifications.Add(new Notification
        {
            UserId = target.SubmittedBy, Type = "EMPLOYER_SUPPORT", Title = "Yêu cầu hỗ trợ đã được phản hồi",
            Content = target.Subject, TargetUrl = "/employer/dashboard/support", CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return NoContent();
    }

    private Guid? UserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id)
        && id != Guid.Empty ? id : null;
    private string? AccountTypeClaim => User.FindFirstValue("account_type");

    private async Task<bool> IsActiveAdminAsync(Guid userId, CancellationToken ct) =>
        AccountTypeClaim == "Admin" && await db.Users.AnyAsync(user => user.Id == userId
            && user.Status == UserStatus.Active && user.AccountType == AccountType.Admin, ct);

    private Task<long?> EmployerCompanyAsync(Guid userId, CancellationToken ct) => db.CompanyMembers.AsNoTracking()
        .ForEmployerProfile(userId)
        .Where(item => (item.Status == "ACTIVE" || item.Status == "PENDING")
            && item.CompanyProfile.Status != "BANNED" && item.User.Status == UserStatus.Active)
        .Select(item => (long?)item.CompanyId).FirstOrDefaultAsync(ct);

    public sealed record TicketInput(Guid RequestId, [Required] string Category, [Required, StringLength(150)] string Subject,
        [Required, StringLength(2000)] string Description);
    public sealed record ReplyInput([Required, StringLength(2000)] string Message);
}
