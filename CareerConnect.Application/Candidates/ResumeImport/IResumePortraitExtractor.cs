namespace CareerConnect.Application.Candidates.ResumeImport;

/// <summary>
/// Planned portrait discovery from embedded PDF images, DOCX media or rendered-page crops.
/// The caller owns and disposes Document. Implementations must rewind or buffer as needed,
/// apply file/page/pixel limits and distinguish no portrait from an unavailable extractor.
/// </summary>
public sealed record ResumePortraitInput(
    ResumeSourceRevision Source,
    Stream Document,
    string ContentType);

public interface IResumePortraitExtractor
{
    /// <summary>
    /// Returns preview candidates only. The future apply step must check ownership/revision,
    /// store the selected image separately and then update AvatarUrl. No portrait keeps the
    /// current avatar; multiple/uncertain candidates require a user choice.
    /// </summary>
    Task<ResumePortraitDraft> ExtractAsync(
        ResumePortraitInput input,
        CancellationToken cancellationToken = default);
}
