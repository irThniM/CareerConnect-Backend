using System.Text.Json;
using System.Text.RegularExpressions;
using CareerConnect.Application.Candidates.Models;
using CareerConnect.Domain.Entities;

namespace CareerConnect.Infrastructure.Ai;

internal sealed record EmbeddingPart(string Key, string Text);

public static class EmbeddingSourceText
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Candidate(CandidateProfile profile, string? resumeText = null, CandidateResumeStructuredData? data = null)
    {
        var parts = CandidateParts(profile, resumeText, data);
        return RedactCandidate(Join(parts.Select(part => part.Text).ToArray()), profile);
    }

    internal static EmbeddingPart[] CandidateParts(CandidateProfile profile) =>
        CandidateParts(profile, null, null)
            .Select(part => part with { Text = RedactCandidate(part.Text, profile) }).ToArray();

    private static EmbeddingPart[] CandidateParts(CandidateProfile profile, string? resumeText, CandidateResumeStructuredData? data)
    {
        if (data is null && profile.Resume?.StructuredData is { Length: > 0 } json)
        {
            try { data = JsonSerializer.Deserialize<CandidateResumeStructuredData>(json, Json); }
            catch (JsonException) { /* Older CVs may have malformed optional metadata. */ }
        }
        var sections = new[] { data?.WorkExperiences, data?.Projects, data?.Education }
            .SelectMany(items => items?.Take(3) ?? [])
            .Select(item => Join(item.Title, item.Description));
        var title = Clip(profile.ProfessionalTitle, 180);
        var skills = string.Join(", ", profile.Skills.OrderBy(item => item.SkillId)
            .Select(item => item.Skill?.Name).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().Take(30));
        var source = resumeText ?? profile.Resume?.ExtractedText ?? profile.NormalizedText;
        return [
            new("profile-title", Join(title, title)),
            new("profile-skills", Clip(skills, 700)),
            new("profile-summary", Clip(profile.Summary, 700)),
            new("profile-sections", Clip(string.Join(" ", sections), 800)),
            new("profile-cv", Clip(source, 1200))
        ];
    }

    public static string Job(Job job) => Job(job.Title, job.Position,
        job.JobProfile.RequiredSkills.OrderBy(skill => skill.SkillId).Select(skill => skill.Skill.Name),
        job.JobProfile.JobRequirements, job.JobProfile.JobDescription, job.JobProfile.ExperienceRequired);

    public static string Job(string title, string position, IEnumerable<string> skills, string? requirements,
        string? description, string? experience)
    {
        return RedactContacts(Join(JobParts(title, position, skills, requirements, description, experience)
            .Select(part => part.Text).ToArray()));
    }

    internal static EmbeddingPart[] JobParts(Job job) => JobParts(job.Title, job.Position,
        job.JobProfile.RequiredSkills.OrderBy(skill => skill.SkillId).Select(skill => skill.Skill.Name),
        job.JobProfile.JobRequirements, job.JobProfile.JobDescription, job.JobProfile.ExperienceRequired)
        .Select(part => part with { Text = RedactContacts(part.Text) }).ToArray();

    private static EmbeddingPart[] JobParts(string title, string position, IEnumerable<string> skills,
        string? requirements, string? description, string? experience)
    {
        var heading = Clip(title, 180);
        return [
            new("title", Join(heading, heading, Clip(position, 180))),
            new("skills", Clip(string.Join(", ", skills), 700)),
            new("requirements", Clip(requirements, 1000)),
            new("description", Clip(description, 1200)),
            new("experience", Clip(experience, 180))
        ];
    }

    private static string Join(params string?[] values) => string.Join(" ", values.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static string RedactCandidate(string text, CandidateProfile profile) =>
        RedactContacts(text, profile.FullName, profile.PhoneNumber, profile.PortfolioUrl, profile.Address);

    private static string Clip(string? value, int maximum)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length <= maximum) return text;
        var length = char.IsHighSurrogate(text[maximum - 1]) ? maximum - 1 : maximum;
        return text[..length];
    }

    private static string RedactContacts(string text, params string?[] values)
    {
        foreach (var value in values.Where(value => value is { Length: >= 3 }))
            text = text.Replace(value!, " ", StringComparison.OrdinalIgnoreCase);
        return Regex.Replace(text, @"[\w.+-]+@[\w.-]+\.[a-z]{2,}|(?:https?://|www\.)[^\s]+|(?<!\d)\+?(?:\d[\s().-]?){9,15}(?!\d)",
            " ", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)).Trim();
    }
}
