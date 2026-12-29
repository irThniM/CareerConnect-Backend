using CareerConnect.Infrastructure.Ai;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Api.Auth;
using CareerConnect.Api.Ranking;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector.EntityFrameworkCore;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/recruitment")]
public sealed class RecruitmentDiscoveryController(AppDbContext db) : ControllerBase
{
    [HttpGet("visibility")]
    public async Task<IActionResult> GetVisibility(CancellationToken ct)
    {
        if (AccountId(AccountType.Candidate) is not Guid userId) return Forbid();
        var setting = await db.CandidateProfiles.AsNoTracking()
            .Where(item => item.UserId == userId)
            .Select(item => new { enabled = item.RecruiterSearchEnabled }).SingleOrDefaultAsync(ct);
        return setting is null ? NotFound() : Ok(setting);
    }

    [HttpPut("visibility")]
    public async Task<IActionResult> SetVisibility(VisibilityInput input, CancellationToken ct)
    {
        if (AccountId(AccountType.Candidate) is not Guid userId) return Forbid();
        var updated = await db.CandidateProfiles.Where(item => item.UserId == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.RecruiterSearchEnabled, input.Enabled), ct);
        return updated == 1 ? Ok(new { enabled = input.Enabled }) : NotFound();
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpGet("jobs/{jobId:long}/candidates")]
    public async Task<IActionResult> GetCandidates(long jobId, CancellationToken ct, [FromQuery] string? ranking = null)
    {
        if (AccountId(AccountType.Employer) is not Guid userId) return Forbid();
        if (ranking is not (null or "current" or "learned")) return BadRequest();
        var useLearnedRanking = ranking == "learned";
        var job = await EmployerJobs(userId).Include(item => item.JobProfile)
            .ThenInclude(profile => profile.RequiredSkills).ThenInclude(skill => skill.Skill)
            .SingleOrDefaultAsync(item => item.Id == jobId, ct);
        if (job is null) return NotFound(new { message = "Không tìm thấy tin của doanh nghiệp." });

        var accepting = JobPublicationPolicy.IsAccepting(job, DateTime.UtcNow);
        var invitations = await db.JobInvitations.AsNoTracking().Where(item => item.JobId == jobId)
            .OrderByDescending(item => item.CreatedAt)
            .Select(item => new
            {
                item.Id, item.Status, item.CreatedAt,
                applicationId = item.Status == "ACCEPTED"
                    ? db.JobApplications.Where(application => application.InvitationId == item.Id && application.JobId == jobId)
                        .Select(application => (long?)application.Id).FirstOrDefault()
                    : null,
                candidateName = item.CandidateProfile.RecruiterSearchEnabled || item.Status == "ACCEPTED"
                    ? item.CandidateProfile.FullName : "Ứng viên đã ẩn hồ sơ"
            }).ToListAsync(ct);

        if (!accepting) return Ok(new { job.Title, accepting, invitations, candidates = Array.Empty<object>() });

        var required = SkillMatcher.Requirements(job.JobProfile.RequiredSkills.Select(item => item.Skill.Name),
            job.JobProfile.JobRequirements);
        var version = LocalTextEmbedding.Instance.Version;
        var embedding = job.JobProfile.LocalEmbeddingVersion == version ? job.JobProfile.LocalEmbedding : null;
        var eligibleProfiles = db.CandidateProfiles.AsNoTracking()
            .Where(item => item.RecruiterSearchEnabled && item.IsLookingForJob && item.User.Status == UserStatus.Active
                && !db.JobApplications.Any(application => application.JobId == jobId && application.CandidateProfileId == item.Id)
                && !db.JobInvitations.Any(invitation => invitation.JobId == jobId && invitation.CandidateProfileId == item.Id
                    && invitation.Status != "CANCELED"));

        var eligible = eligibleProfiles.Select(item => new
        {
            item.Id, item.FullName, item.ProfessionalTitle, item.Summary,
            Tags = item.Skills.Select(skill => skill.Skill.Name).ToList(),
            Structured = item.Resume == null ? null : item.Resume.StructuredData,
            Extracted = item.Resume == null ? null : item.Resume.ExtractedText,
            Distance = embedding == null || item.LocalEmbedding == null || item.LocalEmbeddingVersion != version
                ? (double?)null : item.LocalEmbedding.CosineDistance(embedding)
        });

        // Stream private evidence. Only job-relevant skill names leave the service.
        var titleTokens = CandidateRanker.TitleTokens(job.Title);
        var ranked = new PriorityQueue<RankedCandidate, (bool Supported, double Score, double Tie, long ReverseId)>();
        await foreach (var item in eligible.AsAsyncEnumerable().WithCancellation(ct))
        {
            var (skills, workSkills, projectSkills) = SkillMatcher.Preview(required, item.Tags, item.Summary, item.Structured, item.Extracted);
            var similarity = SkillMatcher.Similarity(item.Distance);
            var score = useLearnedRanking
                ? CandidateRanker.Instance.Score(skills.Matched.Length, required.Length, titleTokens, item.ProfessionalTitle)
                : skills.Matched.Length;
            if (useLearnedRanking ? score <= 0 : !skills.Include(similarity, LocalTextEmbedding.Instance.MinimumSimilarity))
                continue;

            var relatedOnly = skills.IsRelatedOnly(similarity, LocalTextEmbedding.Instance.MinimumSimilarity);
            var priority = (!relatedOnly, score, useLearnedRanking ? 0d : -(item.Distance ?? 2), -item.Id);
            ranked.Enqueue(new(item.Id, item.FullName, item.ProfessionalTitle, skills.Matched, skills.Missing, workSkills, projectSkills,
                useLearnedRanking ? null : similarity, useLearnedRanking ? Math.Round(score, 3) : null, relatedOnly), priority);
            if (ranked.Count > 30) ranked.Dequeue();
        }
        var candidates = new RankedCandidate[ranked.Count];
        for (var index = candidates.Length - 1; index >= 0; index--)
            candidates[index] = ranked.Dequeue();
        return Ok(new { job.Title, accepting, invitations, candidates, ranking = useLearnedRanking ? "learned" : "current" });
    }

    private sealed record RankedCandidate(long Id, string FullName, string? ProfessionalTitle,
        string[] MatchingSkills, string[] MissingSkills, string[] WorkSkills, string[] ProjectSkills,
        int? Similarity, double? RankScore, bool RelatedOnly);

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpGet("jobs/{jobId:long}/applications/{applicationId:long}/cv-link")]
    public async Task<IActionResult> GetSubmittedCvLink(long jobId, long applicationId,
        [FromServices] IResumePreviewLinks previewLinks, CancellationToken ct)
    {
        if (AccountId(AccountType.Employer) is not Guid userId) return Forbid();
        var companyJobs = EmployerJobs(userId);
        var resume = await db.JobApplications.AsNoTracking()
            .Where(item => item.Id == applicationId && item.JobId == jobId
                && companyJobs.Any(job => job.Id == item.JobId))
            .Select(item => new { item.ResumeCloudinaryPublicIdSnapshot, item.ResumeFileNameSnapshot })
            .SingleOrDefaultAsync(ct);
        if (resume is null || string.IsNullOrWhiteSpace(resume.ResumeCloudinaryPublicIdSnapshot))
            return NotFound(new { message = "Không tìm thấy file CV đã nộp." });

        Response.Headers.CacheControl = "no-store";
        return Ok(new { url = previewLinks.CreatePreviewUrl(resume.ResumeCloudinaryPublicIdSnapshot, resume.ResumeFileNameSnapshot) });
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpPost("jobs/{jobId:long}/invitations")]
    public async Task<IActionResult> Invite(long jobId, InvitationInput input, CancellationToken ct)
    {
        if (AccountId(AccountType.Employer) is not Guid userId) return Forbid();
        if (!await EmployerJobs(userId).AnyAsync(item => item.Id == jobId, ct))
            return NotFound(new { message = "Không tìm thấy tin của doanh nghiệp." });
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // Share the profile lock with CV submission and the visibility toggle.
        var eligible = await db.CandidateProfiles
            .Where(item => item.Id == input.CandidateProfileId && item.RecruiterSearchEnabled
                && item.IsLookingForJob && item.User.Status == UserStatus.Active)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt), ct);
        if (eligible != 1) return NotFound(new { message = "Hồ sơ không còn nhận lời mời." });

        var currentJobs = EmployerJobs(userId).Where(item => item.Id == jobId && item.Status == "OPEN"
            && (item.ApplicationDeadline ?? item.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) > DateTime.UtcNow);
        var reserved = await currentJobs.ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt), ct);
        if (reserved != 1) return Conflict(new { message = "Tin không còn nhận hồ sơ hoặc bạn không có quyền gửi lời mời." });

        var job = await currentJobs.Select(item => new { item.Title, item.Company.CompanyName, item.CompanyId }).SingleOrDefaultAsync(ct);
        if (job is null) return Conflict(new { message = "Tin không còn nhận hồ sơ." });
        var member = await db.CompanyMembers.Where(item => item.UserId == userId && item.CompanyId == job.CompanyId && item.Status == "ACTIVE")
            .Select(item => (long?)item.Id).FirstOrDefaultAsync(ct);
        if (!member.HasValue) return Forbid();

        var invitations = db.JobInvitations.Where(item => item.JobId == jobId && item.CandidateProfileId == input.CandidateProfileId);
        if (await db.JobApplications.AnyAsync(item => item.JobId == jobId && item.CandidateProfileId == input.CandidateProfileId, ct)
            || await invitations.AnyAsync(item => item.Status != "CANCELED", ct))
            return Conflict(new { message = "Ứng viên đã nộp hồ sơ hoặc đã nhận lời mời cho tin này." });

        var candidate = await db.CandidateProfiles.Where(item => item.Id == input.CandidateProfileId)
            .Select(item => item.UserId).SingleAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var message = string.IsNullOrWhiteSpace(input.Message) ? null : input.Message.Trim();
        // The job/profile pair is unique. Resending a canceled invitation reopens that row.
        var reopened = await invitations.Where(item => item.Status == "CANCELED")
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, "PENDING")
                .SetProperty(item => item.InvitedByMemberId, member.Value)
                .SetProperty(item => item.Message, message)
                .SetProperty(item => item.CreatedAt, now)
                .SetProperty(item => item.RespondedAt, (DateTimeOffset?)null), ct);
        if (reopened == 0)
        {
            db.JobInvitations.Add(new JobInvitation
            {
                JobId = jobId, CandidateProfileId = input.CandidateProfileId, InvitedByMemberId = member.Value,
                Message = message, CreatedAt = now
            });
        }
        db.Notifications.Add(new Notification
        {
            UserId = candidate, Type = "JOB_INVITATION", Title = "Bạn có lời mời ứng tuyển",
            Content = $"{Notification.Label(job.CompanyName)} mời bạn ứng tuyển vị trí “{Notification.Label(job.Title)}”.",
            TargetUrl = "/invitations"
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "UX_job_invitations_job_candidate" })
        {
            return Conflict(new { message = "Lời mời đã được gửi." });
        }
        await transaction.CommitAsync(ct);
        return NoContent();
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpPut("jobs/{jobId:long}/invitations/{invitationId:long}/cancel")]
    public async Task<IActionResult> CancelInvitation(long jobId, long invitationId, CancellationToken ct)
    {
        if (AccountId(AccountType.Employer) is not Guid userId) return Forbid();
        var companyJobs = EmployerJobs(userId).Where(job => job.Id == jobId);
        var invitation = db.JobInvitations.Where(item => item.Id == invitationId && item.JobId == jobId
            && companyJobs.Any(job => job.Id == item.JobId));
        var now = DateTimeOffset.UtcNow;
        var changed = await invitation.Where(item => item.Status == "PENDING")
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, "CANCELED")
                .SetProperty(item => item.RespondedAt, now), ct);
        if (changed == 1) return NoContent();

        var status = await invitation.Select(item => item.Status).SingleOrDefaultAsync(ct);
        return status switch
        {
            "CANCELED" => NoContent(),
            null => NotFound(new { message = "Không tìm thấy lời mời cho tin này." }),
            _ => Conflict(new { message = "Lời mời không còn chờ phản hồi." })
        };
    }

    [HttpGet("invitations/me")]
    public async Task<IActionResult> GetInbox(CancellationToken ct)
    {
        if (AccountId(AccountType.Candidate) is not Guid userId) return Forbid();
        var now = DateTime.UtcNow;
        return Ok(await db.JobInvitations.AsNoTracking().Where(item => item.CandidateProfile.UserId == userId)
            .OrderByDescending(item => item.CreatedAt).Select(item => new
            {
                item.Id, item.JobId, jobTitle = item.Job.Title, item.Job.Company.CompanyName, item.Status, item.Message,
                item.CreatedAt, accepting = item.Job.Status == "OPEN" && item.Job.Company.Status == "ACTIVE"
                    && (item.Job.ApplicationDeadline ?? item.Job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) > now
            }).ToListAsync(ct));
    }

    [HttpPut("invitations/{invitationId:long}/decline")]
    public async Task<IActionResult> Decline(long invitationId, CancellationToken ct)
    {
        if (AccountId(AccountType.Candidate) is not Guid userId) return Forbid();
        var now = DateTimeOffset.UtcNow;
        var changed = await db.JobInvitations
            .Where(item => item.Id == invitationId && item.CandidateProfile.UserId == userId && item.Status == "PENDING")
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, "DECLINED")
                .SetProperty(item => item.RespondedAt, now), ct);
        return changed == 1 ? NoContent() : Conflict(new { message = "Lời mời không còn chờ phản hồi." });
    }

    private IQueryable<Job> EmployerJobs(Guid userId) => db.Jobs.AsNoTracking().Where(job => job.Company.Status == "ACTIVE"
        && db.CompanyMembers.Any(item => item.CompanyId == job.CompanyId && item.UserId == userId && item.Status == "ACTIVE"));

    private Guid? AccountId(AccountType expected)
    {
        var type = User.FindFirstValue("account_type") ?? User.FindFirstValue("AccountType");
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return string.Equals(type, expected.ToString(), StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(id, out var userId) && userId != Guid.Empty ? userId : null;
    }

    public sealed record VisibilityInput(bool Enabled);
    public sealed record InvitationInput(long CandidateProfileId, [StringLength(1000)] string? Message);
}
