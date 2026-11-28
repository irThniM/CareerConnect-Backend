namespace CareerConnect.Application.Candidates.ResumeImport;

/// <summary>
/// Future configuration only: not bound or registered in DI. Feature flags default off;
/// model names intentionally have no default to prevent choosing/downloading a model silently.
/// Setting a flag does not implement or activate the planned services.
/// </summary>
public sealed class ResumeImportOptions
{
    public const string SectionName = "ResumeImport";

    public bool LocalAnalysisEnabled { get; set; }
    public bool PortraitExtractionEnabled { get; set; }
    public bool AutoApplySinglePortrait { get; set; }
    public string? LocalServiceBaseUrl { get; set; }
    public string? TextModel { get; set; }
    public string? VisionModel { get; set; }
    public int MaxPages { get; set; } = 10;
    public int MaxConcurrentRequests { get; set; } = 1;
}
