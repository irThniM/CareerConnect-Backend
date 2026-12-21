using CareerConnect.Domain.Entities;
using CareerConnect.Application.Employer.Exceptions;
using CareerConnect.Domain.Common;
using Microsoft.EntityFrameworkCore;
using CareerConnect.Application.Employer.Requests;
using CareerConnect.Application.Employer.Responses;
using CareerConnect.Application.Jobs.Requests;
using CareerConnect.Application.Jobs.Responses;
using CareerConnect.Application.Jobs.Services;
using CareerConnect.Application.Jobs.Exceptions;
using CareerConnect.Infrastructure.Ai; // Nạp namespace AI
using Pgvector; // Nạp kiểu Vector

namespace CareerConnect.Infrastructure.Persistence
{
    public class JobService : IJobService
    {
        private readonly AppDbContext _context;
        private readonly ITextEmbedding _textEmbedding;

        public JobService(AppDbContext context, ITextEmbedding textEmbedding)
        {
            _context = context;
            _textEmbedding = textEmbedding;
        }

        public async Task<string> CreateJobAsync(Guid userId, CreateJobRequestDto request)
        {
            if (!request.CategoryId.HasValue)
            {
                throw new InvalidJobCategoryException("Vui lòng chọn một danh mục tuyển dụng đang hoạt động.");
            }

            var categoryId = request.CategoryId.Value;
            var hasActiveCategory = await _context.JobCategories
                .AnyAsync(category => category.Id == categoryId && category.IsActive);
            if (!hasActiveCategory)
            {
                throw new InvalidJobCategoryException("Vui lòng chọn một danh mục tuyển dụng đang hoạt động.");
            }

            var member = await _context.CompanyMembers
                .Include(m => m.CompanyProfile)
                .ForEmployerProfile(userId)
                .FirstOrDefaultAsync();

            if (member == null) throw new JobPostingNotAllowedException("Tài khoản này chưa được liên kết với doanh nghiệp.");
            if (member.CompanyProfile.Status != "ACTIVE") throw new JobPostingNotAllowedException("Công ty cần xác minh KYB trước khi đăng tin.");
            if (member.Status != "ACTIVE") throw new JobPostingNotAllowedException("Tài khoản thành viên doanh nghiệp chưa được kích hoạt.");

            var skillIds = await ValidateRequiredSkillsAsync(request.RequiredSkillIds);

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var now = DateTime.UtcNow;
                await ReservePublicationQuotaAsync(member.CompanyId, now, CancellationToken.None);

                var newJob = new Job
                {
                    CompanyId = member.CompanyId,
                    CreatedByMemberId = member.Id,
                    CategoryId = request.CategoryId,
                    Title = request.Title,
                    Position = request.Position,
                    // Chỉ thành viên của công ty ACTIVE mới tạo được tin, vì vậy tin được mở tuyển ngay.
                    Status = "OPEN",
                    ApplicationDeadline = now.AddDays(JobPublicationPolicy.PublicationDays),
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _context.Jobs.Add(newJob);
                await _context.SaveChangesAsync();

                var newProfile = new JobProfile
                {
                    JobId = newJob.Id,
                    EmploymentType = request.EmploymentType,
                    WorkMode = request.WorkMode,
                    Quantity = request.Quantity,
                    SalaryMin = request.SalaryMin,
                    SalaryMax = request.SalaryMax,
                    IsSalaryNegotiable = request.IsSalaryNegotiable,
                    ExperienceRequired = request.ExperienceRequired,
                    EducationRequired = request.EducationRequired,
                    Location = request.Location,
                    JobDescription = request.JobDescription,
                    JobRequirements = request.JobRequirements,
                    JobBenefits = request.JobBenefits
                };
                _context.JobProfiles.Add(newProfile);
                await _context.SaveChangesAsync();

                if (skillIds.Count > 0)
                {
                    var skills = skillIds.Select(skillId => new JobRequiredSkill
                    {
                        JobProfileId = newProfile.Id,
                        SkillId = skillId
                    });
                    _context.JobRequiredSkills.AddRange(skills);
                    await _context.SaveChangesAsync();
                }

                var textToEmbed = await BuildJobEmbeddingInputAsync(request);
                newProfile.NormalizedText = textToEmbed;
                newProfile.LocalEmbedding = LocalTextEmbedding.ToVector(await _textEmbedding.GetEmbeddingAsync(textToEmbed));
                newProfile.LocalEmbeddingVersion = _textEmbedding.Version;

                _context.JobProfiles.Update(newProfile);
                await _context.SaveChangesAsync();

                await transaction.CommitAsync();

                return "Đăng tin thành công!";
            }
            catch (JobPostCreditsExhaustedException)
            {
                await transaction.RollbackAsync();
                throw;
            }
            catch (JobPostingNotAllowedException)
            {
                await transaction.RollbackAsync();
                throw;
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }

        public async Task<CreateJobRequestDto?> GetEmployerJobForEditAsync(
            Guid userId,
            long jobId,
            CancellationToken cancellationToken = default)
        {
            var job = await _context.Jobs
                .AsNoTracking()
                .Include(item => item.JobProfile)
                    .ThenInclude(profile => profile.RequiredSkills)
                .FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);

            if (job is null) return null;
            await EnsureEmployerOwnsJobAsync(userId, job.CompanyId, cancellationToken);

            var profile = job.JobProfile;
            return new CreateJobRequestDto
            {
                Title = job.Title,
                Position = job.Position,
                CategoryId = job.CategoryId,
                ApplicationDeadline = JobPublicationPolicy.ExpiresAt(job),
                PublicationStatus = JobPublicationPolicy.EffectiveStatus(job, DateTime.UtcNow),
                EmploymentType = profile.EmploymentType,
                WorkMode = profile.WorkMode,
                Quantity = profile.Quantity,
                SalaryMin = profile.SalaryMin,
                SalaryMax = profile.SalaryMax,
                IsSalaryNegotiable = profile.IsSalaryNegotiable,
                ExperienceRequired = profile.ExperienceRequired,
                EducationRequired = profile.EducationRequired,
                Location = profile.Location,
                JobDescription = profile.JobDescription,
                JobRequirements = profile.JobRequirements,
                JobBenefits = profile.JobBenefits,
                RequiredSkillIds = profile.RequiredSkills.Select(skill => skill.SkillId).ToList()
            };
        }

