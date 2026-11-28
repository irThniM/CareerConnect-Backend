using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.RegularExpressions;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Api.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Route("api/feed")]
public sealed class FeedController(AppDbContext db) : ControllerBase
{
    private const string Published = "PUBLISHED";
    private static readonly Regex TagPattern = new(@"^[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N}_-]{0,29}$", RegexOptions.CultureInvariant);
    private Guid? Viewer => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var id) ? id : null;
    private string? Role => User.FindFirstValue("account_type");
    private Guid? Member => Role is "Candidate" or "Employer" ? Viewer : null;
    private IQueryable<Post> VisiblePosts => db.Posts.Where(post => post.Status == Published);

    [HttpGet("posts")]
    public async Task<IActionResult> List(string? q, string? tag, bool saved = false, long? before = null, CancellationToken ct = default)
    {
        var viewer = Viewer;
        if (saved && Member is null) return Unauthorized();
        var query = VisiblePosts.AsNoTracking();
        if (before is > 0) query = query.Where(post => post.Id < before);
        if (saved) query = query.Where(post => post.Interactions.Any(item => item.UserId == viewer && item.Kind == "SAVE"));
        q = q?.Trim();
        if (!string.IsNullOrEmpty(q))
        {
            if (q.Length > 120) return BadRequest(new { message = "Từ khóa tối đa 120 ký tự." });
            var pattern = "%" + q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(post => EF.Functions.ILike(post.Title ?? "", pattern, "\\")
                || EF.Functions.ILike(post.Content, pattern, "\\"));
        }
        if (!string.IsNullOrWhiteSpace(tag))
        {
            var normalized = NormalizeTag(tag);
            if (!TagPattern.IsMatch(normalized)) return BadRequest(new { message = "Tag không hợp lệ." });
            query = query.Where(post => post.Tags.Contains(normalized));
        }
        var rows = await query.OrderByDescending(post => post.Id).Take(21).Select(post => new
        {
            post.Id, post.Title, post.Content, post.Tags, post.CreatedAt,
            authorName = post.Author.CandidateProfile != null ? post.Author.CandidateProfile.FullName
                : post.Author.CompanyMembers.OrderBy(member => member.Id).Select(member => member.FullName).FirstOrDefault() ?? "Thành viên CareerConnect",
            mine = post.AuthorUserId == viewer,
            likes = post.Interactions.Count(item => item.Kind == "LIKE"),
            liked = post.Interactions.Any(item => item.Kind == "LIKE" && item.UserId == viewer),
            saved = post.Interactions.Any(item => item.Kind == "SAVE" && item.UserId == viewer),
            commentCount = post.Comments.Count(comment => comment.Status == Published),
        }).ToListAsync(ct);
        return Ok(new { items = rows.Take(20), next = rows.Count > 20 ? rows[19].Id : (long?)null });
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpPost("posts")]
    public async Task<IActionResult> Create(PostInput input, CancellationToken ct)
    {
        if (Member is not Guid author) return Forbid();
        if (!ReadPost(input, out var title, out var content, out var tags)) return InvalidPost();
        var post = new Post { AuthorUserId = author, Title = title, Content = content, Tags = tags };
        db.Posts.Add(post);
        await db.SaveChangesAsync(ct);
        return Ok(new { post.Id });
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpPut("posts/{id:long}")]
    public async Task<IActionResult> Edit(long id, PostInput input, CancellationToken ct)
    {
        if (Member is not Guid author) return Forbid();
        if (!ReadPost(input, out var title, out var content, out var tags)) return InvalidPost();
        var changed = await VisiblePosts.Where(post => post.Id == id && post.AuthorUserId == author)
            .ExecuteUpdateAsync(update => update.SetProperty(post => post.Title, title)
                .SetProperty(post => post.Content, content).SetProperty(post => post.Tags, tags)
                .SetProperty(post => post.UpdatedAt, DateTimeOffset.UtcNow), ct);
        return changed == 1 ? NoContent() : NotFound();
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpDelete("posts/{id:long}")]
    public async Task<IActionResult> Remove(long id, CancellationToken ct)
    {
        if (Viewer is not Guid user || (Role != "Admin" && Member is null)) return Forbid();
        var admin = Role == "Admin";
        var status = admin ? "HIDDEN" : "DELETED";
        var changed = await VisiblePosts.Where(post => post.Id == id && (admin || post.AuthorUserId == user))
            .ExecuteUpdateAsync(update => update.SetProperty(post => post.Status, status).SetProperty(post => post.UpdatedAt, DateTimeOffset.UtcNow), ct);
        return changed == 1 ? NoContent() : NotFound();
    }

    [HttpGet("posts/{id:long}/comments")]
    public async Task<IActionResult> Comments(long id, long? before, CancellationToken ct)
    {
        if (!await VisiblePosts.AnyAsync(post => post.Id == id, ct)) return NotFound();
        var viewer = Viewer;
        var comments = await db.Comments.AsNoTracking().Where(item => item.PostId == id && item.Status == Published
                && item.Post.Status == Published && (before == null || item.Id < before))
            .OrderByDescending(item => item.Id).Take(21).Select(item => new
            {
                item.Id, item.Content, item.CreatedAt, mine = item.UserId == viewer,
                authorName = item.User.CandidateProfile != null ? item.User.CandidateProfile.FullName
                    : item.User.CompanyMembers.OrderBy(member => member.Id).Select(member => member.FullName).FirstOrDefault() ?? "Thành viên CareerConnect",
            }).ToListAsync(ct);
        return Ok(new { items = comments.Take(20), next = comments.Count > 20 ? comments[19].Id : (long?)null });
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpPost("posts/{id:long}/comments")]
    public async Task<IActionResult> Comment(long id, CommentInput input, CancellationToken ct)
    {
        if (Member is not Guid user) return Forbid();
        var content = input.Content.Trim();
        if (content.Length == 0) return BadRequest(new { message = "Nhập nội dung bình luận." });
        if (!await VisiblePosts.AnyAsync(post => post.Id == id, ct)) return NotFound();
        var comment = new Comment { PostId = id, UserId = user, Content = content };
        db.Comments.Add(comment);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpDelete("posts/{id:long}/comments/{commentId:long}")]
    public async Task<IActionResult> RemoveComment(long id, long commentId, CancellationToken ct)
    {
        if (Viewer is not Guid user || (Role != "Admin" && Member is null)) return Forbid();
        var admin = Role == "Admin";
        var status = admin ? "HIDDEN" : "DELETED";
        var changed = await db.Comments.Where(item => item.Id == commentId && item.PostId == id && item.Status == Published
                && item.Post.Status == Published && (admin || item.UserId == user))
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Status, status)
                .SetProperty(item => item.UpdatedAt, DateTimeOffset.UtcNow), ct);
        return changed == 1 ? NoContent() : NotFound();
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpPut("posts/{id:long}/interactions/{kind}")]
    public async Task<IActionResult> Interaction(long id, string kind, InteractionInput input, CancellationToken ct)
    {
        if (Member is not Guid user) return Forbid();
        kind = kind.ToUpperInvariant();
        if (kind is not ("LIKE" or "SAVE")) return NotFound();
        if (!await VisiblePosts.AnyAsync(post => post.Id == id, ct)) return NotFound();
        if (input.Enabled == true)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO feed_post_interactions ("PostId", "UserId", "Kind")
                SELECT "Id", {user}, {kind} FROM feed_posts WHERE "Id" = {id} AND "Status" = {Published}
                ON CONFLICT ("PostId", "UserId", "Kind") DO NOTHING
                """, ct);
        }
        else
        {
            await db.PostInteractions.Where(item => item.PostId == id && item.UserId == user && item.Kind == kind).ExecuteDeleteAsync(ct);
        }
        return NoContent();
    }

    private static string NormalizeTag(string tag) => tag.Trim().TrimStart('#').Normalize().ToLowerInvariant();

    private static bool ReadPost(PostInput input, out string title, out string content, out string[] tags)
    {
        title = input.Title.Trim();
        content = input.Content.Trim();
        tags = (input.Tags ?? []).Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(NormalizeTag).Distinct().ToArray();
        return title.Length > 0 && content.Length > 0 && tags.Length <= 5 && tags.All(TagPattern.IsMatch);
    }

    private BadRequestObjectResult InvalidPost() => BadRequest(new { message = "Nhập tiêu đề, nội dung và tối đa 5 tag. Mỗi tag tối đa 30 ký tự, dùng chữ, số, dấu gạch dưới hoặc gạch nối." });

    public sealed record PostInput([Required, StringLength(150)] string Title, [Required, StringLength(5000)] string Content,
        [MaxLength(5)] string[]? Tags);
    public sealed record CommentInput([Required, StringLength(1000)] string Content);
    public sealed record InteractionInput([Required] bool? Enabled);
}
