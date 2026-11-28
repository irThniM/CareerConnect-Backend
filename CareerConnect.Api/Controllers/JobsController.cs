using CareerConnect.Application.Jobs.Requests;
using CareerConnect.Application.Jobs.Responses;
using CareerConnect.Application.Jobs.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CareerConnect.Api.Controllers
{
    [Route("api/jobs")]
    [ApiController]
    [AllowAnonymous]
    public class JobsController : ControllerBase
    {
        private readonly IJobService _jobService;

        public JobsController(IJobService jobService)
        {
            _jobService = jobService;
        }

        [HttpGet("categories")]
        [ProducesResponseType(typeof(IReadOnlyList<JobCategoryDto>), StatusCodes.Status200OK)]
        public async Task<IActionResult> GetCategories()
        {
            var categories = await _jobService.GetActiveJobCategoriesAsync();
            return Ok(categories);
        }

        [HttpGet]
        public async Task<IActionResult> Search([FromQuery] JobSearchRequestDto request, CancellationToken cancellationToken)
        {
            var result = await _jobService.SearchPublicJobsAsync(request, cancellationToken);
            return Ok(result);
        }

        [HttpGet("employers")]
        public async Task<IActionResult> SearchEmployers(
            [FromQuery] string? name,
            [FromQuery] string? industry,
            [FromQuery] int page,
            CancellationToken cancellationToken,
            [FromQuery] int pageSize = 12)
        {
            if (name?.Length > 200 || industry?.Length > 200)
                return BadRequest(new { message = "Tên doanh nghiệp và ngành nghề tối đa 200 ký tự." });

            var result = await _jobService.SearchPublicEmployersAsync(name, industry, page, cancellationToken, pageSize);
            return Ok(result);
        }

        [HttpGet("{jobId:long}")]
        public async Task<IActionResult> GetDetails(long jobId, CancellationToken cancellationToken)
        {
            var job = await _jobService.GetPublicJobDetailsAsync(jobId, cancellationToken);
            return job is null ? NotFound(new { message = "Không tìm thấy tin tuyển dụng." }) : Ok(job);
        }
    }
}
