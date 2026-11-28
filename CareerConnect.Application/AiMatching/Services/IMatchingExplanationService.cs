using CareerConnect.Application.AiMatching.Models;
using CareerConnect.Application.AiMatching.Responses;

namespace CareerConnect.Application.AiMatching.Services;

/// <summary>Planned evidence-backed explanation; existing ranking remains authoritative.</summary>
public interface IMatchingExplanationService
{
    Task<MatchExplanationDto?> GetCandidateJobExplanationAsync(Guid candidateUserId, long jobId, CancellationToken cancellationToken = default);
    // This path is for an existing application belonging to the employer, not global candidate search.
    Task<MatchExplanationDto?> GetAppliedCandidateExplanationAsync(Guid employerUserId, long applicationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RagEvidenceDto>> RetrieveEvidenceAsync(Guid candidateUserId, long jobId, CancellationToken cancellationToken = default);
}
