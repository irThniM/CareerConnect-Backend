using System.Globalization;
using System.Text;

namespace CareerConnect.Infrastructure.Ai;

public interface ICandidateAiGenerator
{
    string Model { get; }
    Task<AiReview> GenerateAsync(string jobTitle, AiEvidence[] sources, string language, CancellationToken ct);
}

/// <summary>Creates a reproducible CV review from explicit job requirements and stored evidence.</summary>
public sealed class CandidateAiGenerator : ICandidateAiGenerator
{
    public string Model => "careerconnect-evidence-rules-v1";

    public Task<AiReview> GenerateAsync(string jobTitle, AiEvidence[] sources, string language, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var english = language == "English";
        var skillEvidence = sources.Where(source => source.Source == "cv" && source.Section == "Kỹ năng hồ sơ")
            .Select(source => (Source: source, Skills: source.Text.Split(',', StringSplitOptions.TrimEntries)
                .Select(Normalize).ToHashSet(StringComparer.Ordinal))).ToArray();
        var requirements = sources.Where(source => source.Source == "job" && source.Section == "Kỹ năng yêu cầu")
            .DistinctBy(source => Normalize(source.Text)).Take(6).ToArray();
        var findings = new List<AiFinding>();
        foreach (var required in requirements)
        {
            var skill = Normalize(required.Text);
            var cv = skillEvidence.FirstOrDefault(item => item.Skills.Contains(skill)).Source;
            findings.Add(cv is not null
                ? new("matched", Clip(required.Text), english ? "This skill is listed in your profile." : "Danh sách kỹ năng của bạn có ghi nhận mục này.",
                    [required.Id, cv.Id])
                : new("not_recorded", Clip(required.Text), english ? "The available skill list does not record this requirement." : "Danh sách kỹ năng hiện có chưa ghi nhận yêu cầu này.",
                    [required.Id]));
        }

        if (findings.Count == 0)
        {
            foreach (var source in sources.Where(item => item.Source == "job").Take(3))
                findings.Add(new("not_recorded", Clip(source.Text),
                    english ? "Compare this requirement with a specific project or responsibility in your CV."
                        : "Hãy đối chiếu yêu cầu này với một dự án hoặc nhiệm vụ cụ thể trong CV.",
                    [source.Id]));
        }
        if (findings.Count == 0) throw new InvalidDataException("A CV review requires job evidence.");

        var matched = findings.Count(finding => finding.Status == "matched");
        var summary = requirements.Length == 0
            ? english ? $"Review the quoted requirements for {jobTitle} against your past work."
                : $"Đối chiếu các yêu cầu được trích của vị trí {jobTitle} với kinh nghiệm của bạn."
            : english ? $"Your profile lists {matched}/{requirements.Length} of the skills reviewed for {jobTitle}."
                : $"Hồ sơ của bạn ghi nhận {matched}/{requirements.Length} kỹ năng được đối chiếu cho vị trí {jobTitle}.";
        var suggestions = matched == 0
            ? new[] { english ? "Add relevant projects or skills you can substantiate." : "Bổ sung dự án hoặc kỹ năng liên quan mà bạn có thể minh chứng." }
            : new[] { english ? "Link the recorded skills to specific project outcomes in your CV."
                : "Gắn các kỹ năng đã ghi nhận với kết quả cụ thể trong mục dự án của CV." };
        var citations = findings.SelectMany(finding => finding.EvidenceIds).ToHashSet(StringComparer.Ordinal);
        return Task.FromResult(new AiReview(summary, findings.ToArray(), suggestions,
            sources.Where(source => citations.Contains(source.Id)).ToArray()));
    }

    private static string Normalize(string value)
    {
        var normalized = value.Trim().ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD);
        return string.Concat(normalized.Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark));
    }

    private static string Clip(string text) => text[..Math.Min(text.Length, 200)];
}