        public async Task<bool> UpdateJobAsync(
            Guid userId,
            long jobId,
            CreateJobRequestDto request,
            CancellationToken cancellationToken = default)
        {
            var job = await LoadEmployerJobAsync(jobId, cancellationToken);
            if (job is null) return false;
            await EnsureEmployerOwnsJobAsync(userId, job.CompanyId, cancellationToken);
            await ValidateCategoryAsync(request, cancellationToken);
            var skillIds = await ValidateRequiredSkillsAsync(request.RequiredSkillIds, cancellationToken);

            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                // Editing content never renews a publication or changes its status/deadline.
                await ApplyJobContentAsync(job, request, skillIds, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return true;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                _context.ChangeTracker.Clear();
                throw;
            }
        }

        public async Task<bool> RepostJobAsync(
            Guid userId,
            long jobId,
            CreateJobRequestDto request,
            CancellationToken cancellationToken = default)
        {
            var job = await LoadEmployerJobAsync(jobId, cancellationToken);
            if (job is null) return false;
            await EnsureEmployerCanPublishAsync(userId, job.CompanyId, cancellationToken);
            await ValidateCategoryAsync(request, cancellationToken);
            var skillIds = await ValidateRequiredSkillsAsync(request.RequiredSkillIds, cancellationToken);
            var now = DateTime.UtcNow;
            var deadline = now.AddDays(JobPublicationPolicy.PublicationDays);

            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                // This guarded UPDATE also locks the existing job until commit. A concurrent
                // repost rechecks this predicate after the first commits and cannot spend twice.
                var claimed = await _context.Jobs
                    .Where(item => item.Id == jobId && item.CompanyId == job.CompanyId
                        && item.Company.Status == "ACTIVE"
                        && _context.CompanyMembers.Any(member => member.UserId == userId
                            && member.CompanyId == item.CompanyId && member.Status == "ACTIVE")
                        && (item.Status == "CLOSED" || item.Status == "EXPIRED"
                            || (item.Status == "OPEN"
                                && (item.ApplicationDeadline ?? item.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) <= now)))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(item => item.Status, "OPEN")
                        .SetProperty(item => item.ApplicationDeadline, deadline)
                        .SetProperty(item => item.UpdatedAt, now), cancellationToken);
                if (claimed == 0)
                {
                    await EnsureEmployerCanPublishAsync(userId, job.CompanyId, cancellationToken);
                    throw new JobPublicationConflictException("Chỉ có thể đăng lại tin đã hết hạn hoặc đã đóng.");
                }

