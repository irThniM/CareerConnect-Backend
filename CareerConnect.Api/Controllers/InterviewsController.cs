using System.Security.Claims;
using CareerConnect.Application.Interviews.Exceptions;
using CareerConnect.Application.Interviews.Requests;
using CareerConnect.Application.Interviews.Services;
using CareerConnect.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CareerConnect.Api.Controllers;

[ApiController]
[Route("api/interviews")]
[Authorize]
public sealed class InterviewsController(IInterviewResponseService interviewResponseService) : ControllerBase
{
    [HttpPut("{interviewId:long}/response")]
    public async Task<IActionResult> Respond(
        long interviewId,
        [FromBody] RespondInterviewRequestDto request,
        CancellationToken cancellationToken)
    {
        var accountType = User.FindFirstValue("account_type") ?? User.FindFirstValue("AccountType");
        if (!string.Equals(accountType, AccountType.Candidate.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new { message = "Chỉ ứng viên có thể phản hồi lịch phỏng vấn." });
        }

        var id = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (!Guid.TryParse(id, out var userId) || userId == Guid.Empty)
        {
            return Unauthorized(new { message = "Phiên đăng nhập không hợp lệ. Vui lòng đăng nhập lại." });
        }

        try
        {
            return Ok(await interviewResponseService.RespondAsync(userId, interviewId, request, cancellationToken));
        }
        catch (InterviewResponseException exception)
        {
            var error = new { message = exception.Message };
            return exception.Error switch
            {
                InterviewResponseError.NotFound => NotFound(error),
                InterviewResponseError.Conflict => Conflict(error),
                _ => BadRequest(error)
            };
        }
    }
}
