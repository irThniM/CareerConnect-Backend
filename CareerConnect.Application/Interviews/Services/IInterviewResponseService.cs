using CareerConnect.Application.Interviews.Requests;
using CareerConnect.Application.Interviews.Responses;

namespace CareerConnect.Application.Interviews.Services;

public interface IInterviewResponseService
{
    Task<InterviewScheduleDto> RespondAsync(
        Guid candidateUserId,
        long interviewId,
        RespondInterviewRequestDto request,
        CancellationToken cancellationToken = default);
}
