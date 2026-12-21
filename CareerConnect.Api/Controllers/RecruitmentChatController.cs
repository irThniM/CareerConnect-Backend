using System.Security.Claims;
using CareerConnect.Api.Services;
using CareerConnect.Application.Companies;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/recruitment-chat")]
public sealed class RecruitmentChatController(AppDbContext db, RecruitmentChatEvents events) : ControllerBase
{
    private const int PageSize = 40;

    [HttpGet("conversations")]
    public async Task<IActionResult> Inbox(CancellationToken ct, [FromQuery] int page = 1)
    {
        var actor = await GetActorAsync(ct);
        if (actor is null) return Forbid();
        PreventCaching();
        var rows = await VisibleTo(actor)
            .OrderByDescending(item => item.UpdatedAt).ThenByDescending(item => item.Id)
            .Skip((Math.Clamp(page, 1, 1000) - 1) * PageSize).Take(PageSize + 1)
            .Select(item => new
            {
                item.Id, item.JobId, jobTitle = item.Job.Title, companyName = item.Job.Company.CompanyName,
                candidateName = db.CandidateProfiles.Where(profile => profile.UserId == item.CandidateUserId)
                    .Select(profile => profile.FullName).FirstOrDefault(),
                item.UpdatedAt,
                preview = item.Messages.OrderByDescending(message => message.Id)
                    .Select(message => message.Content.Substring(0, Math.Min(message.Content.Length, 120))).FirstOrDefault()
            }).ToListAsync(ct);
        return Ok(new { items = rows.Take(PageSize), hasMore = rows.Count > PageSize });
    }

    [HttpGet("jobs/{jobId:long}")]
    public async Task<IActionResult> JobChat(long jobId, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (actor is null || actor.CompanyId is not null) return Forbid();
        PreventCaching();
        var job = await db.Jobs.AsNoTracking().Include(item => item.Company).Include(item => item.CreatedByMember)
            .SingleOrDefaultAsync(item => item.Id == jobId && item.Company.Status == "ACTIVE", ct);
        if (job is null || !JobPublicationPolicy.IsAccepting(job, DateTime.UtcNow)) return NotFound();
        var id = await VisibleTo(actor).Where(item => item.JobId == jobId).Select(item => (long?)item.Id).SingleOrDefaultAsync(ct);
        var recruiter = job.CreatedByMember;
        var visibility = ContactVisibilityPolicy.Parse(recruiter.ContactVisibility);
        var showZalo = recruiter.Status == "ACTIVE" && (visibility.ShowZaloOnJobs
            || (visibility.ShowZalo && await db.JobApplications.AnyAsync(application =>
                application.JobId == jobId && application.CandidateProfile.UserId == actor.UserId, ct)));
        return Ok(new { conversationId = id, jobTitle = job.Title, companyName = job.Company.CompanyName,
            zaloNumber = showZalo ? recruiter.ZaloNumber : null });
    }

    [HttpGet("conversations/{id:long}/messages")]
    public async Task<IActionResult> History(long id, CancellationToken ct, [FromQuery] long? before = null)
    {
        var actor = await GetActorAsync(ct);
        if (actor is null) return Forbid();
        PreventCaching();
        var header = await VisibleTo(actor).Where(item => item.Id == id)
            .Select(item => new {
                item.Id, item.JobId, item.CandidateUserId, jobTitle = item.Job.Title, companyName = item.Job.Company.CompanyName,
                candidateName = db.CandidateProfiles.Where(profile => profile.UserId == item.CandidateUserId)
                    .Select(profile => profile.FullName).FirstOrDefault()
            }).SingleOrDefaultAsync(ct);
        if (header is null) return NotFound();
        var rows = await db.Messages.AsNoTracking()
            .Where(item => item.ConversationId == id && (before == null || item.Id < before))
            .OrderByDescending(item => item.Id).Take(PageSize + 1)
            .Select(item => new MessageView(item.Id, actor.CompanyId == null
                ? item.SenderUserId == actor.UserId : item.SenderUserId != header.CandidateUserId,
                item.Content, item.CreatedAt)).ToListAsync(ct);
        return Ok(new
        {
            conversation = new { header.Id, header.JobId, header.jobTitle, header.companyName, header.candidateName },
            items = rows.Take(PageSize).Reverse(), hasMore = rows.Count > PageSize
        });
    }

