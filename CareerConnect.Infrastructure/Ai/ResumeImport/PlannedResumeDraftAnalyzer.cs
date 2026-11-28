using CareerConnect.Application.Candidates.ResumeImport;

namespace CareerConnect.Infrastructure.Ai.ResumeImport;

/// <summary>
/// Explicit dormant skeleton, intentionally not registered in DI or called by upload/reprocess.
/// Replace with a validated local-model adapter later; never manufacture a successful draft.
/// </summary>
public sealed class PlannedResumeDraftAnalyzer : IResumeDraftAnalyzer
{
    public Task<ResumeAnalysisDraft> AnalyzeAsync(
        ResumeAnalysisInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(new ResumeAnalysisDraft(
            input.Source,
            ResumeImportStatuses.Disabled,
            Data: null,
            Evidence: Array.Empty<ResumeFieldEvidence>(),
            Warnings: Array.Empty<ResumeImportWarning>(),
            Message: "Phân tích CV bằng AI local mới có khung, chưa được bật hoặc kết nối model."));
    }
}
