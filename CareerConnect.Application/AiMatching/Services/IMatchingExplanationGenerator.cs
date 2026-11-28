using CareerConnect.Application.AiMatching.Models;

namespace CareerConnect.Application.AiMatching.Services;

/// <summary>Optional later local-language explanation. Server evidence and ranking stay authoritative.</summary>
public interface IMatchingExplanationGenerator
{
    Task<string> GenerateExplanationAsync(IReadOnlyList<RagEvidenceDto> evidence, CancellationToken cancellationToken = default);
}
