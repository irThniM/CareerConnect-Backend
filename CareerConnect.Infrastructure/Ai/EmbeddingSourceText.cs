using System.Text.Json;
using System.Text.RegularExpressions;
using CareerConnect.Application.Candidates.Models;
using CareerConnect.Domain.Entities;

namespace CareerConnect.Infrastructure.Ai;

public static class EmbeddingSourceText
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Candidate(CandidateProfile profile, string? resumeText = null, CandidateResumeStructuredData? data = null)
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
        var text = Join(title, title, Clip(skills, 700), Clip(profile.Summary, 700),
            Clip(string.Join(" ", sections), 800), Clip(source, 1200));
        return RedactContacts(text, profile.FullName, profile.PhoneNumber, profile.PortfolioUrl, profile.Address);
    }

    public static string Job(Job job) => Job(job.Title, job.Position,
        job.JobProfile.RequiredSkills.OrderBy(skill => skill.SkillId).Select(skill => skill.Skill.Name),
        job.JobProfile.JobRequirements, job.JobProfile.JobDescription, job.JobProfile.ExperienceRequired);

    public static string Job(string title, string position, IEnumerable<string> skills, string? requirements,
        string? description, string? experience)
    {
        var heading = Clip(title, 180);
        return RedactContacts(Join(heading, heading, Clip(position, 180), Clip(string.Join(", ", skills), 700),
            Clip(requirements, 1000), Clip(description, 1200), Clip(experience, 180)));
    }

    private static string Join(params string?[] values) => string.Join(" ", values.Where(value => !string.IsNullOrWhiteSpace(value)));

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
