using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Api.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize(Policy = EmployerVerificationPolicy.Name)]
[Route("api/employer/workspace")]
public sealed class EmployerWorkspaceController(AppDbContext db) : ControllerBase
{
    [AllowAnonymous]
    [HttpGet("join-companies")]
    public async Task<IActionResult> SearchJoinCompanies([FromQuery] string? query, CancellationToken ct,
        [FromQuery, Range(1, 10000)] int? page = null)
    {
        var search = query?.Trim() ?? string.Empty;
        if (search.Length == 1 || search.Length > 100)
            return BadRequest(new { message = "Nhập từ 2 đến 100 ký tự để tìm doanh nghiệp." });

        var pattern = $"%{search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
        var taxCode = TaxCodeNormalizer.Normalize(search);
        var companies = db.CompanyProfiles.AsNoTracking().OpenForRecruiterRequests();
        if (search.Length > 0)
            companies = companies.Where(company => (taxCode != null && company.TaxCode == taxCode)
                || EF.Functions.ILike(company.CompanyName, pattern, "\\"));

        var ordered = taxCode is null
            ? companies.OrderBy(company => company.CompanyName)
            : companies.OrderByDescending(company => company.TaxCode == taxCode).ThenBy(company => company.CompanyName);
        var results = ordered.ThenBy(company => company.Id)
            .Select(company => new { company.Id, company.CompanyName, company.TaxCode, company.LogoUrl, company.Industry });

        if (!page.HasValue) return Ok(await results.Take(12).ToListAsync(ct));
        const int pageSize = 8;
        var rows = await results.Skip((page.Value - 1) * pageSize).Take(pageSize + 1).ToListAsync(ct);
        return Ok(new { items = rows.Take(pageSize), hasNextPage = page.Value < 10000 && rows.Count > pageSize });
    }

    [HttpGet("plans")]
    public async Task<IActionResult> Plans(CancellationToken ct)
    {
        var companyId = await CompanyIdAsync(ct);
        if (!companyId.HasValue) return Forbid();
        return Ok(await db.RecruitmentPlans.AsNoTracking()
            .Where(plan => plan.CompanyId == companyId)
            .OrderByDescending(plan => plan.UpdatedAt)
            .Select(plan => new
            {
                plan.Id, plan.JobId, jobTitle = plan.Job == null ? null : plan.Job.Title,
                plan.Position, plan.Level, plan.Headcount, plan.TargetDate, plan.BudgetVnd, plan.Note, plan.Status, plan.UpdatedAt
            }).ToListAsync(ct));
    }

    [HttpPost("plans")]
    public async Task<IActionResult> CreatePlan(PlanInput input, CancellationToken ct)
    {
        var companyId = await CompanyIdAsync(ct);
        if (!companyId.HasValue) return Forbid();
        if (!await ValidPlanAsync(input, companyId.Value, ct)) return InvalidPlan();
        var now = DateTimeOffset.UtcNow;
        var plan = new RecruitmentPlan
        {
            CompanyId = companyId.Value, Position = input.Position.Trim(), Level = Clean(input.Level),
            Headcount = input.Headcount, JobId = input.JobId, TargetDate = input.TargetDate,
            BudgetVnd = input.BudgetVnd, Note = Clean(input.Note), Status = input.Status,
            CreatedAt = now, UpdatedAt = now
        };
        db.RecruitmentPlans.Add(plan);
        await db.SaveChangesAsync(ct);
        return Ok(new { plan.Id });
    }

