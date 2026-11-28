using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using CareerConnect.Api.Auth;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize(Policy = EmployerVerificationPolicy.Name)]
[Route("api/offers")]
public sealed class JobOffersController(AppDbContext db) : ControllerBase
{
    private const int PageSize = 20;

    [HttpGet]
    public async Task<IActionResult> List(long? applicationId, long? before, CancellationToken ct)
    {
        if (Identity() is not { } actor) return Forbid();
        if (applicationId is <= 0 || before is <= 0) return BadRequest();
        var now = DateTimeOffset.UtcNow;
        var visible = Applications(actor).AsNoTracking();
        object? application = null;
        if (applicationId.HasValue)
        {
            visible = visible.Where(item => item.Id == applicationId.Value);
            var summary = await visible.Select(item => new
            {
                item.Id, item.JobId, JobTitle = item.Job.Title, item.Job.Company.CompanyName,
                CandidateName = item.CandidateProfile.FullName, item.Status,
                hasActiveOffer = db.JobOffers.Any(offer => offer.ApplicationId == item.Id
                    && (offer.Status == "ACCEPTED" || (offer.Status == "PENDING" && offer.RespondBy > now)))
            }).SingleOrDefaultAsync(ct);
            if (summary is null) return ApplicationNotFound();
            application = new
            {
                summary.Id, summary.JobId, summary.JobTitle, summary.CompanyName, summary.CandidateName, summary.Status,
                canSend = !actor.Candidate && !summary.hasActiveOffer && JobOfferWorkflow.CanSend(summary.Status)
            };
        }

        var query = db.JobOffers.AsNoTracking()
            .Where(offer => visible.Any(item => item.Id == offer.ApplicationId));
        if (before.HasValue) query = query.Where(offer => offer.Id < before.Value);
        var rows = await query.OrderByDescending(offer => offer.Id).Take(PageSize + 1).Select(offer => new
        {
            offer.Id, offer.ApplicationId, offer.Application.JobId, jobTitle = offer.Application.Job.Title,
            offer.Application.Job.Company.CompanyName, candidateName = offer.Application.CandidateProfile.FullName,
            offer.GrossSalaryVnd, offer.StartDate, offer.RespondBy, offer.Terms, offer.CreatedAt, offer.RespondedAt,
            status = offer.Status == "PENDING" && offer.RespondBy <= now ? "EXPIRED" : offer.Status,
            actionable = offer.Application.Status == "OFFERED" && offer.Application.Job.Company.Status == "ACTIVE"
                && !string.IsNullOrWhiteSpace(offer.Application.Job.Company.LicensePdfUrl)
        }).ToListAsync(ct);
        return Ok(new { application, items = rows.Take(PageSize), next = rows.Count > PageSize ? (long?)rows[PageSize - 1].Id : null });
    }

