using CareerConnect.Application.Employer.Requests;
using CareerConnect.Application.Employer.Exceptions;
using CareerConnect.Application.Jobs.Exceptions;
using CareerConnect.Application.Jobs.Services;
using CareerConnect.Domain.Enums;
using CareerConnect.Api.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace CareerConnect.Api.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class EmployerJobController : ControllerBase
    {
        private readonly IJobService _jobService;
        private readonly ILogger<EmployerJobController> _logger;

        public EmployerJobController(IJobService jobService, ILogger<EmployerJobController> logger)
        {
            _jobService = jobService;
            _logger = logger;
        }

        [HttpGet("dashboard")]
        public async Task<IActionResult> GetDashboard()
        {
            if (!TryGetEmployerUserId(out var userId, out var accessError)) return accessError!;

            var dashboard = await _jobService.GetEmployerDashboardAsync(userId);
            return dashboard is null
                ? NotFound(new { message = "Bạn chưa có hồ sơ doanh nghiệp." })
                : Ok(dashboard);
        }

        [Authorize(Policy = EmployerVerificationPolicy.Name)]
        [HttpPost("create")]
        public async Task<IActionResult> CreateJob([FromBody] CreateJobRequestDto request)
        {
            if (!TryGetEmployerUserId(out var userId, out var accessError)) return accessError!;

            try
            {
                var resultMessage = await _jobService.CreateJobAsync(userId, request);
                return Ok(new { message = resultMessage });
            }
            catch (InvalidJobCategoryException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (InvalidJobSkillException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (JobPostCreditsExhaustedException ex)
            {
                return Conflict(new { message = ex.Message, code = "JOB_POST_CREDITS_EXHAUSTED" });
            }
            catch (JobPostingNotAllowedException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unable to create a job for user {UserId}.", userId);
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Không thể đăng tin lúc này. Vui lòng thử lại sau." });
            }
        }

        [Authorize(Policy = EmployerVerificationPolicy.Name)]
        [HttpGet("{jobId:long}/edit")]
        public async Task<IActionResult> GetJobForEdit(long jobId, CancellationToken cancellationToken)
        {
            if (!TryGetEmployerUserId(out var userId, out var accessError)) return accessError!;

            try
            {
                var job = await _jobService.GetEmployerJobForEditAsync(userId, jobId, cancellationToken);
                return job is null ? NotFound(new { message = "Không tìm thấy tin tuyển dụng." }) : Ok(job);
            }
            catch (JobPostingNotAllowedException exception)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = exception.Message });
            }
        }

        [Authorize(Policy = EmployerVerificationPolicy.Name)]
        [HttpPut("{jobId:long}")]
        public async Task<IActionResult> UpdateJob(
            long jobId,
            [FromBody] CreateJobRequestDto request,
            CancellationToken cancellationToken)
        {
            if (!TryGetEmployerUserId(out var userId, out var accessError)) return accessError!;

            try
            {
                var updated = await _jobService.UpdateJobAsync(userId, jobId, request, cancellationToken);
                return updated ? Ok(new { message = "Đã cập nhật tin tuyển dụng." }) : NotFound(new { message = "Không tìm thấy tin tuyển dụng." });
            }
            catch (InvalidJobCategoryException exception)
            {
                return BadRequest(new { message = exception.Message });
            }
            catch (InvalidJobSkillException exception)
            {
                return BadRequest(new { message = exception.Message });
            }
            catch (JobPostingNotAllowedException exception)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = exception.Message });
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Unable to update job {JobId} for user {UserId}.", jobId, userId);
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Không thể cập nhật tin lúc này. Vui lòng thử lại sau." });
            }
        }

        [Authorize(Policy = EmployerVerificationPolicy.Name)]
        [HttpPost("{jobId:long}/repost")]
        public async Task<IActionResult> RepostJob(
            long jobId,
            [FromBody] CreateJobRequestDto request,
            CancellationToken cancellationToken)
        {
            if (!TryGetEmployerUserId(out var userId, out var accessError)) return accessError!;

            try
            {
                var reposted = await _jobService.RepostJobAsync(userId, jobId, request, cancellationToken);
                return reposted
                    ? Ok(new { message = "Đã đăng lại tin tuyển dụng trong 30 ngày." })
                    : NotFound(new { message = "Không tìm thấy tin tuyển dụng." });
            }
            catch (InvalidJobCategoryException exception)
            {
                return BadRequest(new { message = exception.Message });
            }
            catch (InvalidJobSkillException exception)
            {
                return BadRequest(new { message = exception.Message });
            }
            catch (JobPublicationConflictException exception)
            {
                return Conflict(new { message = exception.Message, code = "JOB_NOT_REPOSTABLE" });
            }
            catch (JobPostCreditsExhaustedException exception)
            {
                return Conflict(new { message = exception.Message, code = "JOB_POST_CREDITS_EXHAUSTED" });
            }
            catch (JobPostingNotAllowedException exception)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = exception.Message });
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Unable to repost job {JobId} for user {UserId}.", jobId, userId);
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Không thể đăng lại tin lúc này. Vui lòng thử lại sau." });
            }
        }

        [Authorize(Policy = EmployerVerificationPolicy.Name)]
        [HttpPut("{jobId:long}/close")]
        public async Task<IActionResult> CloseJob(long jobId, CancellationToken cancellationToken)
        {
            if (!TryGetEmployerUserId(out var userId, out var accessError)) return accessError!;

            try
            {
                var closed = await _jobService.CloseJobAsync(userId, jobId, cancellationToken);
                return closed
                    ? Ok(new { message = "Đã đóng tin tuyển dụng." })
                    : NotFound(new { message = "Không tìm thấy tin tuyển dụng." });
            }
            catch (JobPostingNotAllowedException exception)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = exception.Message });
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Unable to close job {JobId} for user {UserId}.", jobId, userId);
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Không thể đóng tin lúc này. Vui lòng thử lại sau." });
            }
        }

        [Authorize(Policy = EmployerVerificationPolicy.Name)]
        [HttpPut("{jobId:long}/deadline")]
        public async Task<IActionResult> ExtendJobDeadline(
            long jobId,
            [FromBody] ExtendJobDeadlineRequestDto request,
            CancellationToken cancellationToken)
        {
            if (!TryGetEmployerUserId(out var userId, out var accessError)) return accessError!;

            try
            {
                var updated = await _jobService.ExtendJobDeadlineAsync(userId, jobId, request.ApplicationDeadline, cancellationToken);
                return updated ? Ok(new { message = "Đã gia hạn hạn nhận hồ sơ." }) : NotFound(new { message = "Không tìm thấy tin tuyển dụng." });
            }
            catch (JobPublicationConflictException exception)
            {
                return StatusCode(StatusCodes.Status410Gone, new { message = exception.Message, code = "JOB_DEADLINE_EXTENSION_REMOVED" });
            }
            catch (JobPostingNotAllowedException exception)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = exception.Message });
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Unable to extend job {JobId} deadline for user {UserId}.", jobId, userId);
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Không thể gia hạn tin lúc này. Vui lòng thử lại sau." });
            }
        }

        private bool TryGetEmployerUserId(out Guid userId, out IActionResult? accessError)
        {
            var accountType = User.FindFirst("account_type")?.Value ?? User.FindFirst("AccountType")?.Value;
            if (accountType != AccountType.Employer.ToString())
            {
                userId = Guid.Empty;
                accessError = StatusCode(403, new { message = "Chỉ tài khoản Nhà tuyển dụng mới được quản lý tin." });
                return false;
            }

            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                              ?? User.FindFirst("sub")?.Value
                              ?? User.FindFirst("id")?.Value
                              ?? User.FindFirst("UserId")?.Value;
            if (!Guid.TryParse(userIdClaim, out userId) || userId == Guid.Empty)
            {
                accessError = Unauthorized(new { message = "Không thể xác định tài khoản. Vui lòng đăng nhập lại." });
                return false;
            }

            accessError = null;
            return true;
        }
    }
}
