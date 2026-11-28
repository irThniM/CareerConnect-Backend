using System.Security.Claims;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/admin/recruiting")]
public sealed class AdminRecruitingController(AppDbContext db) : ControllerBase
{
    [HttpGet("insights")]
    public async Task<IActionResult> Insights(int days = 30, CancellationToken cancellationToken = default)
    {
        if (AdminId is not Guid adminId) return Forbid();
        if (days is not (7 or 30 or 90)) return BadRequest(new { message = "Chọn 7, 30 hoặc 90 ngày." });

        var until = DateTimeOffset.UtcNow;
        var from = until.AddDays(-days);
        var fromUtc = from.UtcDateTime;
        var untilUtc = until.UtcDateTime;
        var result = await db.Users.Where(user => user.Id == adminId
            && user.Status == UserStatus.Active && user.AccountType == AccountType.Admin)
            .Select(_ => new
            {
                publishedJobs = db.Jobs.Count(job => job.CreatedAt >= fromUtc && job.CreatedAt <= untilUtc
                    && (job.Status == "OPEN" || job.Status == "CLOSED" || job.Status == "EXPIRED")),
                directApplications = db.JobApplications.Count(item => item.AppliedAt >= from && item.AppliedAt <= until
                    && item.SourceType != "EMPLOYER_INVITE"),
                invitedApplications = db.JobApplications.Count(item => item.AppliedAt >= from && item.AppliedAt <= until
                    && item.SourceType == "EMPLOYER_INVITE"),
                sentInvitations = db.JobInvitations.Count(item => item.CreatedAt >= from && item.CreatedAt <= until),
                acceptedInvitations = db.JobInvitations.Count(item => item.CreatedAt >= from && item.CreatedAt <= until
                    && item.Status == "ACCEPTED"),
                proposedInterviews = db.InterviewSchedules.Count(item => item.CreatedAt >= from && item.CreatedAt <= until),
                confirmedInterviews = db.InterviewSchedules.Count(item => item.CreatedAt >= from && item.CreatedAt <= until
                    && item.Status == "CONFIRMED"),
                hiredApplications = db.ApplicationStatusHistories.Count(item => item.NewStatus == "HIRED"
                    && item.CreatedAt >= from && item.CreatedAt <= until),
                companiesToVerify = db.CompanyProfiles.Count(item => item.Status == "PENDING"),
                supportToAnswer = db.EmployerSupportTickets.Count(item => item.RepliedAt == null)
            })
            .SingleOrDefaultAsync(cancellationToken);
        return result is null ? Forbid() : Ok(result);
    }

    [HttpGet("jobs")]
    public async Task<IActionResult> Jobs(string? q, string? status, int page = 1, CancellationToken cancellationToken = default)
    {
        if (!await IsActiveAdminAsync(cancellationToken)) return Forbid();
        if (page is < 1 or > 10_000 || q?.Length > 120
            || status is not (null or "OPEN" or "EXPIRING" or "EXPIRED" or "CLOSED" or "PENDING_REVIEW" or "DRAFT"))
            return BadRequest(new { message = "Bộ lọc tin tuyển dụng không hợp lệ." });

        const int pageSize = 20;
        var now = DateTime.UtcNow;
        var week = now.AddDays(7);
        var query = db.Jobs.AsNoTracking().Select(job => new
        {
            Job = job,
            Deadline = job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)
        });
        var keyword = q?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(keyword))
            query = query.Where(row => row.Job.Title.ToLower().Contains(keyword)
                || row.Job.Position.ToLower().Contains(keyword) || row.Job.Company.CompanyName.ToLower().Contains(keyword));

        query = status switch
        {
            "OPEN" => query.Where(row => row.Job.Status == "OPEN" && row.Deadline > now),
            "EXPIRING" => query.Where(row => row.Job.Status == "OPEN" && row.Deadline > now && row.Deadline <= week),
            "EXPIRED" => query.Where(row => row.Job.Status == "EXPIRED" || (row.Job.Status == "OPEN" && row.Deadline <= now)),
            null => query,
            _ => query.Where(row => row.Job.Status == status)
        };

        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderByDescending(row => row.Job.Id).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(row => new
            {
                row.Job.Id, row.Job.Title, row.Job.Company.CompanyName, companyStatus = row.Job.Company.Status,
                status = row.Job.Status == "OPEN" && row.Deadline <= now ? "EXPIRED" : row.Job.Status,
                row.Job.CreatedAt, deadline = row.Deadline,
                applications = db.JobApplications.Count(item => item.JobId == row.Job.Id)
            })
            .ToListAsync(cancellationToken);
        return Ok(new { items, total, pageSize });
    }

    [HttpGet("jobs/{id:long}")]
    public async Task<IActionResult> JobDetails(long id, CancellationToken cancellationToken)
    {
        if (!await IsActiveAdminAsync(cancellationToken)) return Forbid();
        var now = DateTime.UtcNow;
        var item = await db.Jobs.AsNoTracking().Where(job => job.Id == id).Select(job => new
        {
            job.Id, job.Title, job.Position, job.Company.CompanyName, companyStatus = job.Company.Status,
            job.CreatedAt, deadline = job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays),
            status = job.Status == "OPEN" && (job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) <= now
                ? "EXPIRED" : job.Status,
            category = job.Category == null ? null : job.Category.Name,
            job.JobProfile.Location, job.JobProfile.JobDescription, job.JobProfile.JobRequirements,
            applications = db.JobApplications.Count(application => application.JobId == job.Id),
            invitations = db.JobInvitations.Count(invite => invite.JobId == job.Id)
        }).SingleOrDefaultAsync(cancellationToken);
        return item is null ? NotFound(new { message = "Không tìm thấy tin tuyển dụng." }) : Ok(item);
    }

    private Guid? AdminId => User.FindFirstValue("account_type") == nameof(AccountType.Admin)
        && Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id)
        && id != Guid.Empty ? id : null;

    private async Task<bool> IsActiveAdminAsync(CancellationToken cancellationToken) =>
        AdminId is Guid adminId && await db.Users.AnyAsync(user => user.Id == adminId
            && user.Status == UserStatus.Active && user.AccountType == AccountType.Admin, cancellationToken);
}