    [HttpPost("applications/{applicationId:long}")]
    public async Task<IActionResult> Send(long applicationId, SendOfferInput input, CancellationToken ct)
    {
        if (Identity() is not { Candidate: false } actor) return Forbid();
        if (input.GrossSalaryVnd is <= 0 or > 9_007_199_254_740_991L
            || input.RespondBy <= DateTimeOffset.UtcNow
            || input.RespondBy > DateTimeOffset.MaxValue.AddHours(-7)
            || input.StartDate < DateOnly.FromDateTime(input.RespondBy.ToOffset(TimeSpan.FromHours(7)).DateTime))
            return BadRequest(new { message = "Hãy nhập lương hợp lệ, hạn phản hồi trong tương lai và ngày bắt đầu từ ngày hết hạn phản hồi." });

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var application = await LockApplicationAsync(actor, applicationId, ct);
        if (application is null) return ApplicationNotFound();
        var now = DateTimeOffset.UtcNow;
        if (input.RespondBy <= now) return Conflict(new { message = "Hạn phản hồi đã qua." });
        if (!JobOfferWorkflow.CanSend(application.Status)) return Conflict(new { message = "Chuyển hồ sơ sang đang xem xét hoặc phỏng vấn trước khi gửi đề nghị." });
        if (await db.JobOffers.AnyAsync(offer => offer.ApplicationId == applicationId
            && (offer.Status == "ACCEPTED" || (offer.Status == "PENDING" && offer.RespondBy > now)), ct))
            return Conflict(new { message = "Hồ sơ đã có một đề nghị đang được xử lý." });

        db.JobOffers.Add(new JobOffer
        {
            ApplicationId = applicationId, SentByUserId = actor.Id, GrossSalaryVnd = input.GrossSalaryVnd,
            StartDate = input.StartDate, RespondBy = input.RespondBy.ToUniversalTime(), Terms = input.Terms?.Trim(),
            CreatedAt = now, UpdatedAt = now
        });
        ChangeApplication(application, "OFFERED", actor.Id, now);
        await db.InterviewSchedules.Where(item => item.ApplicationId == applicationId && item.ScheduledStart > now
            && (item.Status == "PROPOSED" || item.Status == "CONFIRMED"))
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, "CANCELLED").SetProperty(item => item.UpdatedAt, now), ct);
        NotifyCandidate(application, "OFFER_SENT", "Bạn có đề nghị nhận việc", now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return NoContent();
    }

    [HttpPut("{offerId:long}/response")]
    public Task<IActionResult> Respond(long offerId, OfferAction input, CancellationToken ct) =>
        ChangeOfferAsync(offerId, input.Action, candidate: true, ct);

    [HttpPut("{offerId:long}/decision")]
    public Task<IActionResult> Decide(long offerId, OfferAction input, CancellationToken ct) =>
        ChangeOfferAsync(offerId, input.Action, candidate: false, ct);

    private async Task<IActionResult> ChangeOfferAsync(long offerId, string action, bool candidate, CancellationToken ct)
    {
        if (Identity() is not { } actor || actor.Candidate != candidate) return Forbid();
        if (candidate ? action is not ("ACCEPT" or "DECLINE") : action is not ("WITHDRAW" or "HIRE"))
            return BadRequest(new { message = "Thao tác đề nghị không hợp lệ." });

        var visible = Applications(actor, forUpdate: true);
        var applicationId = await db.JobOffers.AsNoTracking().Where(offer => offer.Id == offerId
            && visible.Any(item => item.Id == offer.ApplicationId)).Select(offer => (long?)offer.ApplicationId).SingleOrDefaultAsync(ct);
        if (!applicationId.HasValue) return OfferNotFound();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var application = await LockApplicationAsync(actor, applicationId.Value, ct);
        if (application is null) return OfferNotFound();
        var offer = await db.JobOffers.SingleAsync(item => item.Id == offerId && item.ApplicationId == application.Id, ct);
        var now = DateTimeOffset.UtcNow;
        var existing = JobOfferWorkflow.EffectiveStatus(offer, now);
        var desired = action switch { "ACCEPT" => "ACCEPTED", "DECLINE" => "DECLINED", "WITHDRAW" => "WITHDRAWN", _ => "HIRED" };
        if (existing == desired || (action == "ACCEPT" && existing == "HIRED")) return NoContent();
        var next = JobOfferWorkflow.Transition(existing, candidate, action);
        if (application.Status != "OFFERED" || next is null)
            return Conflict(new { message = existing == "EXPIRED" ? "Đề nghị đã hết hạn phản hồi." : "Trạng thái đề nghị đã thay đổi. Hãy tải lại danh sách." });

        offer.Status = next;
        offer.UpdatedAt = now;
        if (candidate) offer.RespondedAt = now;
        ChangeApplication(application, JobOfferWorkflow.ApplicationStatusAfter(next), actor.Id, now);
        if (candidate)
        {
            var recipients = await db.CompanyMembers.WithVerifiedBusiness()
                .Where(member => member.CompanyId == application.Job.CompanyId
                    && (member.UserId == offer.SentByUserId || member.MemberRole == "OWNER"))
                .Select(member => member.UserId).Distinct().ToListAsync(ct);
            foreach (var recipient in recipients)
                db.Notifications.Add(new Notification
                {
                    UserId = recipient, Type = "OFFER_RESPONDED",
                    Title = next == "ACCEPTED" ? "Ứng viên đã chấp nhận đề nghị" : "Ứng viên đã từ chối đề nghị",
                    Content = Notification.Label(application.Job.Title), CreatedAt = now,
                    TargetUrl = $"/employer/dashboard/offers?applicationId={application.Id}"
                });
        }
        else
        {
            NotifyCandidate(application, next == "HIRED" ? "OFFER_HIRED" : "OFFER_WITHDRAWN",
                next == "HIRED" ? "Doanh nghiệp đã chốt tuyển" : "Doanh nghiệp đã thu hồi đề nghị", now);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return NoContent();
    }

    private IQueryable<JobApplication> Applications(Actor actor, bool forUpdate = false)
    {
        if (actor.Candidate)
        {
            var own = db.JobApplications.Where(item => item.CandidateProfile.UserId == actor.Id
                && item.CandidateProfile.User.Status == UserStatus.Active);
            return forUpdate ? own.Where(item => item.Job.Company.Status == "ACTIVE"
                && !string.IsNullOrWhiteSpace(item.Job.Company.LicensePdfUrl)) : own;
        }
        var company = db.CompanyMembers.ForEmployerProfile(actor.Id).Take(1).WithVerifiedBusiness();
        return db.JobApplications.Where(item => company.Any(member => member.CompanyId == item.Job.CompanyId));
    }

    private async Task<JobApplication?> LockApplicationAsync(Actor actor, long id, CancellationToken ct)
    {
        // Serialize offers with other changes to application progress.
        var reserved = await Applications(actor, forUpdate: true).Where(item => item.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt), ct);
        if (reserved != 1) return null;
        return await db.JobApplications.Include(item => item.Job).Include(item => item.CandidateProfile)
            .SingleAsync(item => item.Id == id, ct);
    }

    private void ChangeApplication(JobApplication application, string status, Guid actor, DateTimeOffset now)
    {
        if (application.Status == status) return;
        db.ApplicationStatusHistories.Add(new ApplicationStatusHistory
        {
            ApplicationId = application.Id, OldStatus = application.Status, NewStatus = status, ChangedByUserId = actor, CreatedAt = now
        });
        application.Status = status;
        application.UpdatedAt = now;
    }

    private void NotifyCandidate(JobApplication application, string type, string title, DateTimeOffset now) =>
        db.Notifications.Add(new Notification
        {
            UserId = application.CandidateProfile.UserId, Type = type, Title = title,
            Content = Notification.Label(application.Job.Title), CreatedAt = now,
            TargetUrl = $"/offers?applicationId={application.Id}"
        });

    private Actor? Identity()
    {
        var role = User.FindFirstValue("account_type");
        return role is "Candidate" or "Employer"
            && Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id)
            && id != Guid.Empty ? new Actor(id, role == "Candidate") : null;
    }

    private NotFoundObjectResult ApplicationNotFound() => NotFound(new { message = "Không tìm thấy hồ sơ ứng tuyển." });
    private NotFoundObjectResult OfferNotFound() => NotFound(new { message = "Không tìm thấy đề nghị nhận việc." });

    private sealed record Actor(Guid Id, bool Candidate);
    public sealed record SendOfferInput(long GrossSalaryVnd, DateOnly StartDate, DateTimeOffset RespondBy, [StringLength(2000)] string? Terms);
    public sealed record OfferAction([Required] string Action);
}
