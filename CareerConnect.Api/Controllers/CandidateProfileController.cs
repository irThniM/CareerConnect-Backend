using CareerConnect.Application.Candidates.Requests;
using CareerConnect.Application.AiMatching.Services;
using CareerConnect.Application.Candidates.Responses;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Application.Candidates.Models;
using CareerConnect.Application.Jobs.Requests;
using CareerConnect.Application.Jobs.Responses;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Ai;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CareerConnect.Api.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class CandidateProfileController : ControllerBase
    {
        private const long MaxResumeBytes = 10 * 1024 * 1024;
        private static readonly JsonSerializerOptions ResumeJsonOptions = new(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true
        };
        private readonly AppDbContext _context;
        private readonly IResumeStorageService _resumeStorage;
        private readonly IResumeProcessingService _resumeProcessing;
        private readonly IAvatarStorageService _avatarStorage;
        private readonly ITextEmbedding _textEmbedding;
        private readonly ILogger<CandidateProfileController> _logger;

        public CandidateProfileController(
            AppDbContext context,
            IResumeStorageService resumeStorage,
            IResumeProcessingService resumeProcessing,
            IAvatarStorageService avatarStorage,
            ITextEmbedding textEmbedding,
            ILogger<CandidateProfileController> logger)
        {
            _context = context;
            _resumeStorage = resumeStorage;
            _resumeProcessing = resumeProcessing;
            _avatarStorage = avatarStorage;
            _textEmbedding = textEmbedding;
            _logger = logger;
        }

        [HttpGet("me")]
        public async Task<IActionResult> GetMyProfile(CancellationToken cancellationToken)
        {
            var accessError = ValidateCandidate(out var userId);
            if (accessError is not null) return accessError;

            var profile = await _context.CandidateProfiles
                .Include(candidate => candidate.User)
                .Include(candidate => candidate.Resume)
                .Include(candidate => candidate.Skills)
                    .ThenInclude(candidateSkill => candidateSkill.Skill)
                .FirstOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);

            if (profile is null)
            {
                return NotFound(new { message = "Chưa tìm thấy hồ sơ ứng viên. Vui lòng đăng nhập lại." });
            }

            // A read never starts model/OCR processing. Pending CVs can be explicitly reprocessed.
            return Ok(ToResponse(profile));
        }

        [HttpPut("me")]
        public async Task<IActionResult> UpdateMyProfile(
            [FromBody] UpdateCandidateProfileRequestDto request,
            CancellationToken cancellationToken)
        {
            var accessError = ValidateCandidate(out var userId);
            if (accessError is not null) return accessError;

            var profile = await _context.CandidateProfiles
                .Include(candidate => candidate.User)
                .Include(candidate => candidate.Resume)
                .Include(candidate => candidate.Skills)
                    .ThenInclude(candidateSkill => candidateSkill.Skill)
                .FirstOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);

            if (profile is null)
            {
                return NotFound(new { message = "Chưa tìm thấy hồ sơ ứng viên. Vui lòng đăng nhập lại." });
            }

            var stale = ValidateExpectedProfileVersion(profile);
            if (stale is not null) return stale;

            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            if (!await TryClaimProfileAsync(profile, userId, DateTime.UtcNow, null, cancellationToken))
                return Conflict(ProfileChanged());
            profile.FullName = request.FullName.Trim();
            profile.PhoneNumber = NormalizeOptional(request.PhoneNumber);
            profile.ProfessionalTitle = NormalizeOptional(request.ProfessionalTitle);
            profile.Address = NormalizeOptional(request.Address);
            profile.Summary = NormalizeOptional(request.Summary);
            profile.IsLookingForJob = request.IsLookingForJob;
            RefreshNormalizedProfileText(
                profile,
                profile.Resume?.ExtractedText,
                ReadStructuredData(profile.Resume?.StructuredData));
            profile.User.UpdatedAt = DateTimeOffset.UtcNow;

            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return Ok(ToResponse(profile));
        }

        [HttpGet("me/recommendations")]
        public Task<IActionResult> GetMyJobRecommendations(
            [FromQuery] int limit = 5,
            [FromQuery] bool newestFirst = false,
            CancellationToken cancellationToken = default) =>
            LoadJobRecommendationsAsync(limit, newestFirst, null, cancellationToken);

        [HttpGet("me/recommendations/search")]
        [ProducesResponseType(typeof(CandidateJobMatchSearchResponseDto), StatusCodes.Status200OK)]
        public Task<IActionResult> SearchMyJobMatches(
            [FromQuery] JobSearchRequestDto filters,
            CancellationToken cancellationToken) =>
            LoadJobRecommendationsAsync(0, true, filters, cancellationToken);

        private async Task<IActionResult> LoadJobRecommendationsAsync(
            int limit,
            bool newestFirst,
            JobSearchRequestDto? filters,
            CancellationToken cancellationToken)
        {
            var accessError = ValidateCandidate(out var userId);
            if (accessError is not null) return accessError;

            var profile = await _context.CandidateProfiles
                .Include(candidate => candidate.Resume)
                .Include(candidate => candidate.Skills)
                    .ThenInclude(candidateSkill => candidateSkill.Skill)
                .FirstOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);
            if (profile is null)
            {
                if (filters is not null) return Ok(new CandidateJobMatchSearchResponseDto());
                return NotFound(new { message = "Chưa tìm thấy hồ sơ ứng viên." });
            }

            var version = _textEmbedding.Version;
            if (profile.LocalEmbeddingVersion != version)
            {
                var embeddingText = EmbeddingSourceText.Candidate(profile);
                var vector = LocalTextEmbedding.ToVector(await _textEmbedding.GetEmbeddingAsync(embeddingText, cancellationToken));
                if (!await TryStoreCandidateEmbeddingAsync(profile, vector, cancellationToken))
                    return Conflict(new { message = "Hồ sơ vừa thay đổi. Hãy tải lại để dùng thông tin mới." });
            }
            if (profile.LocalEmbedding is not { } candidateEmbedding)
            {
                if (filters is not null) return Ok(new CandidateJobMatchSearchResponseDto());
                return Ok(new CandidateJobRecommendationsResponseDto
                {
                    IsProfileReady = false,
                    Message = "Hãy thêm thông tin nghề nghiệp hoặc tải CV lên để nhận gợi ý việc làm."
                });
            }

            var now = DateTime.UtcNow;
            var region = GetCandidateRegion(profile.Address);
            var regionPattern = string.IsNullOrWhiteSpace(region) ? null : CreateIlikePattern(region);
            var jobsQuery = _context.JobProfiles
                .AsNoTracking()
                .Where(jobProfile => jobProfile.LocalEmbedding != null && jobProfile.LocalEmbeddingVersion == version)
                .Where(jobProfile => jobProfile.Job.Status == "OPEN"
                    && jobProfile.Job.Company.Status == "ACTIVE"
                    && (jobProfile.Job.ApplicationDeadline ?? jobProfile.Job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) > now);

            if (filters is not null)
            {
                var eligibleJobs = JobService.ApplySearchFilters(_context.Jobs, filters).Select(job => job.Id);
                jobsQuery = jobsQuery.Where(jobProfile => eligibleJobs.Contains(jobProfile.JobId));
            }

            if (regionPattern is not null)
            {
                jobsQuery = jobsQuery
                    .OrderByDescending(jobProfile => jobProfile.WorkMode == "REMOTE"
                        || EF.Functions.ILike(jobProfile.Location ?? string.Empty, regionPattern, "\\"))
                    .ThenByDescending(jobProfile => jobProfile.WorkMode == "REMOTE")
                    .ThenBy(jobProfile => jobProfile.LocalEmbedding!.CosineDistance(candidateEmbedding));
            }
            else
            {
                jobsQuery = jobsQuery
                    .OrderByDescending(jobProfile => jobProfile.WorkMode == "REMOTE")
                    .ThenBy(jobProfile => jobProfile.LocalEmbedding!.CosineDistance(candidateEmbedding));
            }

            var matches = await jobsQuery
                .Select(jobProfile => new
                {
                    Job = new JobListItemDto
                    {
                        Id = jobProfile.Job.Id,
                        Title = jobProfile.Job.Title,
                        Position = jobProfile.Job.Position,
                        CompanyName = jobProfile.Job.Company.CompanyName,
                        Industry = jobProfile.Job.Company.Industry,
                        CategoryName = jobProfile.Job.Category == null ? null : jobProfile.Job.Category.Name,
                        Location = jobProfile.Location,
                        SalaryMin = jobProfile.SalaryMin,
                        SalaryMax = jobProfile.SalaryMax,
                        IsSalaryNegotiable = jobProfile.IsSalaryNegotiable,
                        EmploymentType = jobProfile.EmploymentType,
                        WorkMode = jobProfile.WorkMode,
                        ExperienceRequired = jobProfile.ExperienceRequired,
                        Quantity = jobProfile.Quantity,
                        ApplicationDeadline = jobProfile.Job.ApplicationDeadline ?? jobProfile.Job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays),
                        CreatedAt = jobProfile.Job.CreatedAt,
                    },
                    RequiredSkillFacts = jobProfile.RequiredSkills
                        .Select(requiredSkill => new { requiredSkill.SkillId, requiredSkill.Skill.Name })
                        .OrderBy(skill => skill.Name)
                        .ToList(),
                    Distance = jobProfile.LocalEmbedding!.CosineDistance(candidateEmbedding),
                    SameArea = regionPattern != null
                        && EF.Functions.ILike(jobProfile.Location ?? string.Empty, regionPattern, "\\"),
                    Remote = jobProfile.WorkMode == "REMOTE",
                    JobDescription = jobProfile.JobDescription,
                    JobRequirements = jobProfile.JobRequirements
                })
                .ToListAsync(cancellationToken);

            // Reuse the same catalog-backed skill facts for the existing job DTO and its
            // explanation. This changes neither the vector query nor the ranking rules.
            foreach (var match in matches)
                match.Job.RequiredSkills = match.RequiredSkillFacts.Select(skill => skill.Name).ToList();

            var candidateDomain = InferCareerDomain(profile.ProfessionalTitle)
                ?? InferCareerDomain(string.Join(" ", profile.Skills.Select(skill => skill.Skill.Name)))
                ?? InferCareerDomain(profile.Summary)
                ?? InferCareerDomain(profile.Resume?.ExtractedText);
            var minimumSimilarityPercentage = _textEmbedding.MinimumSimilarity;
            var relevantMatches = matches
                .Select(match => new
                {
                    match.Job,
                    match.RequiredSkillFacts,
                    SimilarityPercentage = (int)Math.Round(Math.Clamp((1d - match.Distance) * 100d, 0d, 100d)),
                    match.SameArea,
                    match.Remote,
                    JobDomain = InferCareerDomain(match.Job.Title + " " + match.Job.Position)
                        ?? InferCareerDomain(match.Job.CategoryName)
                        ?? InferCareerDomain(match.Job.Industry)
                        ?? InferCareerDomain(string.Join(" ", match.Job.RequiredSkills))
                        ?? InferCareerDomain(match.JobDescription + " " + match.JobRequirements)
                })
                .Where(match => match.SimilarityPercentage >= minimumSimilarityPercentage)
                .Where(match => candidateDomain is null || match.JobDomain is null || match.JobDomain == candidateDomain)
                .ToList();

            var orderedMatches = newestFirst
                ? relevantMatches.OrderByDescending(match => match.Job.CreatedAt).ThenByDescending(match => match.Job.Id)
                : relevantMatches.OrderBy(match => match.SameArea ? 0 : match.Remote ? 1 : 2)
                    .ThenByDescending(match => match.SimilarityPercentage);

            if (filters is not null)
            {
                var page = Math.Max(1, filters.Page);
                var pageSize = Math.Clamp(filters.PageSize, 1, 50);
                var offset = (long)(page - 1) * pageSize;
                return Ok(new CandidateJobMatchSearchResponseDto
                {
                    IsProfileReady = true,
                    Results = new JobSearchResponseDto
                    {
                        Items = offset >= relevantMatches.Count
                            ? []
                            : orderedMatches.Skip((int)offset).Take(pageSize).Select(match => match.Job).ToList(),
                        Page = page,
                        PageSize = pageSize,
                        TotalCount = relevantMatches.Count,
                    },
                });
            }

            var selectedMatches = limit <= 0
                ? orderedMatches
                : orderedMatches.Take(Math.Clamp(limit, 1, 100));

            var response = new CandidateJobRecommendationsResponseDto
            {
                IsProfileReady = true,
                TotalCount = relevantMatches.Count,
                Items = selectedMatches.Select(match => new CandidateJobRecommendationDto
                {
                    Job = match.Job,
                    SimilarityPercentage = match.SimilarityPercentage,
                    SameArea = match.SameArea,
                    Remote = match.Remote,
                    MatchExplanation = MatchExplanationBuilder.Build(match.SimilarityPercentage,
                        match.RequiredSkillFacts.Select(skill => new MatchSkillEvidence(skill.SkillId, skill.Name)),
                        profile.Skills.Select(skill => skill.SkillId),
                        regionPattern is null ? null : match.SameArea, match.Remote)
                }).ToList(),
                Message = relevantMatches.Count == 0
                    ? "Chưa có tin tuyển dụng nào đạt mức độ liên quan phù hợp với hồ sơ của bạn."
                    : null
            };

            return Ok(response);
        }

        [HttpPost("me/cv")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(MaxResumeBytes + 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxResumeBytes + 1024 * 1024)]
        public async Task<IActionResult> UploadMyResume(
            IFormFile? file,
            CancellationToken cancellationToken)
        {
            var accessError = ValidateCandidate(out var userId);
            if (accessError is not null) return accessError;
            if (file is null || file.Length == 0)
            {
                return BadRequest(new { message = "Vui lòng chọn file CV cần tải lên." });
            }
            if (file.Length > MaxResumeBytes)
            {
                return BadRequest(new { message = "File CV cần có dung lượng tối đa 10 MB." });
            }

            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
            var contentType = GetContentType(extension);
            if (contentType is null)
            {
                return BadRequest(new { message = "Chỉ hỗ trợ CV định dạng PDF hoặc DOCX." });
            }

            if (!await HasExpectedSignatureAsync(file, extension, cancellationToken))
            {
                return BadRequest(new { message = "Nội dung file không khớp với định dạng đã chọn." });
            }

            var profile = await _context.CandidateProfiles
                .Include(candidate => candidate.User)
                .Include(candidate => candidate.Resume)
                .Include(candidate => candidate.Skills)
                    .ThenInclude(candidateSkill => candidateSkill.Skill)
                .FirstOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);

            if (profile is null)
            {
                return NotFound(new { message = "Chưa tìm thấy hồ sơ ứng viên. Vui lòng đăng nhập lại." });
            }

            var stale = ValidateExpectedProfileVersion(profile);
            if (stale is not null) return stale;

            var safeFileName = NormalizeFileName(file.FileName, extension);
            var previousPublicId = profile.Resume?.CloudinaryPublicId;
            var expectedResume = ResumeVersionOf(profile.Resume);
            var previousAvatarUrl = profile.AvatarUrl;
            StoredResumeAsset newAsset;
            byte[] fileBytes;

            await using (var input = file.OpenReadStream())
            using (var buffer = new MemoryStream())
            {
                await input.CopyToAsync(buffer, cancellationToken);
                fileBytes = buffer.ToArray();
            }

            ResumeProcessingResult processingResult;
            try
            {
                await using var stream = new MemoryStream(fileBytes, writable: false);
                processingResult = await _resumeProcessing.ProcessAsync(stream, extension, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "CV analysis failed before replacing candidate profile {CandidateProfileId}.", profile.Id);
                return UnprocessableEntity(new { message = GetResumeProcessingErrorMessage(exception) });
            }

            try
            {
                await using var stream = new MemoryStream(fileBytes, writable: false);
                newAsset = await _resumeStorage.UploadAsync(
                    profile.Id,
                    safeFileName,
                    extension.TrimStart('.'),
                    stream,
                    cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Failed to upload candidate CV for profile {CandidateProfileId}.", profile.Id);
                return StatusCode(StatusCodes.Status502BadGateway,
                    new { message = "Không tải được CV lên kho lưu trữ. Vui lòng thử lại." });
            }

            var warnings = processingResult.Warnings.ToList();
            StoredAvatarAsset? avatarAsset;
            try { avatarAsset = await TryUploadCvAvatarAsync(profile.Id, processingResult, warnings, cancellationToken); }
            catch
            {
                await TryDeleteAssetAsync(newAsset.PublicId, "cancelled CV avatar upload");
                throw;
            }
            processingResult = processingResult with { Warnings = warnings };
            await using var transaction = await BeginImportTransactionAsync(profile.Id, newAsset.PublicId, avatarAsset?.SecureUrl, cancellationToken);
            try
            {
                if (!await TryClaimProfileAsync(profile, userId, DateTime.UtcNow, expectedResume, cancellationToken))
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    await TryDeleteAssetAsync(newAsset.PublicId, "stale CV upload");
                    await TryDeleteAvatarAsync(profile.Id, avatarAsset?.SecureUrl);
                    return Conflict(ProfileChanged());
                }
                var now = profile.UpdatedAt;
                var resume = profile.Resume ?? new Resume { CandidateProfileId = profile.Id };
                resume.SourceType = "UPLOADED";
                resume.FileUrl = newAsset.SecureUrl;
                resume.CloudinaryPublicId = newAsset.PublicId;
                resume.OriginalFileName = safeFileName;
                resume.ContentType = contentType;
                resume.FileSizeBytes = file.Length;
                resume.CreatedAt = now;
                resume.UpdatedAt = now;
                if (profile.Resume is null)
                {
                    profile.Resume = resume;
                    _context.Resumes.Add(resume);
                }
                await ApplyResumeProcessingResultAsync(profile, resume, processingResult, isReprocessing: false, cancellationToken);
                if (avatarAsset is not null) SetImportedAvatar(profile, avatarAsset.SecureUrl);
                await _context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                await TryRollbackImportAsync(transaction);
                _logger.LogError(exception, "Failed to save CV metadata for profile {CandidateProfileId}.", profile.Id);
                await TryDeleteAssetAsync(newAsset.PublicId, "new upload rollback");
                await TryDeleteAvatarAsync(profile.Id, avatarAsset?.SecureUrl);
                if (exception is OperationCanceledException) throw;
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "CV đã tải lên nhưng chưa lưu được thông tin. Vui lòng thử lại." });
            }

            if (avatarAsset is not null) await TryDeleteAvatarAsync(profile.Id, previousAvatarUrl);

            if (!string.IsNullOrWhiteSpace(previousPublicId) && previousPublicId != newAsset.PublicId)
            {
                var isResumeAttachedToApplication = await _context.JobApplications
                    .AnyAsync(application => application.ResumeCloudinaryPublicIdSnapshot == previousPublicId, cancellationToken);
                if (!isResumeAttachedToApplication)
                {
                    await TryDeleteAssetAsync(previousPublicId, "replaced CV cleanup");
                }
            }

            return Ok(ToResponse(profile));
        }

        [HttpPost("me/cv/reprocess")]
        public async Task<IActionResult> ReprocessMyResume(CancellationToken cancellationToken)
        {
            var accessError = ValidateCandidate(out var userId);
            if (accessError is not null) return accessError;

            var profile = await _context.CandidateProfiles
                .Include(candidate => candidate.User)
                .Include(candidate => candidate.Resume)
                .Include(candidate => candidate.Skills)
                    .ThenInclude(candidateSkill => candidateSkill.Skill)
                .FirstOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);

            if (profile?.Resume is null)
            {
                return NotFound(new { message = "Hồ sơ của bạn chưa có CV để phân tích lại." });
            }

            var stale = ValidateExpectedProfileVersion(profile);
            if (stale is not null) return stale;

            var expectedResume = ResumeVersionOf(profile.Resume);
            var previousAvatarUrl = profile.AvatarUrl;
            byte[] fileBytes;
            var extension = Path.GetExtension(profile.Resume.OriginalFileName).ToLowerInvariant();
            try
            {
                fileBytes = await _resumeStorage.DownloadAsync(
                    profile.Resume.CloudinaryPublicId,
                    profile.Resume.OriginalFileName,
                    extension.TrimStart('.'),
                    cancellationToken);
            }
            catch (FileNotFoundException exception)
            {
                _logger.LogWarning(exception, "Candidate CV asset {PublicId} is missing during reprocessing.", profile.Resume.CloudinaryPublicId);
                return NotFound(new { message = "Không tìm thấy file CV trong kho lưu trữ. Hãy tải CV lên lại." });
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Failed to retrieve candidate CV {PublicId} for reprocessing.", profile.Resume.CloudinaryPublicId);
                return StatusCode(StatusCodes.Status502BadGateway,
                    new { message = "Chưa tải được CV từ kho lưu trữ để phân tích lại. Vui lòng thử lại." });
            }

            ResumeProcessingResult processingResult;
            try
            {
                await using var stream = new MemoryStream(fileBytes, writable: false);
                processingResult = await _resumeProcessing.ProcessAsync(stream, extension, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "CV reanalysis failed for candidate profile {CandidateProfileId}; keeping the previous parsed data.", profile.Id);
                return UnprocessableEntity(new { message = GetResumeProcessingErrorMessage(exception) });
            }

            var warnings = processingResult.Warnings.ToList();
            var previousImport = ReadStructuredData(profile.Resume.StructuredData);
            var mayReplaceAvatar = string.Equals(profile.AvatarUrl, previousImport.ImportedAvatarUrl, StringComparison.Ordinal);
            var avatarAsset = mayReplaceAvatar
                ? await TryUploadCvAvatarAsync(profile.Id, processingResult, warnings, cancellationToken)
                : null;
            if (!mayReplaceAvatar && processingResult.PortraitImageBytes is { Length: > 0 })
                warnings.Add("Ảnh đại diện bạn đã thay được giữ nguyên khi phân tích lại CV.");
            processingResult = processingResult with { Warnings = warnings };
            await using var transaction = await BeginImportTransactionAsync(profile.Id, null, avatarAsset?.SecureUrl, cancellationToken);
            try
            {
                if (!await TryClaimProfileAsync(profile, userId, DateTime.UtcNow, expectedResume, cancellationToken))
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    await TryDeleteAvatarAsync(profile.Id, avatarAsset?.SecureUrl);
                    return Conflict(ProfileChanged());
                }
                await ApplyResumeProcessingResultAsync(profile, profile.Resume, processingResult, isReprocessing: true, cancellationToken);
                if (avatarAsset is not null) SetImportedAvatar(profile, avatarAsset.SecureUrl);
                await _context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                await TryRollbackImportAsync(transaction);
                await TryDeleteAvatarAsync(profile.Id, avatarAsset?.SecureUrl);
                if (exception is OperationCanceledException) throw;
                _logger.LogError(exception, "Failed to save reprocessed CV for profile {ProfileId}.", profile.Id);
                return StatusCode(500, new { message = "Chưa lưu được kết quả phân tích. Hồ sơ hiện tại được giữ nguyên." });
            }
            if (avatarAsset is not null) await TryDeleteAvatarAsync(profile.Id, previousAvatarUrl);
            return Ok(ToResponse(profile));
        }

        [HttpGet("me/cv/download")]
        public async Task<IActionResult> DownloadMyResume(CancellationToken cancellationToken)
        {
            var accessError = ValidateCandidate(out var userId);
            if (accessError is not null) return accessError;

            var resume = await _context.Resumes
                .AsNoTracking()
                .FirstOrDefaultAsync(item => item.CandidateProfile.UserId == userId, cancellationToken);
            if (resume is null)
            {
                return NotFound(new { message = "Hồ sơ của bạn chưa có CV." });
            }

            try
            {
                var extension = Path.GetExtension(resume.OriginalFileName).TrimStart('.').ToLowerInvariant();
                var bytes = await _resumeStorage.DownloadAsync(
                    resume.CloudinaryPublicId,
                    resume.OriginalFileName,
                    extension,
                    cancellationToken);
                return File(bytes, resume.ContentType, resume.OriginalFileName);
            }
            catch (FileNotFoundException exception)
            {
                _logger.LogWarning(exception, "Candidate CV asset {PublicId} is missing.", resume.CloudinaryPublicId);
                return NotFound(new { message = "Không tìm thấy file CV trên kho lưu trữ." });
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Failed to download candidate CV {PublicId}.", resume.CloudinaryPublicId);
                return StatusCode(StatusCodes.Status502BadGateway,
                    new { message = "Chưa tải được CV. Vui lòng thử lại sau." });
            }
        }

        [HttpDelete("me/cv")]
        public async Task<IActionResult> DeleteMyResume(CancellationToken cancellationToken)
        {
            var accessError = ValidateCandidate(out var userId);
            if (accessError is not null) return accessError;

            var profile = await _context.CandidateProfiles
                .Include(candidate => candidate.User)
                .Include(candidate => candidate.Resume)
                .Include(candidate => candidate.Skills)
                    .ThenInclude(candidateSkill => candidateSkill.Skill)
                .FirstOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);
            if (profile is null)
            {
                return NotFound(new { message = "Chưa tìm thấy hồ sơ ứng viên." });
            }
            if (profile.Resume is null)
            {
                return NotFound(new { message = "Hồ sơ của bạn chưa có CV." });
            }

            var stale = ValidateExpectedProfileVersion(profile);
            if (stale is not null) return stale;

            var oldPublicId = profile.Resume.CloudinaryPublicId;
            var expectedResume = ResumeVersionOf(profile.Resume);
            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            if (!await TryClaimProfileAsync(profile, userId, DateTime.UtcNow, expectedResume, cancellationToken))
                return Conflict(ProfileChanged());
            var cvSuggestedSummary = ReadStructuredData(profile.Resume.StructuredData).SuggestedSummary;
            if (!string.IsNullOrWhiteSpace(profile.Summary)
                && !string.IsNullOrWhiteSpace(cvSuggestedSummary)
                && string.Equals(
                    Regex.Replace(profile.Summary, @"\s+", " ").Trim(),
                    Regex.Replace(cvSuggestedSummary, @"\s+", " ").Trim(),
                    StringComparison.Ordinal))
            {
                // Remove the summary only when it is still exactly the text that
                // this CV analysis inserted. A summary edited by the candidate stays.
                profile.Summary = null;
            }

            var cvSkills = profile.Skills.Where(skill => skill.SourceType == "CV").ToList();
            _context.CandidateSkills.RemoveRange(cvSkills);
            foreach (var skill in cvSkills) profile.Skills.Remove(skill);
            _context.Resumes.Remove(profile.Resume);
            profile.Resume = null;
            RefreshNormalizedProfileText(profile, resumeText: null);
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            var isResumeAttachedToApplication = await _context.JobApplications
                .AnyAsync(application => application.ResumeCloudinaryPublicIdSnapshot == oldPublicId, cancellationToken);
            if (!isResumeAttachedToApplication)
            {
                await TryDeleteAssetAsync(oldPublicId, "deleted CV cleanup");
            }

            return Ok(ToResponse(profile));
        }

        [HttpPut("me/cv/sections")]
        public async Task<IActionResult> UpdateMyResumeSections(
            [FromBody] UpdateCandidateResumeSectionsRequestDto request,
            CancellationToken cancellationToken)
        {
            var accessError = ValidateCandidate(out var userId);
            if (accessError is not null) return accessError;

            if (request.WorkExperiences is null || request.Projects is null || request.Education is null)
            {
                return BadRequest(new { message = "Vui lòng gửi đủ các danh sách kinh nghiệm, dự án và học vấn." });
            }

            var sectionGroups = new[] { request.WorkExperiences, request.Projects, request.Education };
            if (sectionGroups.Any(items => items.Count > 20 || items.Any(item =>
                    item is null
                    || string.IsNullOrWhiteSpace(item.Title)
                    || item.Title.Trim().Length > 180
                    || (item.Organization?.Trim().Length ?? 0) > 180
                    || (item.Period?.Trim().Length ?? 0) > 80
                    || (item.Description?.Trim().Length ?? 0) > 2400)))
            {
                return BadRequest(new { message = "Mỗi mục cần có tiêu đề hợp lệ; mỗi nhóm tối đa 20 mục." });
            }

            var profile = await _context.CandidateProfiles
                .Include(candidate => candidate.User)
                .Include(candidate => candidate.Resume)
                .Include(candidate => candidate.Skills)
                    .ThenInclude(candidateSkill => candidateSkill.Skill)
                .FirstOrDefaultAsync(candidate => candidate.UserId == userId, cancellationToken);

            if (profile is null)
            {
                return NotFound(new { message = "Chưa tìm thấy hồ sơ ứng viên." });
            }
            if (profile.Resume is null)
            {
                return BadRequest(new { message = "Hãy tải CV lên trước khi cập nhật các mục được trích xuất từ CV." });
            }

            var stale = ValidateExpectedProfileVersion(profile);
            if (stale is not null) return stale;

            var structuredData = ReadStructuredData(profile.Resume.StructuredData);
            var expectedResume = ResumeVersionOf(profile.Resume);
            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            if (!await TryClaimProfileAsync(profile, userId, DateTime.UtcNow, expectedResume, cancellationToken))
                return Conflict(ProfileChanged());
            structuredData.WorkExperiences = NormalizeSectionItems(request.WorkExperiences);
            structuredData.Projects = NormalizeSectionItems(request.Projects);
            structuredData.Education = NormalizeSectionItems(request.Education);
            structuredData.UserEditedSections = true;
            profile.Resume.StructuredData = JsonSerializer.Serialize(structuredData, ResumeJsonOptions);
            profile.Resume.UpdatedAt = DateTime.UtcNow;
            RefreshNormalizedProfileText(profile, profile.Resume.ExtractedText, structuredData);
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return Ok(ToResponse(profile));
        }

        private async Task TryDeleteAssetAsync(string publicId, string operation)
        {
            try
            {
                if (await _context.Resumes.AsNoTracking().AnyAsync(item => item.CloudinaryPublicId == publicId, CancellationToken.None)
                    || await _context.JobApplications.AsNoTracking().AnyAsync(item => item.ResumeCloudinaryPublicIdSnapshot == publicId, CancellationToken.None)) return;
                await _resumeStorage.DeleteAsync(publicId, CancellationToken.None);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Cloudinary CV cleanup failed after {Operation} for asset {PublicId}.", operation, publicId);
            }
        }

        private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginImportTransactionAsync(
            long profileId, string? newCvPublicId, string? newAvatarUrl, CancellationToken cancellationToken)
        {
            try { return await _context.Database.BeginTransactionAsync(cancellationToken); }
            catch
            {
                if (newCvPublicId is not null) await TryDeleteAssetAsync(newCvPublicId, "transaction startup failed");
                await TryDeleteAvatarAsync(profileId, newAvatarUrl);
                throw;
            }
        }

        private async Task TryRollbackImportAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
        {
            try { await transaction.RollbackAsync(CancellationToken.None); }
            catch (Exception exception) { _logger.LogWarning(exception, "Could not confirm CV import rollback; cleanup will check database references."); }
        }

        private sealed record ResumeVersion(long? Id, string? PublicId, DateTime? UpdatedAt);

        private static ResumeVersion ResumeVersionOf(Resume? resume) => new(resume?.Id, resume?.CloudinaryPublicId, resume?.UpdatedAt);

        private static object ProfileChanged() => new { message = "Hồ sơ hoặc CV vừa thay đổi. Hãy tải lại trước khi thực hiện tiếp." };

        private IActionResult? ValidateExpectedProfileVersion(CandidateProfile profile)
        {
            if (!Request.Headers.TryGetValue("X-Profile-Updated-At", out var header)) return null;
            var value = header.ToString();
            if (value.Length is 0 or > 80 || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expected))
                return BadRequest(new { message = "Phiên bản hồ sơ không hợp lệ. Hãy tải lại hồ sơ." });
            return expected.UtcDateTime == profile.UpdatedAt ? null : Conflict(ProfileChanged());
        }

        // The caller holds this transaction through SaveChanges: the guarded UPDATE locks the
        // profile row and makes every profile/CV/avatar writer reject an obsolete read.
        private async Task<bool> TryClaimProfileAsync(CandidateProfile profile, Guid userId, DateTime now,
            ResumeVersion? expectedResume, CancellationToken cancellationToken)
        {
            if (_context.Database.CurrentTransaction is null) throw new InvalidOperationException("Profile write needs a transaction.");
            var expectedUpdatedAt = profile.UpdatedAt;
            now = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
            if (now <= expectedUpdatedAt) now = expectedUpdatedAt.AddTicks(10);
            var query = _context.CandidateProfiles.Where(item => item.Id == profile.Id && item.UserId == userId && item.UpdatedAt == expectedUpdatedAt);
            if (expectedResume is { Id: null }) query = query.Where(item => item.Resume == null);
            else if (expectedResume is not null)
            {
                var resumeId = expectedResume.Id;
                var publicId = expectedResume.PublicId;
                var resumeUpdatedAt = expectedResume.UpdatedAt;
                query = query.Where(item => item.Resume != null && item.Resume.Id == resumeId
                    && item.Resume.CloudinaryPublicId == publicId && item.Resume.UpdatedAt == resumeUpdatedAt);
            }
            var claimed = await query.ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UpdatedAt, now), cancellationToken);
            if (claimed != 1) return false;
            profile.UpdatedAt = now;
            return true;
        }

        private async Task<StoredAvatarAsset?> TryUploadCvAvatarAsync(long profileId, ResumeProcessingResult result,
            List<string> warnings, CancellationToken cancellationToken)
        {
            if (result.PortraitImageBytes is not { Length: > 0 }) return null;
            try
            {
                using var stream = new MemoryStream(result.PortraitImageBytes, writable: false);
                return await _avatarStorage.UploadAsync(profileId, stream, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "CV avatar extraction/storage failed for candidate profile {ProfileId}; preserving current avatar.", profileId);
                warnings.Add("CV đã được phân tích nhưng chưa lưu được ảnh chân dung. Ảnh đại diện hiện tại được giữ nguyên.");
                return null;
            }
        }

        private async Task TryDeleteAvatarAsync(long profileId, string? avatarUrl)
        {
            if (string.IsNullOrWhiteSpace(avatarUrl)) return;
            try
            {
                if (await _context.CandidateProfiles.AsNoTracking().AnyAsync(item => item.AvatarUrl == avatarUrl, CancellationToken.None)) return;
                await _avatarStorage.DeleteOwnedAsync(profileId, avatarUrl, CancellationToken.None);
            }
            catch (Exception exception) { _logger.LogWarning(exception, "Avatar cleanup failed for profile {ProfileId}.", profileId); }
        }

        private static void SetImportedAvatar(CandidateProfile profile, string url)
        {
            profile.AvatarUrl = url;
            if (profile.Resume is null) return;
            var structured = ReadStructuredData(profile.Resume.StructuredData);
            structured.ImportedAvatarUrl = url;
            profile.Resume.StructuredData = JsonSerializer.Serialize(structured, ResumeJsonOptions);
        }

        private static string NormalizeImportKey(string? value) => Regex.Replace((value ?? string.Empty).Normalize(NormalizationForm.FormD), @"\p{Mn}", string.Empty)
            .Normalize(NormalizationForm.FormC).Trim().ToLowerInvariant();

        private static bool CanReplaceImportedValue(string? current, string? previousSuggestion) => string.IsNullOrWhiteSpace(current)
            || (!string.IsNullOrWhiteSpace(previousSuggestion) && string.Equals(current.Trim(), previousSuggestion.Trim(), StringComparison.Ordinal));

        private static string? ClipImportText(string? value, int maxLength)
        {
            var trimmed = value?.Trim();
            return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed[..Math.Min(maxLength, trimmed.Length)];
        }

        private static string? NormalizeImportedPhone(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || !Regex.IsMatch(value, @"^\+?[0-9\s().-]+$")) return null;
            var digits = Regex.Replace(value, @"[^0-9]", string.Empty);
            return digits.Length is >= 8 and <= 15 ? ClipImportText(value, 30) : null;
        }

        private static string? NormalizeImportedUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "http" && string.IsNullOrEmpty(uri.UserInfo) && uri.AbsoluteUri.Length <= 512 ? uri.AbsoluteUri : null;

        private static List<CandidateResumeSectionDto> NormalizeImportedSections(IEnumerable<ResumeSectionItem> items) => items
            .Where(item => !string.IsNullOrWhiteSpace(item.Title)).Take(20).Select(item => new CandidateResumeSectionDto
            {
                Title = ClipImportText(item.Title, 180)!, Organization = ClipImportText(item.Organization, 180),
                Period = ClipImportText(item.Period, 80), Description = ClipImportText(item.Description, 2400)
            }).ToList();

        private IActionResult? ValidateCandidate(out Guid userId)
        {
            userId = Guid.Empty;

            if (User.FindFirst("account_type")?.Value != AccountType.Candidate.ToString())
            {
                return StatusCode(StatusCodes.Status403Forbidden,
                    new { message = "Chỉ tài khoản ứng viên mới được xem hoặc cập nhật hồ sơ này." });
            }

            var userIdValue = User.FindFirstValue(ClaimTypes.NameIdentifier)
                              ?? User.FindFirstValue("sub")
                              ?? User.FindFirstValue("id")
                              ?? User.FindFirstValue("UserId");

            if (!Guid.TryParse(userIdValue, out userId))
            {
                return Unauthorized(new { message = "Không thể xác định tài khoản. Vui lòng đăng nhập lại." });
            }

            return null;
        }

        private static CandidateProfileResponseDto ToResponse(CandidateProfile profile)
        {
            var structuredData = ReadStructuredData(profile.Resume?.StructuredData);
            return new CandidateProfileResponseDto
            {
                Email = profile.User.Email,
                FullName = profile.FullName,
                AvatarUrl = profile.AvatarUrl,
                PhoneNumber = profile.PhoneNumber,
                ProfessionalTitle = profile.ProfessionalTitle,
                Address = profile.Address,
                Summary = profile.Summary,
                PortfolioUrl = profile.PortfolioUrl,
                IsLookingForJob = profile.IsLookingForJob,
                UpdatedAt = profile.UpdatedAt,
                Skills = profile.Skills
                    .Select(candidateSkill => candidateSkill.Skill.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name)
                    .ToList(),
                Resume = profile.Resume is null ? null : new CandidateResumeResponseDto
                {
                    FileName = profile.Resume.OriginalFileName,
                    FileSizeBytes = profile.Resume.FileSizeBytes,
                    ContentType = profile.Resume.ContentType,
                    ProcessingStatus = profile.Resume.ProcessingStatus,
                    ProcessingError = profile.Resume.ProcessingError,
                    UploadedAt = profile.Resume.CreatedAt,
                    DownloadUrl = "CandidateProfile/me/cv/download",
                    SuggestedFullName = structuredData.SuggestedFullName,
                    ContactEmail = structuredData.ContactEmail,
                    SuggestedSummary = structuredData.SuggestedSummary,
                    SuggestedPhoneNumber = structuredData.SuggestedPhoneNumber,
                    SuggestedLocation = structuredData.SuggestedLocation,
                    SuggestedProfessionalTitle = structuredData.SuggestedProfessionalTitle,
                    SuggestedPortfolioUrl = structuredData.SuggestedPortfolioUrl,
                    ExtractedSkills = structuredData.ExtractedSkills.Select(skill => skill.Name).ToList(),
                    Languages = structuredData.Languages,
                    Certifications = structuredData.Certifications,
                    ExtractionMethod = profile.Resume.ExtractionMethod,
                    Warnings = structuredData.Warnings,
                    WorkExperiences = structuredData.WorkExperiences,
                    Projects = structuredData.Projects,
                    Education = structuredData.Education
                }
            };
        }

        private static CandidateResumeStructuredData ReadStructuredData(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new CandidateResumeStructuredData();
            try
            {
                return JsonSerializer.Deserialize<CandidateResumeStructuredData>(json, ResumeJsonOptions)
                       ?? new CandidateResumeStructuredData();
            }
            catch (JsonException)
            {
                return new CandidateResumeStructuredData();
            }
        }

        private static string? ExtractContactEmail(string text)
        {
            var contacts = Regex.Matches(text, @"[\w.%+-]+@[\w.-]+\.[a-zA-Z]{2,}")
                .Select(match => match.Value).Where(email => email.Length <= 150)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            return contacts.Length == 1 ? contacts[0] : null;
        }

        private static List<CandidateResumeSectionDto> NormalizeSectionItems(
            IEnumerable<CandidateResumeSectionDto> items) => items
            .Select(item => new CandidateResumeSectionDto
            {
                Title = item.Title.Trim(),
                Organization = NormalizeOptional(item.Organization),
                Period = NormalizeOptional(item.Period),
                Description = NormalizeOptional(item.Description)
            })
            .ToList();

        private async Task ApplyResumeProcessingResultAsync(
            CandidateProfile profile,
            Resume resume,
            ResumeProcessingResult result,
            bool isReprocessing,
            CancellationToken cancellationToken)
        {
            var previous = ReadStructuredData(resume.StructuredData);
            var warnings = result.Warnings.Where(item => !string.IsNullOrWhiteSpace(item)).Take(20).ToList();
            resume.ProcessingStatus = "PROCESSING";
            resume.ProcessingError = null;
            var suggestedFullName = NormalizeSuggestedFullName(result.SuggestedFullName);
            if (!IsPlausibleSuggestedName(suggestedFullName))
            {
                suggestedFullName = null;
            }

            var existingSkills = await _context.Skills
                .Where(skill => skill.IsActive)
                .ToListAsync(cancellationToken);
            var skillsByName = existingSkills
                .GroupBy(skill => NormalizeImportKey(skill.Name), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

            var previousCvSkills = profile.Skills.Where(skill => skill.SourceType == "CV").ToList();
            _context.CandidateSkills.RemoveRange(previousCvSkills);
            foreach (var previousSkill in previousCvSkills) profile.Skills.Remove(previousSkill);

            var importedSkills = new List<CandidateResumeSkillDto>();
            var addedSkillIds = new HashSet<long>();
            foreach (var definition in result.Skills.Take(50))
            {
                if (!skillsByName.TryGetValue(NormalizeImportKey(definition.Name), out var skill))
                {
                    if (ResumeProcessingService.GroundedSkill(definition.Name, result.ExtractedText) is { } observed)
                        importedSkills.Add(new CandidateResumeSkillDto { Name = observed, Category = definition.Category });
                    const string note = "Các kỹ năng ngoài danh mục có trong văn bản CV được giữ riêng cho trình tạo CV.";
                    if (!warnings.Contains(note)) warnings.Add(note);
                    continue;
                }
                if (!addedSkillIds.Add(skill.Id)) continue;

                var candidateSkill = new CandidateSkill
                {
                    CandidateProfile = profile,
                    Skill = skill,
                    SourceType = "CV"
                };
                profile.Skills.Add(candidateSkill);
                _context.CandidateSkills.Add(candidateSkill);
                importedSkills.Add(new CandidateResumeSkillDto { Name = skill.Name, Category = skill.Category ?? "Kỹ năng khác" });
            }

            resume.ExtractedText = result.ExtractedText;
            resume.ExtractionMethod = result.ExtractionMethod;
            resume.StructuredData = JsonSerializer.Serialize(new CandidateResumeStructuredData
            {
                ExtractedSkills = importedSkills.DistinctBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                Languages = result.Languages.ToList(),
                Certifications = NormalizeImportedSections(result.Certifications),
                ContactEmail = ExtractContactEmail(result.ExtractedText),
                SuggestedFullName = suggestedFullName,
                SuggestedSummary = ClipImportText(result.SuggestedSummary, 700),
                SuggestedPhoneNumber = NormalizeImportedPhone(result.SuggestedPhoneNumber),
                SuggestedLocation = ClipImportText(result.SuggestedLocation, 255),
                SuggestedProfessionalTitle = ClipImportText(result.SuggestedProfessionalTitle, 180),
                SuggestedPortfolioUrl = NormalizeImportedUrl(result.SuggestedPortfolioUrl),
                Warnings = warnings.Select(item => ClipImportText(item, 500)!).Distinct().Take(25).ToList(),
                UserEditedSections = isReprocessing && previous.UserEditedSections,
                ImportedAvatarUrl = previous.ImportedAvatarUrl,
                TextLength = result.ExtractedText.Length,
                WorkExperiences = isReprocessing && previous.UserEditedSections ? previous.WorkExperiences : NormalizeImportedSections(result.WorkExperiences),
                Projects = isReprocessing && previous.UserEditedSections ? previous.Projects : NormalizeImportedSections(result.Projects),
                Education = isReprocessing && previous.UserEditedSections ? previous.Education : NormalizeImportedSections(result.Education)
            }, ResumeJsonOptions);
            resume.ProcessingStatus = "COMPLETED";
            resume.ProcessingError = null;
            resume.ProcessedAt = DateTime.UtcNow;

            if (CanReplaceImportedValue(profile.Summary, previous.SuggestedSummary) && !string.IsNullOrWhiteSpace(result.SuggestedSummary))
            {
                profile.Summary = ClipImportText(result.SuggestedSummary, 700);
            }

            if (!string.IsNullOrWhiteSpace(suggestedFullName)
                && ((!isReprocessing && string.IsNullOrWhiteSpace(previous.SuggestedFullName)) || CanReplaceImportedValue(profile.FullName, previous.SuggestedFullName)))
            {
                profile.FullName = suggestedFullName;
                profile.User.UpdatedAt = DateTimeOffset.UtcNow;
            }

            if (CanReplaceImportedValue(profile.PhoneNumber, previous.SuggestedPhoneNumber) && NormalizeImportedPhone(result.SuggestedPhoneNumber) is { } phone)
            {
                profile.PhoneNumber = phone;
            }

            if (CanReplaceImportedValue(profile.ProfessionalTitle, previous.SuggestedProfessionalTitle) && !string.IsNullOrWhiteSpace(result.SuggestedProfessionalTitle))
                profile.ProfessionalTitle = ClipImportText(result.SuggestedProfessionalTitle, 180);
            if (CanReplaceImportedValue(profile.PortfolioUrl, previous.SuggestedPortfolioUrl) && NormalizeImportedUrl(result.SuggestedPortfolioUrl) is { } portfolio)
                profile.PortfolioUrl = portfolio;

            var addressHasOcrIconNoise = !string.IsNullOrWhiteSpace(profile.Address)
                && Regex.IsMatch(profile.Address, @"^\s*['""“”‘’]?\s*\d{1,2}\s+(?=(?:phường|phuong|phương|ward)\b)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var addressIsIncomplete = !string.IsNullOrWhiteSpace(profile.Address)
                && Regex.IsMatch(profile.Address.Trim(), @"^(?:phường|phuong|phương|ward|quận|quan|huyện|huyen)\.?$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if ((CanReplaceImportedValue(profile.Address, previous.SuggestedLocation) || addressHasOcrIconNoise || addressIsIncomplete)
                && !string.IsNullOrWhiteSpace(result.SuggestedLocation))
            {
                profile.Address = ClipImportText(result.SuggestedLocation, 255);
            }

            resume.UpdatedAt = DateTime.UtcNow;
            RefreshNormalizedProfileText(profile, resume.ExtractedText, ReadStructuredData(resume.StructuredData));
        }

        private static string GetResumeProcessingErrorMessage(Exception exception) => exception switch
        {
            NotSupportedException => exception.Message,
            InvalidDataException => exception.Message,
            InvalidOperationException => "Chưa đọc được CV. Hãy thử PDF có thể sao chép văn bản hoặc DOCX.",
            _ => "Không phân tích được nội dung CV. Hãy thử file PDF hoặc DOCX có thể chọn và sao chép văn bản."
        };

        private async Task<bool> TryStoreCandidateEmbeddingAsync(CandidateProfile profile, Vector? embedding,
            CancellationToken cancellationToken)
        {
            var version = _textEmbedding.Version;
            var changed = await _context.CandidateProfiles
                .Where(item => item.Id == profile.Id && item.UserId == profile.UserId
                    && item.UpdatedAt == profile.UpdatedAt && item.NormalizedText == profile.NormalizedText)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.LocalEmbedding, embedding)
                    .SetProperty(item => item.LocalEmbeddingVersion, version), cancellationToken);
            if (changed != 1) return false;
            profile.LocalEmbedding = embedding;
            profile.LocalEmbeddingVersion = version;
            return true;
        }

        private static string? GetCandidateRegion(string? address)
        {
            if (string.IsNullOrWhiteSpace(address)) return null;
            var parts = address.Split([',', ';', '|'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 0 ? null : parts[^1];
        }

        private static string? InferCareerDomain(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var normalized = NormalizeCareerDomainText(value);
            var domains = new (string Name, string[] Terms)[]
            {
                ("accounting-finance", ["ke toan", "accounting", "accountant", "kiem toan", "auditor", "audit", "tai chinh", "finance", "financial", "payroll", "thue", "tax", "ngan hang"]),
                ("information-technology", ["cong nghe thong tin", "lap trinh", "programming", "programmer", "developer", "software", "backend", "frontend", "full stack", "devops", "quality assurance", "tester", "kiem thu", "data engineer", "data scientist", "machine learning", "artificial intelligence", ".net", "c#", "api", "qa", "it"]),
                ("sales", ["ban hang", "sales", "kinh doanh", "business development", "account executive", "tu van ban hang"]),
                ("marketing-communications", ["marketing", "seo", "content marketing", "truyen thong", "quang cao", "public relations", "branding"]),
                ("human-resources", ["nhan su", "human resources", "recruiter", "recruitment", "tuyen dung", "hr"]),
                ("design", ["graphic design", "ui ux", "ui/ux", "product design", "thiet ke do hoa", "thiet ke giao dien"]),
                ("healthcare", ["y te", "healthcare", "nurse", "doctor", "duoc si", "bac si", "dieu duong"]),
                ("education", ["giao duc", "education", "teacher", "lecturer", "giao vien", "giang vien",
                    "giang day", "tuyen sinh", "tu van khoa hoc", "thiet ke hoc lieu", "dieu phoi dao tao"]),
                ("construction", ["xay dung", "construction", "kien truc", "architect", "civil engineering", "co khi"]),
                ("legal", ["phap ly", "legal", "lawyer", "luat su", "compliance"]),
                ("logistics", ["logistics", "supply chain", "chuoi cung ung", "van tai", "warehouse", "kho van"]),
                ("customer-service", ["cham soc khach hang", "customer service", "customer support", "hotline"]),
                ("administration", ["hanh chinh", "administrative", "office assistant", "van thu"]),
                ("hospitality", ["du lich", "tourism", "hospitality", "hotel", "nha hang", "khach san"])
            };

            foreach (var domain in domains)
            {
                if (domain.Terms.Any(term => MatchesCareerTerm(normalized, term))) return domain.Name;
            }

            return null;
        }

        private static string NormalizeCareerDomainText(string value)
        {
            var decomposed = value.Normalize(NormalizationForm.FormD);
            var builder = new StringBuilder(decomposed.Length);
            foreach (var character in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                {
                    builder.Append(character);
                }
            }

            return Regex.Replace(builder.ToString()
                    .Replace('đ', 'd')
                    .Replace('Đ', 'D')
                    .ToLowerInvariant(),
                @"[^\p{L}\p{N}+#.]+", " ").Trim();
        }

        private static bool MatchesCareerTerm(string text, string term)
        {
            var normalizedTerm = NormalizeCareerDomainText(term);
            if (normalizedTerm.Contains(' ')) return text.Contains(normalizedTerm, StringComparison.Ordinal);
            return Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(normalizedTerm)}(?![\p{{L}}\p{{N}}])",
                RegexOptions.CultureInvariant);
        }

        private static string CreateIlikePattern(string value) =>
            $"%{value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";

        private static string BuildNormalizedProfileText(
            CandidateProfile profile,
            string? resumeText,
            CandidateResumeStructuredData? structuredData = null)
        {
            var structuredText = structuredData is null
                ? null
                : string.Join(" ", structuredData.WorkExperiences
                    .Concat(structuredData.Projects)
                    .Concat(structuredData.Education)
                    .SelectMany(section => new[] { section.Title, section.Organization, section.Period, section.Description })
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
            var skillText = string.Join(" ", profile.Skills
                .Select(candidateSkill => candidateSkill.Skill.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase));

            return string.Join(" ", new[]
            {
                profile.ProfessionalTitle,
                profile.Address,
                profile.Summary,
                skillText,
                resumeText,
                structuredText
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
        }

        private static void RefreshNormalizedProfileText(
            CandidateProfile profile,
            string? resumeText,
            CandidateResumeStructuredData? structuredData = null)
        {
            var encoder = LocalTextEmbedding.Instance;
            var normalizedText = BuildNormalizedProfileText(profile, resumeText, structuredData);
            if (profile.LocalEmbeddingVersion == encoder.Version
                && string.Equals(profile.NormalizedText, normalizedText, StringComparison.Ordinal))
                return;

            profile.NormalizedText = normalizedText;
            profile.LocalEmbedding = LocalTextEmbedding.ToVector(encoder.Encode(EmbeddingSourceText.Candidate(profile, resumeText, structuredData)));
            profile.LocalEmbeddingVersion = encoder.Version;
        }

        private static CandidateResumeSectionDto ToSectionDto(ResumeSectionItem item) => new()
        {
            Title = item.Title,
            Organization = item.Organization,
            Period = item.Period,
            Description = item.Description
        };

        private static string? GetContentType(string extension) => extension switch
        {
            ".pdf" => "application/pdf",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            _ => null
        };

        private static string NormalizeFileName(string fileName, string extension)
        {
            var safeName = Path.GetFileName(fileName.Replace('\\', '/')).Trim();
            if (string.IsNullOrWhiteSpace(safeName)) safeName = $"CV{extension}";
            if (safeName.Length <= 255) return safeName;

            var stem = Path.GetFileNameWithoutExtension(safeName);
            var maxStemLength = 255 - extension.Length;
            return $"{stem[..Math.Min(stem.Length, maxStemLength)]}{extension}";
        }

        private static async Task<bool> HasExpectedSignatureAsync(
            IFormFile file,
            string extension,
            CancellationToken cancellationToken)
        {
            var header = new byte[8];
            await using var stream = file.OpenReadStream();
            var read = await stream.ReadAsync(header.AsMemory(), cancellationToken);

            return extension switch
            {
                ".pdf" => read >= 5 && Encoding.ASCII.GetString(header, 0, 5) == "%PDF-",
                ".docx" => read >= 4 && header[0] == 0x50 && header[1] == 0x4B && header[2] == 0x03 && header[3] == 0x04,
                _ => false
            };
        }

        private static string? NormalizeOptional(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static string? NormalizeSuggestedFullName(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;

            var normalized = Regex.Replace(value, @"\s+", " ").Trim();
            var vietnameseCulture = CultureInfo.GetCultureInfo("vi-VN");
            return vietnameseCulture.TextInfo.ToTitleCase(normalized.ToLower(vietnameseCulture));
        }

        private static bool IsPlausibleSuggestedName(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length is < 2 or > 5 || value.Any(char.IsDigit)) return false;

            var normalized = Regex.Replace(value.Normalize(NormalizationForm.FormD), @"\p{Mn}", string.Empty)
                .Normalize(NormalizationForm.FormC)
                .ToLowerInvariant();
            string[] nonNamePhrases =
            [
                "hien tai", "hien nay", "currently", "present", "now", "today", "dang lam",
                "hoan thanh", "tot nghiep", "ho chi minh", "ha noi", "da nang", "phuong", "quan", "huyen",
                "backend", "frontend", "developer", "engineer", "designer", "student", "intern", "resume", "candidate"
            ];
            return !nonNamePhrases.Any(phrase => normalized.Contains(phrase, StringComparison.Ordinal));
        }

        private static string? ExtractNameFromResumeFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null;

            var stem = Path.GetFileNameWithoutExtension(fileName)
                .Replace('_', ' ')
                .Replace('-', ' ')
                .Trim();
            stem = Regex.Replace(stem, @"^(?:cv|resume|ho so|so yeu ly lich)\s*", string.Empty,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var candidate = NormalizeSuggestedFullName(stem);
            return IsPlausibleSuggestedName(candidate) ? candidate : null;
        }
    }
}
