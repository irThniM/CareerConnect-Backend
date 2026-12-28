using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CareerConnect.Application.Candidates.Models;
using CareerConnect.Domain.Entities;

namespace CareerConnect.Infrastructure.Ai;

public sealed record AiEvidence(string Id, string Source, string Section, string Text);
public sealed record AiFinding(string Status, string Requirement, string Comment, string[] EvidenceIds,
    string Kind = "requirement", string[]? Recorded = null, string[]? ToReview = null);
public sealed record SkillSource(string Name, string SourceId, bool Supported);
public sealed record AiReview(string Summary, AiFinding[] Findings, string[] Suggestions, AiEvidence[] Sources, SkillComparison? Skills = null, SkillSource[]? SkillSources = null);

internal static partial class CandidateAiEvidence
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> StopWords = new("viec ung vien voi cho can cua cac trong mot the yeu cau cong hoac noi kinh nghiem va co".Split(' '));

    internal static List<AiEvidence> JobSkills(IEnumerable<string> tags, string? requirements)
    {
        var items = new List<AiEvidence>();
        foreach (var tag in tags.Where(name => !string.IsNullOrWhiteSpace(name)).Order(StringComparer.OrdinalIgnoreCase))
            items.Add(new("", "job", "Kỹ năng yêu cầu", tag.Trim()));
        var lines = new List<AiEvidence>();
        Add(lines, "job", "Yêu cầu", requirements, 100);
        var tagged = items.Select(item => SkillMatcher.Label(item.Text)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            // A plain list repeats many catalog tags. Keep each skill once, preserving prose and alternatives.
            var parts = line.Text.TrimEnd('.').Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length > 1 && parts.All(part => tagged.Contains(SkillMatcher.Label(part)))) continue;
            items.Add(line);
        }
        return items.Select(item => item with { Text = Redact(item.Text, []) })
            .Where(item => item.Text.Length > 0 && item.Text != "[ẩn]")
            .DistinctBy(item => item.Text, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static List<AiEvidence> ProfileSkills(IEnumerable<string> tags, string? summary, string? structuredData, string? extracted)
    {
        var data = ReadCv(structuredData);
        var items = new List<AiEvidence>();
        foreach (var tag in tags.Where(name => !string.IsNullOrWhiteSpace(name)).Order(StringComparer.OrdinalIgnoreCase))
            items.Add(new("", "cv", "Kỹ năng hồ sơ", tag.Trim()));
        Add(items, "cv", "Tóm tắt hồ sơ", summary);
        AddSections(items, "Kinh nghiệm", data.WorkExperiences);
        AddSections(items, "Dự án", data.Projects);
        AddSections(items, "Học vấn", data.Education);
        AddSections(items, "Chứng chỉ", data.Certifications);
        foreach (var language in data.Languages ?? [])
            Add(items, "cv", "Ngoại ngữ", language, 1);
        // Prefer source text over skills inferred by an older importer.
        if (string.IsNullOrWhiteSpace(extracted))
        {
            foreach (var skill in data.ExtractedSkills ?? [])
                Add(items, "cv", "Kỹ năng trong CV", skill.Name, 1);
        }
        else Add(items, "cv", "Nội dung trích từ CV", extracted, 500);
        return items.Select(item => item with { Text = RemoveContacts(item.Text) })
            .Where(item => item.Text.Length > 0 && item.Text != "[ẩn]")
            .DistinctBy(item => item.Text, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static AiEvidence[] Retrieve(CandidateProfile profile, Job job, int version = 4)
    {
        if (version < 4) return LegacyRetrieve(profile, job, version);
        var details = job.JobProfile;
        var listing = JobSkills(details.RequiredSkills.Select(skill => skill.Skill.Name), details.JobRequirements);
        var cv = ProfileSkills(profile.Skills.Select(skill => skill.Skill.Name), profile.Summary,
            profile.Resume?.StructuredData, profile.Resume?.ExtractedText);
        var structured = ReadCv(profile.Resume?.StructuredData);
        var privateValues = PrivateValues(profile, structured);
        return WithContext(profile, job, structured, privateValues,
            listing.Select(item => item with { Text = Redact(item.Text, []) }),
            cv.Select(item => item with { Text = Redact(item.Text, privateValues) })
                .Where(item => item.Text.Length > 0 && item.Text != "[ẩn]"), version);
    }

    // Preserve the original chunk ordering and limits solely for detecting previous purchases.
    private static AiEvidence[] LegacyRetrieve(CandidateProfile profile, Job job, int version)
    {
        var cv = new List<AiEvidence>();
        var listing = new List<AiEvidence>();
        var details = job.JobProfile;
        foreach (var skill in details.RequiredSkills.OrderBy(skill => skill.SkillId).Take(version >= 3 ? 24 : 6))
            Add(listing, "job", "Kỹ năng yêu cầu", skill.Skill.Name, 1);
        Add(listing, "job", "Yêu cầu", details.JobRequirements, version >= 3 ? 30 : 4);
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
        var privateValues = PrivateValues(profile, structured);

        var extracted = profile.Resume?.ExtractedText;
        if (!string.IsNullOrWhiteSpace(extracted))
            Add(cv, "cv", "Nội dung trích từ CV", extracted, 70);

        var jobs = listing.Select(item => item with { Text = Redact(item.Text, []) })
            .DistinctBy(item => item.Text).Take(version >= 3 ? 60 : 12).ToArray();
        var terms = Tokens(string.Join(" ", jobs.Select(item => item.Text).Prepend(job.Title)));
        var requiredSkills = version == 1 ? new HashSet<string>() : jobs
            .Where(item => item.Section is "Yêu cầu" or "Kỹ năng yêu cầu")
            .SelectMany(item => ResumeProcessingService.ReadKnownSkillNames(item.Text)).ToHashSet();
        var rankedCv = cv.Select(item => item with { Text = version >= 3
                ? OcrEmailPattern().Replace(Redact(item.Text, privateValues), "[ẩn]") : Redact(item.Text, privateValues) })
            .Where(item => item.Text.Length >= 2)
            .DistinctBy(item => item.Text)
            .Select(item => new
            {
                Item = item,
                Matches = Tokens(item.Text).Count(terms.Contains),
                SkillMatches = requiredSkills.Count == 0 ? 0 :
                    ResumeProcessingService.ReadKnownSkillNames(item.Text).Count(requiredSkills.Contains)
            })
            .Where(item => item.Item.Section != "Nội dung trích từ CV" || item.Matches > 0 || item.SkillMatches > 0)
            .OrderByDescending(item => item.Item.Section == "Kỹ năng hồ sơ")
            .ThenByDescending(item => item.SkillMatches)
            .ThenByDescending(item => item.Matches)
            .ThenBy(item => item.Item.Section == "Nội dung trích từ CV").Select(item => item.Item).ToArray();
        var selectedCv = rankedCv.Take(version >= 3 ? 22 : 9);
        if (version >= 3)
        {
            selectedCv = selectedCv.Concat(rankedCv.Where(item => item.Section == "Học vấn").Take(2))
                .Concat(rankedCv.Where(item => item.Section == "Kinh nghiệm").Take(2)).Distinct();
        }
        return WithContext(profile, job, structured, privateValues, jobs, selectedCv, version);
    }

    private static string?[] PrivateValues(CandidateProfile profile, CandidateResumeStructuredData structured) =>
        new[]
        {
            profile.FullName, profile.PhoneNumber, profile.Address, profile.PortfolioUrl,
            structured.ContactEmail, structured.SuggestedFullName, structured.SuggestedPhoneNumber,
            structured.SuggestedPortfolioUrl, profile.User.Email
        }.Where(value => !string.IsNullOrWhiteSpace(value) && value.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static AiEvidence[] WithContext(CandidateProfile profile, Job job, CandidateResumeStructuredData structured,
        string?[] privateValues, IEnumerable<AiEvidence> jobs, IEnumerable<AiEvidence> selectedCv, int version)
    {
        var context = new List<AiEvidence>();
        var details = job.JobProfile;
        if (version >= 3)
        {
            Add(context, "job", "Vị trí công việc", string.IsNullOrWhiteSpace(job.Position) ? job.Title : job.Position, 1);
            var profileTitle = string.IsNullOrWhiteSpace(profile.ProfessionalTitle)
                ? structured.SuggestedProfessionalTitle : profile.ProfessionalTitle;
            if (!string.IsNullOrWhiteSpace(profileTitle))
                Add(context, "cv", "Vị trí công việc", Redact(profileTitle, privateValues), 1);
            Add(context, "job", "Khu vực", CandidateAiContext.Region(details.Location, version < 4), 1);
            Add(context, "cv", "Khu vực", CandidateAiContext.Region(profile.Address, version < 4), 1);
            Add(context, "job", "Hình thức làm việc", details.WorkMode, 1);
            Add(context, "job", "Loại hình việc làm", details.EmploymentType, 1);
            Add(context, "job", "Kinh nghiệm yêu cầu", details.ExperienceRequired, 1);
            Add(context, "job", "Trình độ yêu cầu", details.EducationRequired, 1);
        }
        return jobs.Concat(context.Where(item => item.Source == "job"))
            .Select((item, index) => item with { Id = $"JOB{index + 1}" })
            .Concat(selectedCv.Concat(context.Where(item => item.Source == "cv"))
                .Select((item, index) => item with { Id = $"CV{index + 1}" })).ToArray();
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

    internal static string RemoveContacts(string text) => OcrEmailPattern().Replace(Redact(text, []), "[ẩn]");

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
    [GeneratedRegex(@"[\w.+-]+\(đ[\w.-]+\.[a-z]{2,}", RegexOptions.IgnoreCase)]
    private static partial Regex OcrEmailPattern();
}