                await ReservePublicationQuotaAsync(job.CompanyId, now, cancellationToken);
                job.Status = "OPEN";
                job.ApplicationDeadline = deadline;
                await ApplyJobContentAsync(job, request, skillIds, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return true;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                _context.ChangeTracker.Clear();
                throw;
            }
        }

        public async Task<bool> CloseJobAsync(
            Guid userId,
            long jobId,
            CancellationToken cancellationToken = default)
        {
            var companyId = await _context.Jobs.AsNoTracking()
                .Where(item => item.Id == jobId)
                .Select(item => (long?)item.CompanyId)
                .SingleOrDefaultAsync(cancellationToken);
            if (!companyId.HasValue) return false;
            await EnsureEmployerOwnsJobAsync(userId, companyId.Value, cancellationToken);

            await _context.Jobs.Where(item => item.Id == jobId && item.Status != "CLOSED")
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, "CLOSED")
                    .SetProperty(item => item.UpdatedAt, DateTime.UtcNow), cancellationToken);
            return true;
        }

        public async Task<bool> ExtendJobDeadlineAsync(
            Guid userId,
            long jobId,
            DateTime applicationDeadline,
            CancellationToken cancellationToken = default)
        {
            var job = await _context.Jobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);
            if (job is null) return false;
            await EnsureEmployerOwnsJobAsync(userId, job.CompanyId, cancellationToken);
            throw new JobPublicationConflictException("Tin tuyển dụng có thời hạn 30 ngày. Vui lòng dùng Đăng lại sau khi tin hết hạn hoặc đã đóng.");
        }

        private Task<Job?> LoadEmployerJobAsync(long jobId, CancellationToken cancellationToken) =>
            _context.Jobs.Include(item => item.JobProfile)
                .ThenInclude(profile => profile.RequiredSkills)
                .FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);

        private async Task ValidateCategoryAsync(CreateJobRequestDto request, CancellationToken cancellationToken)
        {
            if (!request.CategoryId.HasValue || !await _context.JobCategories.AnyAsync(
                    category => category.Id == request.CategoryId.Value && category.IsActive, cancellationToken))
                throw new InvalidJobCategoryException("Vui lòng chọn một danh mục tuyển dụng đang hoạt động.");
        }

        private async Task EnsureEmployerCanPublishAsync(Guid userId, long companyId, CancellationToken cancellationToken)
        {
            await EnsureEmployerOwnsJobAsync(userId, companyId, cancellationToken);
            if (!await _context.CompanyProfiles.AnyAsync(company => company.Id == companyId && company.Status == "ACTIVE", cancellationToken))
                throw new JobPostingNotAllowedException("Công ty cần xác minh KYB trước khi đăng tin.");
        }

        private async Task ReservePublicationQuotaAsync(long companyId, DateTime now, CancellationToken cancellationToken)
        {
            if (await ReserveActiveSubscriptionQuotaAsync(companyId, now, cancellationToken)) return;
            var reserved = await _context.CompanyProfiles
                .Where(company => company.Id == companyId && company.Status == "ACTIVE" && company.JobPostCreditsRemaining > 0)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(company => company.JobPostCreditsRemaining, company => company.JobPostCreditsRemaining - 1)
                    .SetProperty(company => company.UpdatedAt, now), cancellationToken);
            if (reserved > 0) return;
            if (!await _context.CompanyProfiles.AsNoTracking()
                    .AnyAsync(company => company.Id == companyId && company.Status == "ACTIVE", cancellationToken))
                throw new JobPostingNotAllowedException("Công ty cần xác minh KYB trước khi đăng tin.");
            throw new JobPostCreditsExhaustedException("Công ty đã hết lượt đăng tin hiện có.");
        }

        private async Task ApplyJobContentAsync(Job job, CreateJobRequestDto request, List<long> skillIds, CancellationToken cancellationToken)
        {
            var profile = job.JobProfile;
            var updatedEmbeddingInput = await BuildJobEmbeddingInputAsync(request);
            // Only regenerate the embedding when its source content changes.
            if (profile.LocalEmbeddingVersion != _textEmbedding.Version || !string.Equals(profile.NormalizedText, updatedEmbeddingInput, StringComparison.Ordinal))
            {
                var vector = await _textEmbedding.GetEmbeddingAsync(updatedEmbeddingInput, cancellationToken);
                profile.LocalEmbedding = LocalTextEmbedding.ToVector(vector);
                profile.LocalEmbeddingVersion = _textEmbedding.Version;
            }
            profile.NormalizedText = updatedEmbeddingInput;
            job.Title = request.Title.Trim();
            job.Position = request.Position.Trim();
            job.CategoryId = request.CategoryId;
            job.UpdatedAt = DateTime.UtcNow;
            profile.EmploymentType = request.EmploymentType;
            profile.WorkMode = request.WorkMode;
            profile.Quantity = request.Quantity;
            profile.SalaryMin = request.SalaryMin;
            profile.SalaryMax = request.SalaryMax;
            profile.IsSalaryNegotiable = request.IsSalaryNegotiable;
            profile.ExperienceRequired = request.ExperienceRequired;
            profile.EducationRequired = request.EducationRequired;
            profile.Location = request.Location?.Trim();
            profile.JobDescription = request.JobDescription.Trim();
            profile.JobRequirements = request.JobRequirements.Trim();
            profile.JobBenefits = request.JobBenefits?.Trim();
            _context.JobRequiredSkills.RemoveRange(profile.RequiredSkills);
            profile.RequiredSkills.Clear();
            foreach (var skillId in skillIds)
                profile.RequiredSkills.Add(new JobRequiredSkill { SkillId = skillId });
        }

        private async Task<List<long>> ValidateRequiredSkillsAsync(
            IEnumerable<long>? requiredSkillIds,
            CancellationToken cancellationToken = default)
        {
            var skillIds = (requiredSkillIds ?? Enumerable.Empty<long>()).Distinct().ToList();
            if (skillIds.Any(id => id <= 0))
                throw new InvalidJobSkillException("Kỹ năng đã chọn không hợp lệ.");
            if (skillIds.Count == 0) return skillIds;

            var activeCount = await _context.Skills.CountAsync(
                skill => skill.IsActive && skillIds.Contains(skill.Id), cancellationToken);
            if (activeCount != skillIds.Count)
                throw new InvalidJobSkillException("Một hoặc nhiều kỹ năng đã chọn không còn khả dụng.");
            return skillIds;
        }

        private async Task<string> BuildJobEmbeddingInputAsync(CreateJobRequestDto request)
        {
            var skillIds = (request.RequiredSkillIds ?? new List<long>()).Distinct().ToList();
            var skillNames = skillIds.Count == 0
                ? new List<string>()
                : await _context.Skills.AsNoTracking()
                    .Where(skill => skillIds.Contains(skill.Id) && skill.IsActive)
                    .OrderBy(skill => skill.Name)
                    .Select(skill => skill.Name)
                    .ToListAsync();

            return EmbeddingSourceText.Job(request.Title, request.Position, skillNames,
                request.JobRequirements, request.JobDescription, request.ExperienceRequired);
        }

        private async Task EnsureEmployerOwnsJobAsync(
            Guid userId,
            long companyId,
            CancellationToken cancellationToken)
        {
            var isMember = await _context.CompanyMembers.AnyAsync(
                member => member.UserId == userId
                    && member.CompanyId == companyId
                    && member.Status == "ACTIVE",
                cancellationToken);
            if (!isMember)
            {
                throw new JobPostingNotAllowedException("Bạn không có quyền quản lý tin tuyển dụng này.");
            }
        }

        public async Task<EmployerDashboardDto?> GetEmployerDashboardAsync(Guid userId)
        {
            var company = await _context.CompanyMembers
                .AsNoTracking()
                .ForEmployerProfile(userId)
                .Select(member => new
                {
                    member.CompanyId,
                    MemberAvatarUrl = member.AvatarUrl,
                    member.MemberRole,
                    member.CompanyProfile.CompanyName,
                    CompanyLogoUrl = member.CompanyProfile.LogoUrl,
                    member.CompanyProfile.Status,
                    MemberStatus = member.Status,
                    member.CompanyProfile.LicensePdfUrl,
                    member.CompanyProfile.JobPostCreditsRemaining
                })
                .FirstOrDefaultAsync();

            if (company is null) return null;

            var dashboard = new EmployerDashboardDto
            {
                CompanyName = company.CompanyName,
                CompanyLogoUrl = company.CompanyLogoUrl,
                MemberAvatarUrl = company.MemberAvatarUrl,
                MemberRole = company.MemberRole,
                CompanyStatus = company.Status,
                CompanyVerified = company.Status == "ACTIVE" && company.MemberStatus == "ACTIVE"
                    && !string.IsNullOrWhiteSpace(company.LicensePdfUrl)
            };
            if (!dashboard.CompanyVerified) return dashboard;

            var utcNow = DateTime.UtcNow;
            var now = new DateTimeOffset(utcNow);
            var activePaidQuotas = await _context.CompanySubscriptions
                .AsNoTracking()
                .Where(subscription => subscription.CompanyId == company.CompanyId
                    && subscription.Status == "ACTIVE"
                    && subscription.StartAt <= now
                    && subscription.EndAt > now)
                .Select(subscription => subscription.RemainingJobPosts)
                .ToListAsync();
            var hasUnlimitedJobPosts = activePaidQuotas.Any(quota => quota is null);
            var availablePaidPosts = activePaidQuotas.Where(quota => quota.HasValue).Sum(quota => quota!.Value);

            var jobs = _context.Jobs.AsNoTracking().Where(job => job.CompanyId == company.CompanyId);
            var summary = await jobs
                .GroupBy(job => job.CompanyId)
                .Select(group => new
                {
                    TotalJobs = group.Count(),
                    OpenJobs = group.Count(job => job.Status == "OPEN"
                        && (job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) > utcNow),
                    PendingJobs = group.Count(job => job.Status == "PENDING_REVIEW"),
                    ExpiredJobs = group.Count(job => job.Status == "EXPIRED" || (job.Status == "OPEN"
                        && (job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) <= utcNow)),
                    ClosedJobs = group.Count(job => job.Status == "CLOSED")
                })
                .FirstOrDefaultAsync();

            var recentJobs = await jobs
                .OrderByDescending(job => job.CreatedAt)
                .ThenByDescending(job => job.Id)
                .Select(job => new EmployerDashboardJobDto
                {
                    Id = job.Id,
                    Title = job.Title,
                    Position = job.Position,
                    Status = job.Status == "OPEN"
                        && (job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) <= utcNow
                            ? "EXPIRED" : job.Status,
                    CreatedAt = job.CreatedAt,
                    ApplicationDeadline = job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays),
                    ApplicationCount = job.ApplicationCount
                })
                .ToListAsync();

            dashboard.JobPostCreditsRemaining = company.JobPostCreditsRemaining + availablePaidPosts;
            dashboard.HasUnlimitedJobPosts = hasUnlimitedJobPosts;
            dashboard.TotalJobs = summary?.TotalJobs ?? 0;
            dashboard.OpenJobs = summary?.OpenJobs ?? 0;
            dashboard.PendingJobs = summary?.PendingJobs ?? 0;
            dashboard.ExpiredJobs = summary?.ExpiredJobs ?? 0;
            dashboard.ClosedJobs = summary?.ClosedJobs ?? 0;
            dashboard.RecentJobs = recentJobs;
            return dashboard;
        }

        private async Task<bool> ReserveActiveSubscriptionQuotaAsync(long companyId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var availableSubscriptions = await _context.CompanySubscriptions
                .Where(subscription => subscription.CompanyId == companyId
                    && subscription.Status == "ACTIVE"
                    && subscription.StartAt <= now
                    && subscription.EndAt > now
                    && (subscription.RemainingJobPosts == null || subscription.RemainingJobPosts > 0))
                .OrderBy(subscription => subscription.EndAt)
                .Select(subscription => new { subscription.Id, subscription.RemainingJobPosts })
                .ToListAsync(cancellationToken);

            foreach (var subscription in availableSubscriptions)
            {
                if (subscription.RemainingJobPosts is null) return true;

                var reserved = await _context.CompanySubscriptions
                    .Where(item => item.Id == subscription.Id
                        && item.Status == "ACTIVE"
                        && item.StartAt <= now
                        && item.EndAt > now
                        && item.RemainingJobPosts > 0)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(item => item.RemainingJobPosts, item => item.RemainingJobPosts - 1)
                        .SetProperty(item => item.UpdatedAt, now), cancellationToken);
                if (reserved > 0) return true;
            }

            return false;
        }

        public async Task<IReadOnlyList<JobCategoryDto>> GetActiveJobCategoriesAsync()
        {
            return await _context.JobCategories
                .AsNoTracking()
                .Where(category => category.IsActive)
                .OrderBy(category => category.Name)
                .Select(category => new JobCategoryDto
                {
                    Id = category.Id,
                    Name = category.Name,
                    Slug = category.Slug
                })
                .ToListAsync();
        }

        public async Task<JobSearchResponseDto> SearchPublicJobsAsync(JobSearchRequestDto request, CancellationToken cancellationToken = default)
        {
            var page = Math.Max(1, request.Page);
            var pageSize = Math.Clamp(request.PageSize, 1, 50);
            var query = ApplySearchFilters(PublicJobsQuery(), request);

            var totalCount = await query.CountAsync(cancellationToken);
            var offset = (long)(page - 1) * pageSize;
            if (offset > 0 && offset >= totalCount)
                return new JobSearchResponseDto { Page = page, PageSize = pageSize, TotalCount = totalCount };
            var items = await query
                .OrderByDescending(job => job.CreatedAt)
                .ThenByDescending(job => job.Id)
                .Skip((int)offset)
                .Take(pageSize)
                .Select(job => new JobListItemDto
                {
                    Id = job.Id,
                    Title = job.Title,
                    Position = job.Position,
                    CompanyName = job.Company.CompanyName,
                    CompanyLogoUrl = job.Company.LogoUrl,
                    Industry = job.Company.Industry,
                    CategoryName = job.Category == null ? null : job.Category.Name,
                    Location = job.JobProfile.Location,
                    SalaryMin = job.JobProfile.SalaryMin,
                    SalaryMax = job.JobProfile.SalaryMax,
                    IsSalaryNegotiable = job.JobProfile.IsSalaryNegotiable,
                    EmploymentType = job.JobProfile.EmploymentType,
                    WorkMode = job.JobProfile.WorkMode,
                    ExperienceRequired = job.JobProfile.ExperienceRequired,
                    Quantity = job.JobProfile.Quantity,
                    ApplicationDeadline = job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays),
                    CreatedAt = job.CreatedAt,
                    RequiredSkills = job.JobProfile.RequiredSkills
                        .Select(requiredSkill => requiredSkill.Skill.Name)
                        .OrderBy(name => name)
                        .ToList()
                })
                .ToListAsync(cancellationToken);

            return new JobSearchResponseDto
            {
                Items = items,
                Page = page,
                PageSize = pageSize,
                TotalCount = totalCount
            };
        }

        public async Task<PublicEmployerSearchDto> SearchPublicEmployersAsync(
            string? name, string? industry, int page, CancellationToken cancellationToken, int pageSize = 12)
        {
            pageSize = Math.Clamp(pageSize, 1, 48);
            var publicJobs = PublicJobsQuery();
            var industries = await publicJobs
                .Select(job => job.Company.Industry!)
                .Where(value => value != null && value != string.Empty)
                .Distinct()
                .OrderBy(value => value)
                .ToListAsync(cancellationToken);

            if (!string.IsNullOrWhiteSpace(name))
            {
                var pattern = $"%{name.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
                publicJobs = publicJobs.Where(job => EF.Functions.ILike(job.Company.CompanyName, pattern, "\\"));
            }

            if (!string.IsNullOrWhiteSpace(industry))
                publicJobs = publicJobs.Where(job => job.Company.Industry == industry);

            var employers = publicJobs
                .GroupBy(job => new { job.CompanyId, job.Company.CompanyName, job.Company.Industry, job.Company.LogoUrl, job.Company.Address })
                .Select(group => new
                {
                    group.Key.CompanyId,
                    group.Key.CompanyName,
                    group.Key.Industry,
                    group.Key.LogoUrl,
                    group.Key.Address,
                    Count = group.Count()
                });

            var totalCount = await employers.CountAsync(cancellationToken);
            var currentPage = Math.Clamp(page, 1, Math.Max(1, (int)Math.Ceiling((double)totalCount / pageSize)));
            var items = await employers
                .OrderByDescending(employer => employer.Count)
                .ThenBy(employer => employer.CompanyName)
                .ThenBy(employer => employer.CompanyId)
                .Skip((currentPage - 1) * pageSize)
                .Take(pageSize)
                .Select(employer => new PublicEmployerDto(
                    employer.CompanyId, employer.CompanyName, employer.Industry, employer.LogoUrl, employer.Count, employer.Address))
                .ToListAsync(cancellationToken);

            return new PublicEmployerSearchDto(items, industries, currentPage, pageSize, totalCount);
        }

        public async Task<JobDetailsDto?> GetPublicJobDetailsAsync(long jobId, CancellationToken cancellationToken = default)
        {
            return await PublicJobsQuery()
                .Where(job => job.Id == jobId)
                .Select(job => new JobDetailsDto
                {
                    Id = job.Id,
                    Title = job.Title,
                    Position = job.Position,
                    CategoryName = job.Category == null ? null : job.Category.Name,
                    Location = job.JobProfile.Location,
                    SalaryMin = job.JobProfile.SalaryMin,
                    SalaryMax = job.JobProfile.SalaryMax,
                    IsSalaryNegotiable = job.JobProfile.IsSalaryNegotiable,
                    EmploymentType = job.JobProfile.EmploymentType,
                    WorkMode = job.JobProfile.WorkMode,
                    ExperienceRequired = job.JobProfile.ExperienceRequired,
                    EducationRequired = job.JobProfile.EducationRequired,
                    Quantity = job.JobProfile.Quantity,
                    ApplicationDeadline = job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays),
                    CreatedAt = job.CreatedAt,
                    JobDescription = job.JobProfile.JobDescription,
                    JobRequirements = job.JobProfile.JobRequirements,
                    JobBenefits = job.JobProfile.JobBenefits,
                    RequiredSkills = job.JobProfile.RequiredSkills
                        .Select(requiredSkill => requiredSkill.Skill.Name)
                        .OrderBy(name => name)
                        .ToList(),
                    Company = new JobCompanyDto
                    {
                        Name = job.Company.CompanyName,
                        LogoUrl = job.Company.LogoUrl,
                        Industry = job.Company.Industry,
                        CompanySize = job.Company.CompanySize,
                        Website = job.Company.Website,
                        Description = job.Company.Description,
                        Address = job.Company.Address
                    }
                })
                .SingleOrDefaultAsync(cancellationToken);
        }

        public static IQueryable<Job> ApplySearchFilters(IQueryable<Job> query, JobSearchRequestDto request)
        {
            if (request.CompanyId is long companyId)
                query = query.Where(job => job.CompanyId == companyId);

            var keyword = request.Keyword?.Trim();
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                var pattern = $"%{keyword.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
                query = query.Where(job =>
                    EF.Functions.ILike(job.Title, pattern, "\\") ||
                    EF.Functions.ILike(job.Position, pattern, "\\") ||
                    EF.Functions.ILike(job.Company.CompanyName, pattern, "\\") ||
                    (job.Category != null && EF.Functions.ILike(job.Category.Name, pattern, "\\")) ||
                    job.JobProfile.RequiredSkills.Any(required => EF.Functions.ILike(required.Skill.Name, pattern, "\\")) ||
                    EF.Functions.ILike(job.JobProfile.JobDescription, pattern, "\\") ||
                    EF.Functions.ILike(job.JobProfile.JobRequirements, pattern, "\\"));
            }

            if (!string.IsNullOrWhiteSpace(request.Location))
            {
                var location = request.Location.Trim();
                var pattern = $"%{location.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
                query = query.Where(job => EF.Functions.ILike(job.JobProfile.Location ?? string.Empty, pattern, "\\"));
            }

            if (!string.IsNullOrWhiteSpace(request.EmploymentType))
            {
                var employmentType = request.EmploymentType.Trim().ToUpperInvariant();
                query = query.Where(job => job.JobProfile.EmploymentType == employmentType);
            }

            if (!string.IsNullOrWhiteSpace(request.WorkMode))
            {
                var workMode = request.WorkMode.Trim().ToUpperInvariant();
                query = query.Where(job => job.JobProfile.WorkMode == workMode);
            }

            if (!string.IsNullOrWhiteSpace(request.Industry))
            {
                var industry = request.Industry.Trim();
                var pattern = $"%{industry.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
                query = query.Where(job => EF.Functions.ILike(job.Company.Industry ?? string.Empty, pattern, "\\"));
            }

            if (!string.IsNullOrWhiteSpace(request.Experience))
            {
                var experience = request.Experience.Trim();
                var normalizedExperience = experience.Replace(" ", string.Empty);
                var pattern = $"%{normalizedExperience.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
                query = query.Where(job => EF.Functions.ILike(
                    (job.JobProfile.ExperienceRequired ?? string.Empty).Replace(" ", string.Empty),
                    pattern,
                    "\\"));
            }

            if (request.SalaryMin.HasValue || request.SalaryMax.HasValue)
            {
                var minimumSalary = request.SalaryMin;
                var maximumSalary = request.SalaryMax;

                query = query.Where(job =>
                    !job.JobProfile.IsSalaryNegotiable &&
                    (job.JobProfile.SalaryMin.HasValue || job.JobProfile.SalaryMax.HasValue) &&
                    (!minimumSalary.HasValue || !job.JobProfile.SalaryMax.HasValue || job.JobProfile.SalaryMax >= minimumSalary.Value) &&
                    (!maximumSalary.HasValue || !job.JobProfile.SalaryMin.HasValue || job.JobProfile.SalaryMin <= maximumSalary.Value));
            }

            if (request.CategoryId.HasValue)
            {
                query = query.Where(job => job.CategoryId == request.CategoryId.Value);
            }

            return query;
        }

        private IQueryable<Job> PublicJobsQuery()
        {
            return _context.Jobs
                .AsNoTracking()
                .Where(job => job.Status == "OPEN")
                .Where(job => (job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) > DateTime.UtcNow)
                .Where(job => job.Company.Status == "ACTIVE");
        }
    }
}
