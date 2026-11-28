using CareerConnect.Infrastructure.Ai;
using CareerConnect.Application.Applications.Exceptions;
using CareerConnect.Application.AiMatching.Services;
using CareerConnect.Application.Applications.Requests;
using CareerConnect.Application.Applications.Responses;
using CareerConnect.Application.Applications.Services;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Application.Interviews.Responses;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Common;
using CareerConnect.Application.Companies;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;

namespace CareerConnect.Infrastructure.Persistence;

public sealed class ApplicationService : IApplicationService
{
    private const int MaximumCoverLetterLength = 2000;
    private static readonly HashSet<string> EmployerStatuses = new(StringComparer.Ordinal)
    {
        "REVIEWING", "INTERVIEW", "REJECTED", "HIRED"
    };

    private readonly AppDbContext _context;
    private readonly IResumeStorageService _resumeStorage;

    public ApplicationService(AppDbContext context, IResumeStorageService resumeStorage)
    {
        _context = context;
        _resumeStorage = resumeStorage;
    }

    public async Task<long> SubmitAsync(
        Guid candidateUserId,
        long jobId,
        SubmitApplicationRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var profile = await _context.CandidateProfiles
            .Include(candidate => candidate.Resume)
            .FirstOrDefaultAsync(candidate => candidate.UserId == candidateUserId, cancellationToken);

        if (profile is null)
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.CandidateProfileNotFound,
                "Không tìm thấy hồ sơ ứng viên.");
        }

        if (profile.Resume is null)
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.ResumeRequired,
                "Bạn cần tải CV lên hồ sơ trước khi ứng tuyển.");
        }

        var job = await _context.Jobs
            .Include(item => item.Company)
            .FirstOrDefaultAsync(item => item.Id == jobId, cancellationToken);

        if (job is null
            || !JobPublicationPolicy.IsAccepting(job, DateTime.UtcNow)
            || job.Company.Status != "ACTIVE")
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.JobUnavailable,
                "Tin tuyển dụng đã đóng hoặc không còn nhận hồ sơ.");
        }

        var coverLetter = string.IsNullOrWhiteSpace(request.CoverLetter) ? null : request.CoverLetter.Trim();
        if (coverLetter?.Length > MaximumCoverLetterLength)
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.CoverLetterTooLong,
                $"Thư ứng tuyển tối đa {MaximumCoverLetterLength} ký tự.");
        }

        var alreadyApplied = await _context.JobApplications.AnyAsync(
            application => application.JobId == jobId && application.CandidateProfileId == profile.Id,
            cancellationToken);
        if (alreadyApplied)
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.AlreadyApplied,
                "Bạn đã ứng tuyển vị trí này rồi.");
        }

        var now = DateTimeOffset.UtcNow;
        var application = new JobApplication
        {
            JobId = job.Id,
            CandidateProfileId = profile.Id,
            ResumeId = profile.Resume.Id,
            ResumeCloudinaryPublicIdSnapshot = profile.Resume.CloudinaryPublicId,
            ResumeFileNameSnapshot = profile.Resume.OriginalFileName,
            ResumeContentTypeSnapshot = profile.Resume.ContentType,
            SourceType = "CANDIDATE_APPLY",
            CoverLetter = coverLetter,
            Status = "RECEIVED",
            AppliedAt = now,
            UpdatedAt = now
        };
        application.StatusHistory.Add(new ApplicationStatusHistory
        {
            ChangedByUserId = candidateUserId,
            OldStatus = null,
            NewStatus = application.Status,
            Note = "Ứng viên đã gửi hồ sơ.",
            CreatedAt = now
        });

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // CV import/delete holds this same profile row until its metadata is committed.
            // Reserve the exact CV we read before saving its application snapshot, so cleanup
            // either sees this committed application or the submission rejects the changed CV.
            var resumeId = profile.Resume.Id;
            var resumePublicId = profile.Resume.CloudinaryPublicId;
            var resumeUpdatedAt = profile.Resume.UpdatedAt;
            var resumeReserved = await _context.CandidateProfiles
                .Where(item => item.Id == profile.Id && item.UserId == candidateUserId
                    && item.UpdatedAt == profile.UpdatedAt && item.Resume != null
                    && item.Resume.Id == resumeId && item.Resume.CloudinaryPublicId == resumePublicId
                    && item.Resume.UpdatedAt == resumeUpdatedAt)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt), cancellationToken);
            if (resumeReserved != 1)
                throw new ApplicationWorkflowException(ApplicationWorkflowError.ResumeChanged,
                    "Hồ sơ hoặc CV vừa thay đổi. Hãy tải lại và kiểm tra CV trước khi ứng tuyển.");

            // Check availability again while atomically reserving this submission.
            // A close/expiry racing the earlier read cannot accept a new application,
            // and parallel candidates cannot overwrite each other's application count.
            var accepted = await _context.Jobs.Where(item => item.Id == jobId
                    && item.Status == "OPEN" && item.Company.Status == "ACTIVE"
                    && (item.ApplicationDeadline ?? item.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) > DateTime.UtcNow)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.ApplicationCount, item => item.ApplicationCount + 1)
                    .SetProperty(item => item.UpdatedAt, DateTime.UtcNow), cancellationToken);
            if (accepted != 1)
                throw new ApplicationWorkflowException(ApplicationWorkflowError.JobUnavailable,
                    "Tin tuyển dụng đã đóng hoặc không còn nhận hồ sơ.");
            var invitation = await _context.JobInvitations.SingleOrDefaultAsync(item =>
                item.JobId == jobId && item.CandidateProfileId == profile.Id && item.Status == "PENDING"
                && (!request.InvitationId.HasValue || item.Id == request.InvitationId.Value), cancellationToken);
            if (invitation is not null)
            {
                var updatedInvitation = await _context.JobInvitations
                    .Where(item => item.Id == invitation.Id && item.Status == "PENDING")
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(item => item.Status, "ACCEPTED")
                        .SetProperty(item => item.RespondedAt, now), cancellationToken);
                if (updatedInvitation == 1)
                {
                    application.InvitationId = invitation.Id;
                    application.SourceType = "EMPLOYER_INVITE";
                }
            }
            if (request.InvitationId.HasValue && !application.InvitationId.HasValue)
                throw new ApplicationWorkflowException(ApplicationWorkflowError.JobUnavailable,
                    "Lời mời không còn chờ phản hồi. Hãy tải lại danh sách lời mời.");

            _context.JobApplications.Add(application);
            var jobLabel = Notification.Label(job.Title);
            var companyLabel = Notification.Label(job.Company.CompanyName);
            _context.Notifications.Add(new Notification
            {
                UserId = candidateUserId,
                Type = "APPLICATION_SUBMITTED",
                Title = "Đã gửi hồ sơ ứng tuyển",
                Content = $"Hồ sơ của bạn cho vị trí “{jobLabel}” đã được gửi đến {companyLabel}.",
                TargetUrl = $"/applications?jobId={job.Id}",
                CreatedAt = now
            });
            await _context.SaveChangesAsync(cancellationToken);
            var inboxLink = $"/employer/dashboard/applications?jobId={job.Id}";
            var inboxMessage = $"Có hồ sơ mới cho vị trí “{jobLabel}”. Mở danh sách ứng tuyển để xem.";
            await _context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO notifications ("UserId", "Type", "Title", "Content", "TargetUrl", "IsRead", "CreatedAt")
                SELECT DISTINCT u."Id", 'NEW_APPLICATION', 'Có hồ sơ ứng tuyển mới', {inboxMessage}, {inboxLink}, FALSE, {now}
                FROM company_members m
                JOIN users u ON u."Id" = m."UserId"
                WHERE m."CompanyId" = {job.CompanyId} AND m."Status" = 'ACTIVE'
                    AND u."Status" = 'Active' AND u."AccountType" = 'Employer'
                """, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (DatabaseConstraintErrors.IsApplicationUniqueViolation(exception))
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new ApplicationWorkflowException(ApplicationWorkflowError.AlreadyApplied,
                "Bạn đã ứng tuyển vị trí này rồi.");
        }

        return application.Id;
    }

    public async Task<IReadOnlyList<ApplicationSummaryDto>> GetCandidateApplicationsAsync(
        Guid candidateUserId,
        long? jobId = null,
        CancellationToken cancellationToken = default)
    {
        var profileId = await _context.CandidateProfiles
            .Where(candidate => candidate.UserId == candidateUserId)
            .Select(candidate => (long?)candidate.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (profileId is null)
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.CandidateProfileNotFound,
                "Không tìm thấy hồ sơ ứng viên.");
        }

        var query = BuildApplicationsQuery().Where(application => application.CandidateProfileId == profileId);
        if (jobId.HasValue) query = query.Where(application => application.JobId == jobId.Value);

        var applications = await query
            .OrderByDescending(application => application.AppliedAt)
            .ToListAsync(cancellationToken);
        var summaries = applications.Select(application => ToSummary(application)).ToList();
        if (summaries.Count == 0) return summaries;

        // Personal recruiter details are visible only to a candidate who has applied to
        // a job created by that member, and only according to that member's settings.
        var recruiterIds = applications.Select(application => application.Job.CreatedByMemberId).Distinct().ToArray();
        var recruiters = await _context.CompanyMembers.AsNoTracking()
            .Where(member => recruiterIds.Contains(member.Id) && member.Status == "ACTIVE")
            .Select(member => new
            {
                member.Id, member.FullName, member.AvatarUrl, member.ContactEmail,
                member.ZaloNumber, member.FacebookUrl, member.ContactVisibility
            })
            .ToListAsync(cancellationToken);
        var recruiterById = recruiters.ToDictionary(member => member.Id);
        for (var index = 0; index < applications.Count; index++)
        {
            if (!recruiterById.TryGetValue(applications[index].Job.CreatedByMemberId, out var recruiter)) continue;
            var summary = summaries[index];
            var visibility = ContactVisibilityPolicy.Parse(recruiter.ContactVisibility);
            summary.RecruiterName = recruiter.FullName;
            summary.RecruiterAvatarUrl = recruiter.AvatarUrl;
            summary.RecruiterContactEmail = visibility.ShowEmail
                ? recruiter.ContactEmail : null;
            summary.RecruiterZaloNumber = visibility.ShowZalo
                ? recruiter.ZaloNumber : null;
            summary.RecruiterFacebookUrl = visibility.ShowFacebook
                && Uri.TryCreate(recruiter.FacebookUrl, UriKind.Absolute, out var facebook)
                && facebook.Scheme == Uri.UriSchemeHttps
                    ? recruiter.FacebookUrl : null;
        }
        return summaries;
    }

    public async Task<IReadOnlyList<ApplicationSummaryDto>> GetEmployerApplicationsAsync(
        Guid employerUserId,
        long? jobId = null,
        CancellationToken cancellationToken = default)
    {
        var companyIds = await _context.CompanyMembers
            .Where(member => member.UserId == employerUserId && member.Status == "ACTIVE")
            .Select(member => member.CompanyId)
            .ToListAsync(cancellationToken);

        if (companyIds.Count == 0)
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.EmployerAccessDenied,
                "Tài khoản chưa được liên kết với doanh nghiệp đang hoạt động.");
        }

        if (jobId.HasValue)
        {
            var ownsJob = await _context.Jobs.AnyAsync(
                job => job.Id == jobId.Value && companyIds.Contains(job.CompanyId),
                cancellationToken);
            if (!ownsJob)
            {
                throw new ApplicationWorkflowException(ApplicationWorkflowError.EmployerAccessDenied,
                    "Tin tuyển dụng không thuộc doanh nghiệp của bạn.");
            }
        }

        var query = BuildApplicationsQuery().Where(application => companyIds.Contains(application.Job.CompanyId));
        if (jobId.HasValue) query = query.Where(application => application.JobId == jobId.Value);

        if (!jobId.HasValue)
        {
            var applications = await query
                .OrderByDescending(application => application.AppliedAt)
                .ToListAsync(cancellationToken);
            return applications.Select(application => ToSummary(application, includeCandidateContact: true)).ToList();
        }

        var version = LocalTextEmbedding.Instance.Version;
        var jobMatchingFacts = await _context.JobProfiles
            .AsNoTracking()
            .Where(profile => profile.JobId == jobId.Value)
            .Select(profile => new
            {
                Embedding = profile.LocalEmbeddingVersion == version ? profile.LocalEmbedding : null,
                profile.WorkMode,
                RequiredSkills = profile.RequiredSkills
                    .Select(skill => new { skill.SkillId, skill.Skill.Name })
                    .ToList()
            })
            .FirstOrDefaultAsync(cancellationToken);

        var requiredSkills = jobMatchingFacts?.RequiredSkills
            .Select(skill => new MatchSkillEvidence(skill.SkillId, skill.Name)).ToArray()
            ?? Array.Empty<MatchSkillEvidence>();
        var remote = jobMatchingFacts?.WorkMode == "REMOTE";
        if (jobMatchingFacts?.Embedding is not { } jobEmbedding)
        {
            var applications = await query
                .OrderByDescending(application => application.AppliedAt)
                .ToListAsync(cancellationToken);
            return await ExplainEmployerApplicationsAsync(
                applications.Select(application => (Application: application, MatchPercentage: (int?)null)).ToList(),
                requiredSkills, remote, cancellationToken);
        }

        var rankedApplications = await query
            .Select(application => new
            {
                Application = application,
                Distance = application.CandidateProfile.LocalEmbedding == null
                    || application.CandidateProfile.LocalEmbeddingVersion != version
                    ? (double?)null
                    : application.CandidateProfile.LocalEmbedding.CosineDistance(jobEmbedding)
            })
            .ToListAsync(cancellationToken);

        var ranked = rankedApplications
            .OrderBy(result => result.Distance is null)
            .ThenBy(result => result.Distance)
            .ThenByDescending(result => result.Application.AppliedAt)
            .Select(result => (result.Application, MatchPercentage: CalculateMatchPercentage(result.Distance)))
            .ToList();
        return await ExplainEmployerApplicationsAsync(ranked, requiredSkills, remote, cancellationToken);
    }

    private async Task<IReadOnlyList<ApplicationSummaryDto>> ExplainEmployerApplicationsAsync(
        IReadOnlyList<(JobApplication Application, int? MatchPercentage)> ranked,
        IReadOnlyList<MatchSkillEvidence> requiredSkills, bool remote, CancellationToken cancellationToken)
    {
        var summaries = ranked.Select(item => ToSummary(item.Application, item.MatchPercentage, includeCandidateContact: true))
            .ToList();
        if (summaries.Count == 0 || (requiredSkills.Count == 0 && !remote)) return summaries;
        if (requiredSkills.Count == 0)
        {
            for (var index = 0; index < ranked.Count; index++)
                summaries[index].MatchExplanation = MatchExplanationBuilder.Build(ranked[index].MatchPercentage,
                    requiredSkills, Array.Empty<long>(), remote: remote);
            return summaries;
        }

        // The employer query has already restricted applications to companies this user owns.
        // Load catalog skill IDs for those applicants in one query, not one per card.
        var candidateIds = ranked.Select(item => item.Application.CandidateProfileId).Distinct().ToArray();
        var candidateSkills = await _context.CandidateSkills.AsNoTracking()
            .Where(skill => candidateIds.Contains(skill.CandidateProfileId))
            .Select(skill => new { skill.CandidateProfileId, skill.SkillId })
            .ToListAsync(cancellationToken);
        var skillIdsByCandidate = candidateSkills.GroupBy(skill => skill.CandidateProfileId)
            .ToDictionary(group => group.Key, group => group.Select(skill => skill.SkillId).ToArray());

        for (var index = 0; index < ranked.Count; index++)
        {
            var item = ranked[index];
            skillIdsByCandidate.TryGetValue(item.Application.CandidateProfileId, out var candidateSkillIds);
            summaries[index].MatchExplanation = MatchExplanationBuilder.Build(item.MatchPercentage,
                requiredSkills, candidateSkillIds ?? Array.Empty<long>(), remote: remote);
        }
        return summaries;
    }

    public async Task<ApplicationSummaryDto> ChangeStatusAsync(
        Guid employerUserId,
        long applicationId,
        ChangeApplicationStatusRequestDto request,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        var reserved = await _context.JobApplications
            .Where(item => item.Id == applicationId && item.Job.Company.Status == "ACTIVE"
                && _context.CompanyMembers.Any(member => member.UserId == employerUserId
                    && member.CompanyId == item.Job.CompanyId && member.Status == "ACTIVE"))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt), cancellationToken);
        if (reserved != 1)
            throw new ApplicationWorkflowException(ApplicationWorkflowError.ApplicationNotFound,
                "Không tìm thấy hồ sơ ứng tuyển của doanh nghiệp.");

        var application = await _context.JobApplications
            .Include(item => item.Job)
            .ThenInclude(job => job.Company)
            .Include(item => item.CandidateProfile)
            .Include(item => item.StatusHistory)
            .Include(item => item.Interviews)
            .FirstOrDefaultAsync(item => item.Id == applicationId, cancellationToken);

        if (application is null)
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.ApplicationNotFound,
                "Không tìm thấy hồ sơ ứng tuyển.");
        }

        await EnsureEmployerOwnsJobAsync(employerUserId, application.Job.CompanyId, cancellationToken);

        var newStatus = request.NewStatus?.Trim().ToUpperInvariant();
        if (newStatus is null || !EmployerStatuses.Contains(newStatus))
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.InvalidStatus,
                newStatus == "OFFERED" ? "Gửi đề nghị trong mục Đề nghị nhận việc."
                    : "Trạng thái cần chọn là đang xem xét, phỏng vấn, từ chối hoặc đã tuyển.");
        }

        if (application.Status is "HIRED" or "REJECTED")
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.InvalidStatus,
                "Hồ sơ đã kết thúc xử lý nên không thể đổi trạng thái.");
        }

        if (application.Status == "OFFERED" || newStatus == "HIRED")
        {
            var now = DateTimeOffset.UtcNow;
            if (await _context.JobOffers.AnyAsync(offer => offer.ApplicationId == applicationId
                && (newStatus == "HIRED" || offer.Status == "ACCEPTED"
                    || (offer.Status == "PENDING" && offer.RespondBy > now)), cancellationToken))
                throw new ApplicationWorkflowException(ApplicationWorkflowError.InvalidStatus,
                    "Hãy xử lý đề nghị hiện tại hoặc chốt tuyển trong mục Đề nghị nhận việc.");
        }

        if (newStatus == "INTERVIEW" && (!request.ScheduledStart.HasValue || request.ScheduledStart.Value <= DateTimeOffset.UtcNow))
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.InvalidStatus,
                "Chọn ngày giờ phỏng vấn trong tương lai.");
        }

        var statusChanged = application.Status != newStatus;
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note?.Length > 1000) note = note[..1000];
        if (statusChanged)
        {
            var now = DateTimeOffset.UtcNow;
            application.StatusHistory.Add(new ApplicationStatusHistory
            {
                ChangedByUserId = employerUserId,
                OldStatus = application.Status,
                NewStatus = newStatus,
                Note = note,
                CreatedAt = now
            });
            application.Status = newStatus;
            application.UpdatedAt = now;
        }

        var latestInterview = application.Interviews
            .Where(interview => interview.Status != "CANCELLED")
            .OrderByDescending(interview => interview.CreatedAt)
            .ThenByDescending(interview => interview.Id)
            .FirstOrDefault();
        var proposalChanged = newStatus == "INTERVIEW" && request.ScheduledStart.HasValue
            && (statusChanged || latestInterview is null
                || latestInterview.Status == "DECLINED"
                || latestInterview.ScheduledStart != request.ScheduledStart.Value
                || latestInterview.Note != note);

        if (proposalChanged)
        {
            foreach (var previous in application.Interviews.Where(interview => interview.Status is "PROPOSED" or "CONFIRMED"))
            {
                previous.Status = "CANCELLED";
                previous.UpdatedAt = DateTimeOffset.UtcNow;
            }

            var now = DateTimeOffset.UtcNow;
            application.Interviews.Add(new InterviewSchedule
            {
                ApplicationId = application.Id,
                ProposedByUserId = employerUserId,
                ScheduledStart = request.ScheduledStart!.Value,
                Note = note,
                Status = "PROPOSED",
                CreatedAt = now,
                UpdatedAt = now
            });
            application.UpdatedAt = now;
        }
        else if (statusChanged && newStatus != "INTERVIEW")
        {
            foreach (var pendingInterview in application.Interviews.Where(interview => interview.Status is "PROPOSED" or "CONFIRMED"))
            {
                pendingInterview.Status = "CANCELLED";
                pendingInterview.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }

        if (statusChanged || proposalChanged)
        {
            var company = Notification.Label(application.Job.Company.CompanyName);
            var job = Notification.Label(application.Job.Title);
            _context.Notifications.Add(new Notification
            {
                UserId = application.CandidateProfile.UserId,
                Type = proposalChanged ? "INTERVIEW_PROPOSED" : "APPLICATION_STATUS_CHANGED",
                Title = proposalChanged
                    ? application.Interviews.Count > 1 ? "Lịch phỏng vấn đã được cập nhật" : "Lịch phỏng vấn đã được ghi nhận"
                    : "Hồ sơ ứng tuyển có cập nhật",
                Content = proposalChanged
                    ? $"{company} đã ghi lịch phỏng vấn cho vị trí “{job}”. Mở hồ sơ để xem giờ hẹn và địa điểm."
                    : $"{company} vừa cập nhật hồ sơ của bạn cho vị trí “{job}”.",
                TargetUrl = $"/applications?jobId={application.JobId}"
            });
            await _context.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);

        return ToSummary(application);
    }

    public async Task<ApplicationResumeFileDto> GetEmployerResumeAsync(
        Guid employerUserId,
        long applicationId,
        CancellationToken cancellationToken = default)
    {
        var application = await _context.JobApplications
            .AsNoTracking()
            .Include(item => item.Job)
            .ThenInclude(job => job.Company)
            .FirstOrDefaultAsync(item => item.Id == applicationId, cancellationToken);

        if (application is null)
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.ApplicationNotFound,
                "Không tìm thấy hồ sơ ứng tuyển.");
        }

        await EnsureEmployerOwnsJobAsync(employerUserId, application.Job.CompanyId, cancellationToken);

        var extension = Path.GetExtension(application.ResumeFileNameSnapshot).TrimStart('.').ToLowerInvariant();
        var content = await _resumeStorage.DownloadAsync(
            application.ResumeCloudinaryPublicIdSnapshot,
            application.ResumeFileNameSnapshot,
            extension,
            cancellationToken);
        return new ApplicationResumeFileDto(
            application.ResumeFileNameSnapshot,
            application.ResumeContentTypeSnapshot,
            content);
    }

    private IQueryable<JobApplication> BuildApplicationsQuery() => _context.JobApplications
        .AsNoTracking()
        .Include(application => application.Job)
            .ThenInclude(job => job.Company)
        .Include(application => application.CandidateProfile)
            .ThenInclude(profile => profile.User)
        .Include(application => application.StatusHistory)
        .Include(application => application.Interviews);

    private async Task EnsureEmployerOwnsJobAsync(
        Guid employerUserId,
        long companyId,
        CancellationToken cancellationToken)
    {
        var isMember = await _context.CompanyMembers.AnyAsync(
            member => member.UserId == employerUserId
                && member.CompanyId == companyId
                && member.Status == "ACTIVE",
            cancellationToken);
        if (!isMember)
        {
            throw new ApplicationWorkflowException(ApplicationWorkflowError.EmployerAccessDenied,
                "Bạn không có quyền xem hoặc cập nhật hồ sơ của tin tuyển dụng này.");
        }
    }

    private static ApplicationSummaryDto ToSummary(JobApplication application, int? matchPercentage = null, bool includeCandidateContact = false) => new()
    {
        Id = application.Id,
        JobId = application.JobId,
        JobTitle = application.Job.Title,
        CompanyName = application.Job.Company.CompanyName,
        CandidateName = application.CandidateProfile.FullName,
        CandidateTitle = application.CandidateProfile.ProfessionalTitle,
        CandidateEmail = includeCandidateContact ? application.CandidateProfile.User.Email : null,
        CandidatePhoneNumber = includeCandidateContact ? application.CandidateProfile.PhoneNumber : null,
        CompanyContactEmail = application.Job.Company.ContactEmail,
        CompanyPhoneNumber = application.Job.Company.PhoneNumber,
        JobStatus = JobPublicationPolicy.EffectiveStatus(application.Job, DateTime.UtcNow),
        ApplicationDeadline = JobPublicationPolicy.ExpiresAt(application.Job),
        MatchPercentage = matchPercentage,
        ResumeFileName = application.ResumeFileNameSnapshot,
        EmployerLabels = includeCandidateContact ? application.EmployerLabels : null,
        CoverLetter = application.CoverLetter,
        Status = application.Status,
        AppliedAt = application.AppliedAt,
        UpdatedAt = application.UpdatedAt,
        Interviews = application.Interviews
            .OrderByDescending(interview => interview.ScheduledStart)
            .Select(interview => new InterviewScheduleDto
            {
                Id = interview.Id,
                ApplicationId = interview.ApplicationId,
                ScheduledStart = interview.ScheduledStart,
                Status = interview.Status,
                Note = interview.Note,
                ResponseNote = interview.ResponseNote,
                RespondedAt = interview.RespondedAt
            })
            .ToList(),
        StatusHistory = application.StatusHistory
            .OrderBy(history => history.CreatedAt)
            .Select(history => new ApplicationStatusHistoryDto
            {
                OldStatus = history.OldStatus,
                NewStatus = history.NewStatus,
                Note = history.Note,
                CreatedAt = history.CreatedAt
            })
            .ToList()
    };

    private static int? CalculateMatchPercentage(double? cosineDistance) => cosineDistance.HasValue
        ? (int)Math.Round(Math.Clamp((1d - cosineDistance.Value) * 100d, 0d, 100d))
        : null;
}
