using CareerConnect.Application.Interviews.Exceptions;
using CareerConnect.Application.Interviews.Requests;
using CareerConnect.Application.Interviews.Responses;
using CareerConnect.Application.Interviews.Services;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Infrastructure.Persistence;

public sealed class InterviewResponseService(AppDbContext context) : IInterviewResponseService
{
    public async Task<InterviewScheduleDto> RespondAsync(
        Guid candidateUserId,
        long interviewId,
        RespondInterviewRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var response = request.Response?.Trim().ToUpperInvariant();
        if (response is not ("CONFIRMED" or "DECLINED"))
        {
            throw new InterviewResponseException(InterviewResponseError.InvalidRequest,
                "Hãy chọn xác nhận hoặc từ chối lịch phỏng vấn.");
        }

        if (request.RequestedNewTime.HasValue)
        {
            throw new InterviewResponseException(InterviewResponseError.InvalidRequest,
                "Chưa hỗ trợ đề xuất thời gian phỏng vấn mới.");
        }

        if (request.ResponseNote?.Length > 1000)
        {
            throw new InterviewResponseException(InterviewResponseError.InvalidRequest,
                "Ghi chú phản hồi tối đa 1000 ký tự.");
        }

        var interview = await context.InterviewSchedules
            .AsNoTracking()
            .Where(item => item.Id == interviewId && item.Application.CandidateProfile.UserId == candidateUserId)
            .Select(item => new
            {
                item.Id,
                item.ApplicationId,
                item.ScheduledStart,
                item.Note,
                item.Status,
                item.UpdatedAt,
                ApplicationStatus = item.Application.Status
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (interview is null)
        {
            throw new InterviewResponseException(InterviewResponseError.NotFound,
                "Không tìm thấy lịch phỏng vấn.");
        }

        var now = DateTimeOffset.UtcNow;
        // Every answered proposal, including an identical retry, is a conflict. A response
        // never edits an earlier answer or accepts a replacement proposal implicitly.
        if (interview.Status != "PROPOSED" || interview.ApplicationStatus != "INTERVIEW" || interview.ScheduledStart <= now)
        {
            throw Unavailable();
        }

        var note = string.IsNullOrWhiteSpace(request.ResponseNote) ? null : request.ResponseNote.Trim();
        // Keep authorization and every precondition in the UPDATE itself. If an employer
        // cancels/reschedules or another response wins after our read, no row can be revived.
        var affected = await context.InterviewSchedules
            .Where(item => item.Id == interviewId
                && item.Application.CandidateProfile.UserId == candidateUserId
                && item.Application.Status == "INTERVIEW"
                && item.Status == "PROPOSED"
                && item.ScheduledStart > DateTimeOffset.UtcNow
                && item.ScheduledStart == interview.ScheduledStart
                && item.UpdatedAt == interview.UpdatedAt)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, response)
                .SetProperty(item => item.ResponseNote, note)
                .SetProperty(item => item.RespondedAt, now)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);

        if (affected != 1) throw Unavailable();

        return new InterviewScheduleDto
        {
            Id = interview.Id,
            ApplicationId = interview.ApplicationId,
            ScheduledStart = interview.ScheduledStart,
            Note = interview.Note,
            Status = response,
            ResponseNote = note,
            RespondedAt = now
        };
    }

    private static InterviewResponseException Unavailable() => new(InterviewResponseError.Conflict,
        "Lịch phỏng vấn đã được phản hồi, thay đổi, hủy hoặc không còn nhận phản hồi.");
}
