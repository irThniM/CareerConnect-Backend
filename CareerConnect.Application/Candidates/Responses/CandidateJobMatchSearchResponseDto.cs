using CareerConnect.Application.Jobs.Responses;

namespace CareerConnect.Application.Candidates.Responses;

public sealed class CandidateJobMatchSearchResponseDto
{
    public bool IsProfileReady { get; init; }
    public JobSearchResponseDto? Results { get; init; }
}
