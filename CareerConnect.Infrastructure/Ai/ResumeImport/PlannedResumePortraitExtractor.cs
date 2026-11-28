using CareerConnect.Application.Candidates.ResumeImport;

namespace CareerConnect.Infrastructure.Ai.ResumeImport;

/// <summary>
/// Explicit dormant skeleton. Does not read/dispose the document, render pages, detect faces,
/// upload files or change AvatarUrl. Disabled must not be mistaken for "CV has no portrait".
/// </summary>
public sealed class PlannedResumePortraitExtractor : IResumePortraitExtractor
{
    public Task<ResumePortraitDraft> ExtractAsync(
        ResumePortraitInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(new ResumePortraitDraft(
            input.Source,
            ResumeImportStatuses.Disabled,
            ResumePortraitSelections.NotProcessed,
            Candidates: Array.Empty<ResumePortraitCandidate>(),
            Warnings: Array.Empty<ResumeImportWarning>(),
            Message: "Lấy ảnh chân dung từ CV mới có khung; chưa phân tích ảnh hoặc thay avatar."));
    }
}
