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
    public string Model => "careerconnect-evidence-rules-v3";

    public Task<AiReview> GenerateAsync(string jobTitle, AiEvidence[] sources, string language, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var english = language == "English";
        var cv = sources.Where(source => source.Source == "cv" && source.Section is not ("Khu vực" or "Vị trí công việc"))
            .OrderBy(source => source.Section == "Kỹ năng hồ sơ")
            .Select(source => (Source: source, Skills: ResumeProcessingService.ReadKnownSkillNames(source.Text)))
            .ToArray();
        var describedRequirements = sources.Where(item => item.Source == "job" && item.Section == "Yêu cầu").ToArray();
        var describedSkills = describedRequirements.SelectMany(item => ResumeProcessingService.ReadKnownSkillNames(item.Text)).ToHashSet();
        var requirements = sources.Where(source => source.Source == "job" && source.Section == "Kỹ năng yêu cầu")
            .DistinctBy(source => Normalize(source.Text))
            .Where(source => !ResumeProcessingService.ReadKnownSkillNames(source.Text).Any(describedSkills.Contains));
        var findings = new List<AiFinding>();
        foreach (var required in requirements)
        {
            var skill = Normalize(required.Text);
            var canonical = ResumeProcessingService.ReadKnownSkillNames(required.Text);
            var evidence = cv.FirstOrDefault(item =>
                item.Skills.Intersect(canonical).Any() ||
                item.Source.Section == "Kỹ năng hồ sơ" &&
                item.Source.Text.Split(',', StringSplitOptions.TrimEntries).Any(value => Normalize(value) == skill)).Source;
            findings.Add(evidence is not null
                ? new("matched", Clip(required.Text), english ? "The cited profile or CV excerpt mentions this skill." : "Đoạn trích từ hồ sơ hoặc CV có ghi nhận kỹ năng này.",
                    [required.Id, evidence.Id], Recorded: [required.Text], ToReview: [])
                : new("not_recorded", Clip(required.Text), english ? "The available skill list does not record this requirement." : "Danh sách kỹ năng hiện có chưa ghi nhận yêu cầu này.",
                    [required.Id], Recorded: [], ToReview: [required.Text]));
        }

        if (describedRequirements.Length > 0 || findings.Count == 0)
        {
            foreach (var source in (describedRequirements.Length == 0
                ? sources.Where(item => item.Source == "job" && item.Section == "Công việc").Take(4) : describedRequirements))
            {
                var skills = ResumeProcessingService.ReadKnownSkillNames(source.Text);
                var cited = skills.Select(skill =>
                    (Skill: skill, Evidence: cv.FirstOrDefault(item => item.Skills.Contains(skill)).Source))
                    .Where(item => item.Evidence is not null).ToArray();
                var recorded = cited.Select(item => item.Skill).ToArray();
                var unrecorded = skills.Except(recorded).ToList();
                var standalone = skills.Length == 1 && Normalize(source.Text.TrimEnd('.')) == Normalize(skills[0]);
                var normalized = Normalize(source.Text);
                if (System.Text.RegularExpressions.Regex.Match(source.Text, @"\b\d+\s*(năm|tháng|years?|months?)\b",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } duration)
                    unrecorded.Add(english ? $"Evidence of the stated duration ({duration.Value})"
                        : $"Dẫn chứng về thời gian kinh nghiệm ({duration.Value})");
                if (normalized.Contains("thiet ke co so du lieu") || normalized.Contains("database design"))
                    unrecorded.Add(english ? "Database-design project or experience" : "Dự án hoặc kinh nghiệm thiết kế cơ sở dữ liệu");
                if (normalized.Contains("doc hieu") && normalized.Contains("tieng anh"))
                    unrecorded.Add(english ? "Reading technical documentation in English" : "Khả năng đọc hiểu tài liệu kỹ thuật tiếng Anh");
                if (!standalone && unrecorded.Count == 0)
                    unrecorded.Add(english ? "Scope and other conditions in the original requirement" : "Phạm vi sử dụng và các điều kiện trong yêu cầu gốc");

                if (normalized.Contains("co so du lieu quan he tuong duong"))
                {
                    unrecorded.Remove("PostgreSQL");
                    unrecorded.Add(english ? "Experience with PostgreSQL or an equivalent relational database" : "Kinh nghiệm với PostgreSQL hoặc cơ sở dữ liệu quan hệ tương đương");
                }
                var status = cited.Length == 0 ? "not_recorded" : standalone ? "matched" : "partial";
                findings.Add(new(status, source.Text, "",
                    [source.Id, .. cited.Select(item => item.Evidence!.Id).Distinct()],
                    Recorded: recorded, ToReview: unrecorded.ToArray()));
            }
        }
        findings.AddRange(CandidateAiContext.Compare(sources, english));
        if (findings.Count == 0) throw new InvalidDataException("A CV review requires job evidence.");

        var matched = findings.Count(finding => finding.Status == "matched");
        var partial = findings.Count(finding => finding.Status == "partial");
        var summary = english ? $"CV and profile review for {jobTitle}." : $"Đối chiếu CV và hồ sơ với vị trí {jobTitle}.";
        var suggestions = matched + partial == 0
            ? new[] { english ? "Add relevant projects or skills you can substantiate." : "Bổ sung dự án hoặc kỹ năng liên quan mà bạn có thể minh chứng." }
            : new[] { english ? "Link the recorded skills to specific project outcomes in your CV."
                : "Gắn các kỹ năng đã ghi nhận với kết quả cụ thể trong mục dự án của CV." };
        var citations = findings.SelectMany(finding => finding.EvidenceIds).ToHashSet(StringComparer.Ordinal);
        return Task.FromResult(new AiReview(summary, findings.ToArray(), suggestions,
            sources.Where(source => citations.Contains(source.Id)).ToArray()));
    }

    internal static string Normalize(string value)
    {
        var normalized = value.Trim().ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD);
        return string.Concat(normalized.Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark));
    }

    private static string Clip(string text) => text[..Math.Min(text.Length, 200)];
}
