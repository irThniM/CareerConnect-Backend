using CareerConnect.Application.Candidates.Services;

namespace CareerConnect.Application.Candidates.ResumeImport;

/// <summary>Stable stage names for the future API. No import endpoint is exposed yet.</summary>
public static class ResumeImportStatuses
{
    public const string Planned = "planned";
    public const string Disabled = "disabled";
    public const string Pending = "pending";
    public const string Processing = "processing";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

/// <summary>
/// Identifies the exact stored CV that produced a draft. Implementations must recheck
/// ownership and these values against the database before applying or uploading an avatar.
/// A ResumeId alone is insufficient because replacing a CV can retain the same row.
/// </summary>
public sealed record ResumeSourceRevision(
    long CandidateProfileId,
    long ResumeId,
    string StoragePublicId,
    DateTime ResumeUpdatedAt);

/// <summary>Normalized [0,1] page coordinates, top-left origin; validate bounds before cropping.</summary>
public sealed record ResumePageBounds(double X, double Y, double Width, double Height);

/// <summary>PageNumber is one-based when known, otherwise null (for example DOCX/text extraction).</summary>
public sealed record ResumeFieldEvidence(
    string FieldPath,
    int? PageNumber,
    string Quote,
    ResumePageBounds? Bounds = null);

public sealed record ResumeImportWarning(string Code, string Message, string? FieldPath = null);

/// <summary>
/// Untrusted extraction suggestions, never an instruction to write profile data.
/// Data deliberately reuses the current processing contract to avoid replacing the
/// active upload pipeline. Evidence and validation must precede adaptation/application.
/// </summary>
public sealed record ResumeAnalysisDraft(
    ResumeSourceRevision Source,
    string Status,
    ResumeProcessingResult? Data,
    IReadOnlyList<ResumeFieldEvidence> Evidence,
    IReadOnlyList<ResumeImportWarning> Warnings,
    string? Message = null)
{
    /// <summary>CV contact information only; never changes User.Email or account verification.</summary>
    public string? CvEmail { get; init; }

    public string? ProfessionalTitle { get; init; }

    /// <summary>Untrusted portfolio/GitHub URL; validate scheme before displaying or applying.</summary>
    public string? PortfolioUrl { get; init; }
}

/// <summary>
/// Future apply guard, populated using the authenticated request context, not a client-supplied
/// user identity. Applying a draft must recheck the owner, CV revision and profile version in
/// the database and preserve user-confirmed edits during reprocessing. No writer exists yet.
/// </summary>
public sealed record ResumeImportApplyContext(
    Guid AuthenticatedCandidateUserId,
    ResumeSourceRevision ExpectedSource,
    DateTime ExpectedProfileUpdatedAt,
    bool PreserveUserEdits = true);
