namespace CareerConnect.Application.Candidates.ResumeImport;

/// <summary>A rendered page supplied by a future bounded PDF/image extraction adapter.</summary>
public sealed record ResumeAnalysisPage(int PageNumber, byte[] ImageBytes, string ContentType);

public sealed record ResumeAnalysisInput(
    ResumeSourceRevision Source,
    string ExtractedText,
    IReadOnlyList<ResumeAnalysisPage> Pages);

/// <summary>
/// Planned local analysis after text/page extraction. No model download, storage write,
/// profile mutation or embedding request belongs in this service. Results remain drafts.
/// </summary>
public interface IResumeDraftAnalyzer
{
    Task<ResumeAnalysisDraft> AnalyzeAsync(
        ResumeAnalysisInput input,
        CancellationToken cancellationToken = default);
}
