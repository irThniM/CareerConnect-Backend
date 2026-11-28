using System.Text.Json.Serialization;

namespace CareerConnect.Application.Candidates.ResumeImport;

public static class ResumePortraitSelections
{
    public const string NotProcessed = "not_processed";
    public const string None = "none";
    public const string Single = "single";
    public const string Multiple = "multiple";
    public const string Failed = "failed";
}

public static class ResumePortraitSourceKinds
{
    public const string PdfEmbedded = "pdf_embedded";
    public const string DocxMedia = "docx_media";
    public const string PageCrop = "page_crop";
}

/// <summary>
/// Internal image artifact. Validate content/signature, dimensions, size and crop bounds before
/// preview/storage; do not serialize ImageBytes in a profile response. The future API should
/// return an authorized preview URL instead. A candidate is not yet the user's avatar.
/// PageNumber is one-based when known, otherwise null (for example DOCX media); reject
/// non-positive page numbers during validation.
/// </summary>
public sealed record ResumePortraitCandidate(
    string CandidateId,
    string SourceKind,
    int? PageNumber,
    ResumePageBounds? Bounds,
    [property: JsonIgnore] byte[] ImageBytes,
    string ContentType,
    int Width,
    int Height);

public sealed record ResumePortraitDraft(
    ResumeSourceRevision Source,
    string Status,
    string Selection,
    IReadOnlyList<ResumePortraitCandidate> Candidates,
    IReadOnlyList<ResumeImportWarning> Warnings,
    string? Message = null);
