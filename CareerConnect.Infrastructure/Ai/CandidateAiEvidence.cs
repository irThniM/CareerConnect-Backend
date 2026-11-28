using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CareerConnect.Application.Candidates.Models;
using CareerConnect.Domain.Entities;

namespace CareerConnect.Infrastructure.Ai;

public sealed record AiEvidence(string Id, string Source, string Section, string Text);
public sealed record AiFinding(string Status, string Requirement, string Comment, string[] EvidenceIds);
public sealed record AiReview(string Summary, AiFinding[] Findings, string[] Suggestions, AiEvidence[] Sources);

internal static partial class CandidateAiEvidence
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> StopWords = new("viec ung vien voi cho can cua cac trong mot the yeu cau cong hoac noi kinh nghiem va co".Split(' '));

    public static AiEvidence[] Retrieve(CandidateProfile profile, Job job)
    {
        var cv = new List<AiEvidence>();
        var listing = new List<AiEvidence>();
        var details = job.JobProfile;
        foreach (var skill in details.RequiredSkills.OrderBy(skill => skill.SkillId).Take(6))
            Add(listing, "job", "Kỹ năng yêu cầu", skill.Skill.Name, 1);
        Add(listing, "job", "Yêu cầu", details.JobRequirements);
        Add(listing, "job", "Công việc", details.JobDescription);
        Add(listing, "job", "Điều kiện", string.Join(" · ", new[] { details.ExperienceRequired, details.EducationRequired, details.Location, details.WorkMode }.Where(value => !string.IsNullOrWhiteSpace(value))));

        var structured = ReadCv(profile.Resume?.StructuredData);
        Add(cv, "cv", "Kỹ năng hồ sơ", string.Join(", ", profile.Skills.OrderBy(skill => skill.SkillId).Select(skill => skill.Skill.Name)));
        Add(cv, "cv", "Tóm tắt hồ sơ", profile.Summary);
        AddSections(cv, "Kinh nghiệm", structured.WorkExperiences);
        AddSections(cv, "Dự án", structured.Projects);
        AddSections(cv, "Học vấn", structured.Education);
        AddSections(cv, "Chứng chỉ", structured.Certifications);

        // Keep contact information and whole CV files out of reports and their stored citations.
        var privateValues = new[]
        {
            profile.FullName, profile.PhoneNumber, profile.Address, profile.PortfolioUrl,
            structured.ContactEmail, structured.SuggestedFullName, structured.SuggestedPhoneNumber,
            structured.SuggestedPortfolioUrl, profile.User.Email
        }.Where(value => !string.IsNullOrWhiteSpace(value) && value.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var extracted = profile.Resume?.ExtractedText;
        if (!string.IsNullOrWhiteSpace(extracted))
            Add(cv, "cv", "Nội dung trích từ CV", extracted, 70);

        var jobs = listing.Select(item => item with { Text = Redact(item.Text, []) })
            .DistinctBy(item => item.Text).Take(12).ToArray();
        var terms = Tokens(string.Join(" ", jobs.Select(item => item.Text).Prepend(job.Title)));
        var selectedCv = cv.Select(item => item with { Text = Redact(item.Text, privateValues) })
            .Where(item => item.Text.Length >= 2)
            .DistinctBy(item => item.Text)
            .Select(item => new { Item = item, Matches = Tokens(item.Text).Count(terms.Contains) })
            .Where(item => item.Item.Section != "Nội dung trích từ CV" || item.Matches > 0)
            .OrderByDescending(item => item.Item.Section == "Kỹ năng hồ sơ")
            .ThenByDescending(item => item.Matches)
            .ThenBy(item => item.Item.Section == "Nội dung trích từ CV")
            .Take(9)
            .Select((item, index) => item.Item with { Id = $"CV{index + 1}" });
        return jobs.Select((item, index) => item with { Id = $"JOB{index + 1}" })
            .Concat(selectedCv).ToArray();
    }

    private static CandidateResumeStructuredData ReadCv(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return new();
        try { return JsonSerializer.Deserialize<CandidateResumeStructuredData>(value, Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    private static void AddSections(List<AiEvidence> chunks, string label, List<CandidateResumeSectionDto>? sections)
    {
        foreach (var item in (sections ?? []).Take(8))
            Add(chunks, "cv", label, string.Join(" · ", new[] { item.Title, item.Period, item.Description }.Where(part => !string.IsNullOrWhiteSpace(part))));
    }

    private static void Add(List<AiEvidence> chunks, string source, string section, string? value, int limit = 4)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var trimmed = value[..Math.Min(value.Length, 16000)];
        var parts = ChunkPattern().Matches(trimmed).Take(limit);
        foreach (Match part in parts)
        {
            var text = WhiteSpace().Replace(part.Value, " ").Trim(' ', '-', '•');
            if (text.Length > 1) chunks.Add(new("", source, section, text));
        }
    }

    private static string Redact(string content, string?[] privateValues)
    {
        foreach (var value in privateValues)
            content = content.Replace(value!, "[ẩn]", StringComparison.OrdinalIgnoreCase);
        return ContactPattern().Replace(content, "[ẩn]").Trim();
    }

    private static HashSet<string> Tokens(string text)
    {
        var normalized = new string(text.ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD)
            .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark).ToArray());
        return TokenPattern().Matches(normalized).Select(match => match.Value.TrimEnd('.', '-'))
            .Where(term => term.Length >= 2 && !StopWords.Contains(term)).ToHashSet(StringComparer.Ordinal);
    }

    [GeneratedRegex(@"[^\r\n]{1,400}(?=\s|$)|[^\r\n]{1,400}")]
    private static partial Regex ChunkPattern();
    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
    [GeneratedRegex(@"[a-z0-9][a-z0-9+#.-]*")]
    private static partial Regex TokenPattern();
    [GeneratedRegex(@"[\w.+-]+@[\w.-]+\.[a-z]{2,}|(?:https?://|www\.)[^\s]+|(?<!\d)\+?(?:\d[\s().-]?){9,15}(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex ContactPattern();
}