    [HttpPut("plans/{id:long}")]
    public async Task<IActionResult> UpdatePlan(long id, PlanInput input, CancellationToken ct)
    {
        var companyId = await CompanyIdAsync(ct);
        if (!companyId.HasValue) return Forbid();
        if (!input.ExpectedUpdatedAt.HasValue || !await ValidPlanAsync(input, companyId.Value, ct)) return InvalidPlan();

        var changed = await db.RecruitmentPlans
            .Where(plan => plan.Id == id && plan.CompanyId == companyId && plan.UpdatedAt == input.ExpectedUpdatedAt.Value)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(plan => plan.Position, input.Position.Trim())
                .SetProperty(plan => plan.Level, Clean(input.Level))
                .SetProperty(plan => plan.Headcount, input.Headcount)
                .SetProperty(plan => plan.JobId, input.JobId)
                .SetProperty(plan => plan.TargetDate, input.TargetDate)
                .SetProperty(plan => plan.BudgetVnd, input.BudgetVnd)
                .SetProperty(plan => plan.Note, Clean(input.Note))
                .SetProperty(plan => plan.Status, input.Status)
                .SetProperty(plan => plan.UpdatedAt, DateTimeOffset.UtcNow), ct);
        return changed == 1 ? NoContent() : Conflict(new { message = "Kế hoạch đã thay đổi. Hãy tải lại danh sách trước khi sửa." });
    }

    [HttpGet("team")]
    public async Task<IActionResult> Team(CancellationToken ct)
    {
        var companyId = await CompanyIdAsync(ct);
        if (!companyId.HasValue || EmployerId is not Guid userId) return Forbid();
        var canReview = await ActiveOwners(userId).AnyAsync(member => member.CompanyId == companyId, ct);
        var members = await db.CompanyMembers.AsNoTracking().Where(item => item.CompanyId == companyId
                && (canReview || item.Status == "ACTIVE" || item.UserId == userId))
            .OrderByDescending(item => item.MemberRole == "OWNER").ThenByDescending(item => item.Status == "PENDING").ThenBy(item => item.FullName)
            .Select(item => new
            {
                item.Id, item.FullName, item.MemberRole, item.Status, item.CreatedAt,
                email = canReview ? item.User.Email : null
            }).ToListAsync(ct);
        return Ok(new { canReview, members });
    }

    [HttpPut("team/{memberId:long}/decision")]
    public async Task<IActionResult> DecideJoin(long memberId, JoinDecision input, CancellationToken ct)
    {
        if (EmployerId is not Guid userId) return Forbid();
        if (input.Decision is not ("APPROVE" or "REJECT"))
            return BadRequest(new { message = "Hãy chọn duyệt hoặc từ chối yêu cầu gia nhập." });

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var companyId = await CompanyIdAsync(ct, requireVerified: true);
        if (!companyId.HasValue) return Forbid();
        var owner = await ActiveOwners(userId).Where(item => item.CompanyId == companyId)
            .OrderBy(item => item.Id).Select(item => new { item.Id, item.CompanyId }).FirstOrDefaultAsync(ct);
        if (owner is null) return Forbid();

        // Serialize seat checks with other approvals and subscription changes for this company.
        var reserved = await db.CompanyProfiles.Where(company => company.Id == owner.CompanyId && company.Status == "ACTIVE")
            .ExecuteUpdateAsync(setters => setters.SetProperty(company => company.UpdatedAt, company => company.UpdatedAt), ct);
        if (reserved != 1) return Forbid();

        var approving = input.Decision == "APPROVE";
        var target = db.CompanyMembers.Where(item => item.Id == memberId && item.CompanyId == owner.CompanyId
            && item.MemberRole == "RECRUITER" && item.User.Status == UserStatus.Active
            && item.User.AccountType == AccountType.Employer
            && (item.Status == "PENDING" || (approving && item.Status == "REJECTED")));
        if (!await target.AnyAsync(ct))
            return Conflict(new { message = "Yêu cầu không còn chờ duyệt hoặc không thuộc doanh nghiệp." });

        if (approving)
        {
            var now = DateTimeOffset.UtcNow;
            var limit = await db.CompanySubscriptions.AsNoTracking()
                .Where(item => item.CompanyId == owner.CompanyId && item.Status == "ACTIVE"
                    && item.StartAt <= now && item.EndAt > now)
                .OrderByDescending(item => item.EndAt).ThenByDescending(item => item.Id)
                .Select(item => item.Package.MemberLimit).FirstOrDefaultAsync(ct);
            if (limit.HasValue && await db.CompanyMembers.CountAsync(item =>
                item.CompanyId == owner.CompanyId && item.Status == "ACTIVE", ct) >= limit.Value)
                return Conflict(new { message = "Gói hiện tại đã đủ số thành viên. Kiểm tra hạn mức trước khi duyệt." });
        }

        var authorizedOwner = ActiveOwners(userId).Where(actor => actor.Id == owner.Id);
        var changed = await target.Where(item => authorizedOwner.Any(actor => actor.CompanyId == item.CompanyId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, approving ? "ACTIVE" : "REJECTED"), ct);
        if (changed != 1) return Conflict(new { message = "Yêu cầu vừa thay đổi. Hãy tải lại danh sách." });
        await transaction.CommitAsync(ct);
        return NoContent();
    }

    private Guid? EmployerId => User.FindFirstValue("account_type") == "Employer"
        && Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var userId)
        && userId != Guid.Empty ? userId : null;

    private IQueryable<CompanyMember> ActiveOwners(Guid userId) => db.CompanyMembers.AsNoTracking()
        .Where(member => member.UserId == userId && member.MemberRole == "OWNER"
            && member.Status == "ACTIVE" && member.CompanyProfile.Status == "ACTIVE"
            && member.User.Status == UserStatus.Active && member.User.AccountType == AccountType.Employer);

    public sealed record JoinDecision([Required] string Decision);

    [HttpGet("report")]
    public async Task<IActionResult> Report(int days = 30, CancellationToken ct = default)
    {
        var companyId = await CompanyIdAsync(ct);
        if (!companyId.HasValue) return Forbid();
        if (days is not (7 or 30 or 90)) return BadRequest(new { message = "Chọn 7, 30 hoặc 90 ngày." });

        var from = DateTimeOffset.UtcNow.AddDays(-days);
        var jobs = db.Jobs.AsNoTracking().Where(item => item.CompanyId == companyId);
        var applications = db.JobApplications.AsNoTracking()
            .Where(item => item.Job.CompanyId == companyId && item.AppliedAt >= from);
        var invites = db.JobInvitations.AsNoTracking()
            .Where(item => item.Job.CompanyId == companyId && item.CreatedAt >= from);
        var rows = await jobs
            .Where(job => job.CreatedAt >= from.UtcDateTime
                || applications.Any(item => item.JobId == job.Id) || invites.Any(item => item.JobId == job.Id))
            .Select(job => new
            {
                job.Id, job.Title, job.CreatedAt,
                applications = applications.Count(item => item.JobId == job.Id),
                pending = applications.Count(item => item.JobId == job.Id && item.Status == "RECEIVED"),
                interviewed = applications.Count(item => item.JobId == job.Id && item.Interviews.Any(interview => interview.Status == "CONFIRMED")),
                hired = applications.Count(item => item.JobId == job.Id && item.Status == "HIRED"),
                invitations = invites.Count(item => item.JobId == job.Id),
                accepted = invites.Count(item => item.JobId == job.Id && item.Status == "ACCEPTED")
            })
            .OrderByDescending(row => row.applications).ThenByDescending(row => row.CreatedAt)
            .ToListAsync(ct);
        return Ok(rows);
    }

    [HttpGet("interviews")]
    public async Task<IActionResult> Interviews(CancellationToken ct)
    {
        var companyId = await CompanyIdAsync(ct, requireVerified: true);
        if (!companyId.HasValue) return Forbid();
        var now = DateTimeOffset.UtcNow;
        return Ok(await db.InterviewSchedules.AsNoTracking().Where(item => item.Application.Job.CompanyId == companyId
                && item.ScheduledStart >= now.AddDays(-30) && item.ScheduledStart <= now.AddDays(90))
            .OrderBy(item => item.ScheduledStart).ThenBy(item => item.Id).Take(250)
            .Select(item => new
            {
                item.Id, item.Application.JobId, jobTitle = item.Application.Job.Title,
                candidateName = item.Application.CandidateProfile.FullName, item.ScheduledStart, item.Status, item.Note
            }).ToListAsync(ct));
    }

    [HttpGet("activity")]
    public async Task<IActionResult> Activity(CancellationToken ct)
    {
        var companyId = await CompanyIdAsync(ct);
        if (!companyId.HasValue) return Forbid();
        var movements = await db.ApplicationStatusHistories.AsNoTracking()
            .Where(item => item.Application.Job.CompanyId == companyId)
            .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id).Take(40)
            .Select(item => new
            {
                item.Id, item.Application.JobId, jobTitle = item.Application.Job.Title,
                item.NewStatus, item.CreatedAt
            }).ToListAsync(ct);
        return Ok(movements);
    }

    private async Task<long?> CompanyIdAsync(CancellationToken ct, bool requireVerified = false)
    {
        if (EmployerId is not Guid userId) return null;

        return await db.CompanyMembers.AsNoTracking().ForEmployerProfile(userId)
            .Where(item => (item.Status == "ACTIVE" || (item.MemberRole == "OWNER" && item.Status == "PENDING"))
                && item.CompanyProfile.Status != "BANNED" && item.User.Status == UserStatus.Active
                && (!requireVerified || (item.Status == "ACTIVE" && item.CompanyProfile.Status == "ACTIVE")))
            .Select(item => (long?)item.CompanyId).FirstOrDefaultAsync(ct);
    }

    private Task<bool> ValidPlanAsync(PlanInput input, long companyId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Position) || input.Status is not ("OPEN" or "HOLD" or "COMPLETED")
            || (input.BudgetVnd.HasValue && (input.BudgetVnd.Value < 0 || input.BudgetVnd.Value > 999_999_999_999m
                || input.BudgetVnd != decimal.Truncate(input.BudgetVnd.Value)))) return Task.FromResult(false);
        return input.JobId is long jobId
            ? db.Jobs.AnyAsync(job => job.Id == jobId && job.CompanyId == companyId, ct)
            : Task.FromResult(true);
    }

    private IActionResult InvalidPlan() => BadRequest(new { message = "Kiểm tra vị trí, ngân sách, trạng thái hoặc tin tuyển dụng đã liên kết." });
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public sealed record PlanInput(
        [Required, StringLength(150)] string Position, [StringLength(80)] string? Level,
        [Range(1, 5000)] int Headcount, DateOnly? TargetDate, decimal? BudgetVnd, long? JobId,
        [StringLength(1000)] string? Note, [Required] string Status, DateTimeOffset? ExpectedUpdatedAt);
}
