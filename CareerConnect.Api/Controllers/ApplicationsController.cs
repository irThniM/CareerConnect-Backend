using System.ComponentModel.DataAnnotations;
using CareerConnect.Application.Applications.Exceptions;
using CareerConnect.Application.Applications.Requests;
using CareerConnect.Application.Applications.Services;
using CareerConnect.Domain.Enums;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Api.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Route("api/applications")]
[Authorize]
public sealed class ApplicationsController : ControllerBase
{
    private readonly IApplicationService _applicationService;

    public ApplicationsController(IApplicationService applicationService)
    {
        _applicationService = applicationService;
    }

    [HttpPost("jobs/{jobId:long}")]
    public async Task<IActionResult> Submit(
        long jobId,
        [FromBody] SubmitApplicationRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(AccountType.Candidate, out var userId, out var accessError)) return accessError!;

        try
        {
            var applicationId = await _applicationService.SubmitAsync(userId, jobId, request, cancellationToken);
            return Ok(new { id = applicationId, message = "Ứng tuyển thành công. Bạn có thể xem phản hồi trong mục Thông báo." });
        }
        catch (ApplicationWorkflowException exception)
        {
            return ToErrorResponse(exception);
        }
    }

    [HttpGet("me")]
    public async Task<IActionResult> GetMyApplications(
        [FromQuery] long? jobId,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(AccountType.Candidate, out var userId, out var accessError)) return accessError!;

        try
        {
            return Ok(await _applicationService.GetCandidateApplicationsAsync(userId, jobId, cancellationToken));
        }
        catch (ApplicationWorkflowException exception)
        {
            return ToErrorResponse(exception);
        }
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpGet("employer")]
    public async Task<IActionResult> GetEmployerApplications(
        [FromQuery] long? jobId,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(AccountType.Employer, out var userId, out var accessError)) return accessError!;

        try
        {
            return Ok(await _applicationService.GetEmployerApplicationsAsync(userId, jobId, cancellationToken));
        }
        catch (ApplicationWorkflowException exception)
        {
            return ToErrorResponse(exception);
        }
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpPut("{applicationId:long}/status")]
    public async Task<IActionResult> ChangeStatus(
        long applicationId,
        [FromBody] ChangeApplicationStatusRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(AccountType.Employer, out var userId, out var accessError)) return accessError!;

        try
        {
            return Ok(await _applicationService.ChangeStatusAsync(userId, applicationId, request, cancellationToken));
        }
        catch (ApplicationWorkflowException exception)
        {
            return ToErrorResponse(exception);
        }
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpGet("{applicationId:long}/resume")]
    public async Task<IActionResult> DownloadApplicantResume(
        long applicationId,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(AccountType.Employer, out var userId, out var accessError)) return accessError!;

        try
        {
            var resume = await _applicationService.GetEmployerResumeAsync(userId, applicationId, cancellationToken);
            return File(resume.Content, resume.ContentType, resume.FileName);
        }
        catch (ApplicationWorkflowException exception)
        {
            return ToErrorResponse(exception);
        }
        catch (FileNotFoundException)
        {
            return NotFound(new { message = "Không tìm thấy file CV đã nộp." });
        }
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpPost("{applicationId:long}/response")]
    public async Task<IActionResult> Respond(long applicationId, ResponseInput input,
        [FromServices] AppDbContext db, CancellationToken ct)
    {
        if (!TryGetUserId(AccountType.Employer, out var employer, out var error)) return error!;
        var message = input.Message.Trim();
        if (message.Length == 0 || input.RequestId == Guid.Empty)
            return BadRequest(new { message = "Hãy nhập nội dung phản hồi." });
        var application = await db.JobApplications.AsNoTracking().Where(item => item.Id == applicationId
                && item.Job.Company.Status == "ACTIVE"
                && db.CompanyMembers.Any(member => member.CompanyId == item.Job.CompanyId
                    && member.UserId == employer && member.Status == "ACTIVE"))
            .Select(item => new { Candidate = item.CandidateProfile.UserId, item.JobId,
                item.Job.Title, item.Job.Company.CompanyName }).SingleOrDefaultAsync(ct);
        if (application is null) return NotFound(new { message = "Không tìm thấy hồ sơ được phép phản hồi." });
        var title = "Nhà tuyển dụng đã phản hồi";
        var content = $"Phản hồi từ {Notification.Label(application.CompanyName)} cho vị trí “{Notification.Label(application.Title)}”:\n\n{message}";
        var url = $"/applications?jobId={application.JobId}";
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO notifications ("UserId", "Type", "Title", "Content", "TargetUrl", "IsRead", "CreatedAt", "RequestId")
            VALUES ({application.Candidate}, 'EMPLOYER_RESPONSE', {title}, {content}, {url}, FALSE, {now}, {input.RequestId})
            ON CONFLICT ("UserId", "RequestId") DO NOTHING
            """, ct);
        return NoContent();
    }

    [Authorize(Policy = EmployerVerificationPolicy.Name)]
    [HttpPut("{applicationId:long}/labels")]
    public async Task<IActionResult> UpdateLabels(long applicationId, LabelsInput input,
        [FromServices] AppDbContext db, CancellationToken ct)
    {
        if (!TryGetUserId(AccountType.Employer, out var employer, out var error)) return error!;
        if (input.Labels.Length > 5 || input.Labels.Any(label => string.IsNullOrWhiteSpace(label) || label.Trim().Length > 32))
            return BadRequest(new { message = "Nhập tối đa 5 nhãn, mỗi nhãn không quá 32 ký tự." });

        var labels = input.Labels.Select(label => label.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var updated = await db.JobApplications.Where(item => item.Id == applicationId
                && item.Job.Company.Status == "ACTIVE"
                && db.CompanyMembers.Any(member => member.CompanyId == item.Job.CompanyId
                    && member.UserId == employer && member.Status == "ACTIVE" && member.User.Status == UserStatus.Active))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.EmployerLabels, labels), ct);
        return updated == 1 ? Ok(new { labels }) : NotFound(new { message = "Không tìm thấy hồ sơ được phép cập nhật." });
    }

    public sealed record LabelsInput([Required] string[] Labels);
    public sealed record ResponseInput([Required, StringLength(1000)] string Message, Guid RequestId);

    private bool TryGetUserId(AccountType expectedType, out Guid userId, out IActionResult? error)
    {
        userId = Guid.Empty;
        error = null;
        var accountType = User.FindFirst("account_type")?.Value ?? User.FindFirst("AccountType")?.Value;
        if (!string.Equals(accountType, expectedType.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            error = StatusCode(StatusCodes.Status403Forbidden, new { message = "Tài khoản không có quyền thực hiện thao tác này." });
            return false;
        }

        var id = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub")
            ?? User.FindFirstValue("id")
            ?? User.FindFirstValue("UserId");
        if (!Guid.TryParse(id, out userId))
        {
            error = Unauthorized(new { message = "Phiên đăng nhập không hợp lệ. Vui lòng đăng nhập lại." });
            return false;
        }

        return true;
    }

    private IActionResult ToErrorResponse(ApplicationWorkflowException exception) => exception.Error switch
    {
        ApplicationWorkflowError.CandidateProfileNotFound => NotFound(new { message = exception.Message }),
        ApplicationWorkflowError.ApplicationNotFound => NotFound(new { message = exception.Message }),
        ApplicationWorkflowError.EmployerAccessDenied => StatusCode(StatusCodes.Status403Forbidden, new { message = exception.Message }),
        ApplicationWorkflowError.AlreadyApplied => Conflict(new { message = exception.Message }),
        ApplicationWorkflowError.JobUnavailable => Conflict(new { message = exception.Message }),
        ApplicationWorkflowError.ResumeChanged => Conflict(new { message = exception.Message }),
        ApplicationWorkflowError.ResumeRequired => BadRequest(new { message = exception.Message }),
        ApplicationWorkflowError.CoverLetterTooLong => BadRequest(new { message = exception.Message }),
        ApplicationWorkflowError.InvalidStatus => BadRequest(new { message = exception.Message }),
        _ => BadRequest(new { message = "Yêu cầu chưa hợp lệ." })
    };
}