    [EnableRateLimiting("recruitment-chat-send")]
    [HttpPost("jobs/{jobId:long}/messages")]
    public async Task<IActionResult> Start(long jobId, SendMessage input, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (actor is null || actor.CompanyId is not null) return Forbid();
        if (!IsValid(input, out var content)) return InvalidMessage();
        var existing = await VisibleTo(actor).SingleOrDefaultAsync(item => item.JobId == jobId, ct);
        if (existing is not null) return await SendAsync(existing, actor, input, content, ct);

        var job = await db.Jobs.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == jobId && item.Company.Status == "ACTIVE", ct);
        if (job is null || !JobPublicationPolicy.IsAccepting(job, DateTime.UtcNow))
            return NotFound(new { message = "Tin này đã ngừng nhận tin nhắn mới." });

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO conversations ("JobId", "CandidateUserId", "CreatedAt", "UpdatedAt")
            VALUES ({jobId}, {actor.UserId}, {now}, {now})
            ON CONFLICT ("CandidateUserId", "JobId") DO NOTHING
            """, ct);
        var conversation = await VisibleTo(actor).SingleAsync(item => item.JobId == jobId, ct);
        var message = await SaveMessageAsync(conversation, actor, input, content, ct);
        if (message is null) return Conflict();
        await transaction.CommitAsync(ct);
        return Notify(conversation, message);
    }

    [EnableRateLimiting("recruitment-chat-send")]
    [HttpPost("conversations/{id:long}/messages")]
    public async Task<IActionResult> Send(long id, SendMessage input, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (actor is null) return Forbid();
        if (!IsValid(input, out var content)) return InvalidMessage();
        var conversation = await VisibleTo(actor).SingleOrDefaultAsync(item => item.Id == id, ct);
        return conversation is null ? NotFound() : await SendAsync(conversation, actor, input, content, ct);
    }

    [HttpGet("events")]
    public async Task Stream(CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (actor is null)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var audience = actor.CompanyId is long companyId
            ? RecruitmentChatEvents.Company(companyId) : RecruitmentChatEvents.Candidate(actor.UserId);
        var subscription = events.Subscribe(audience);
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeLimit.CancelAfter(TimeSpan.FromSeconds(25));
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no";
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        try
        {
            await WriteRefreshAsync(timeLimit.Token);
            await foreach (var _ in subscription.Reader.ReadAllAsync(timeLimit.Token))
                await WriteRefreshAsync(timeLimit.Token);
        }
        catch (OperationCanceledException) when (timeLimit.IsCancellationRequested) { }
        finally { events.Unsubscribe(audience, subscription); }
    }

    private async Task WriteRefreshAsync(CancellationToken ct)
    {
        await Response.WriteAsync("data: refresh\n\n", ct);
        await Response.Body.FlushAsync(ct);
    }

    private async Task<IActionResult> SendAsync(Conversation conversation, Actor actor, SendMessage input, string content, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var message = await SaveMessageAsync(conversation, actor, input, content, ct);
        if (message is null) return Conflict();
        await transaction.CommitAsync(ct);
        return Notify(conversation, message);
    }

    private async Task<MessageView?> SaveMessageAsync(Conversation conversation, Actor actor, SendMessage input, string content, CancellationToken ct)
    {
        // Updating the conversation first serializes inserts within this thread.
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE conversations SET "UpdatedAt" = GREATEST("UpdatedAt", {now}) WHERE "Id" = {conversation.Id}
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO messages ("ConversationId", "SenderUserId", "ClientMessageId", "Content", "CreatedAt")
            VALUES ({conversation.Id}, {actor.UserId}, {input.ClientMessageId}, {content}, {DateTimeOffset.UtcNow})
            ON CONFLICT ("SenderUserId", "ClientMessageId") DO NOTHING
            """, ct);
        return await db.Messages.AsNoTracking()
            .Where(item => item.SenderUserId == actor.UserId && item.ClientMessageId == input.ClientMessageId
                && item.ConversationId == conversation.Id && item.Content == content)
            .Select(item => new MessageView(item.Id, true, item.Content, item.CreatedAt)).SingleOrDefaultAsync(ct);
    }

    private IActionResult Notify(Conversation conversation, MessageView message)
    {
        events.Publish(RecruitmentChatEvents.Candidate(conversation.CandidateUserId));
        events.Publish(RecruitmentChatEvents.Company(conversation.Job.CompanyId));
        return Ok(new { conversationId = conversation.Id, message });
    }

    private IQueryable<Conversation> VisibleTo(Actor actor)
    {
        var query = db.Conversations.AsNoTracking().Include(item => item.Job)
            .Where(item => item.Job.Company.Status == "ACTIVE" && item.Candidate.Status == UserStatus.Active);
        return actor.CompanyId is long companyId
            ? query.Where(item => item.Job.CompanyId == companyId)
            : query.Where(item => item.CandidateUserId == actor.UserId);
    }

    private async Task<Actor?> GetActorAsync(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var userId))
            return null;
        if (User.FindFirstValue("account_type") == nameof(AccountType.Candidate)) return new(userId, null);
        if (User.FindFirstValue("account_type") != nameof(AccountType.Employer)) return null;
        var companyId = await db.CompanyMembers.AsNoTracking().ForEmployerProfile(userId).Take(1)
            .WithVerifiedBusiness().Select(member => (long?)member.CompanyId).SingleOrDefaultAsync(ct);
        return companyId is long id ? new(userId, id) : null;
    }

    private void PreventCaching() => Response.Headers.CacheControl = "no-store";
    private static bool IsValid(SendMessage input, out string content)
    {
        content = input.Content?.Trim() ?? "";
        return input.ClientMessageId != Guid.Empty && content.Length is > 0 and <= 2000;
    }
    private IActionResult InvalidMessage() => BadRequest(new { message = "Tin nhắn cần có từ 1 đến 2.000 ký tự." });

    public sealed record SendMessage(Guid ClientMessageId, string? Content);
    public sealed record MessageView(long Id, bool IsMine, string Content, DateTimeOffset CreatedAt);
    private sealed record Actor(Guid UserId, long? CompanyId);
}
