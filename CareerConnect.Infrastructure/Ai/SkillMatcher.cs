using System.Text.RegularExpressions;
using CareerConnect.Application.AiMatching.Responses;
using static CareerConnect.Infrastructure.Ai.ResumeProcessingService;

namespace CareerConnect.Infrastructure.Ai;

/// <summary>Only explicit skills belong in the numerator. Text similarity is a separate retrieval signal.</summary>
public sealed record SkillComparison(string[] Matched, string[] Missing)
{
    public int Count => Matched.Length + Missing.Length;
    public double Coverage => Count == 0 ? 0 : (double)Matched.Length / Count;

    public MatchExplanationDto Explain(int? similarity) => new()
    {
        SemanticScore = similarity,
        MatchedSkillCount = Count == 0 ? null : Matched.Length,
        RequiredSkillCount = Count == 0 ? null : Count,
        SkillScore = Count == 0 ? null : Math.Round(100m * Matched.Length / Count, MidpointRounding.AwayFromZero),
        MatchedSkills = Matched, MissingSkills = Missing
    };

    // Keep related text-only hits available for exploration, separate from supported matches.
    public bool IsRelatedOnly(int? similarity, int minimum)
    {
        if (Matched.Length == 0) return true;
        if (Matched.All(SkillMatcher.IsGeneral) && Missing.Any(name => !SkillMatcher.IsGeneral(name))) return true;
        // A lone shared tool (e.g. Excel) can occur in unrelated professions. Require corroboration
        // when a usable vector exists and the listing names other skills.
        return Matched.Length == 1 && Count > 1 && similarity < minimum;
    }

    public bool Include(int? similarity, int minimum) => similarity >= minimum || Matched.Length > 0;
}

public static class SkillMatcher
{
    // Preserve the original vocabulary for reconstructing v1-v3 paid report fingerprints.
    internal static readonly SkillDefinition[] Definitions =
    [
        .. BuiltInSkills.Select(item => item.Name switch
        {
            "REST API" => item with { Aliases = [.. item.Aliases, "REST APIs", "RESTful APIs"] },
            "React" => item with { Aliases = [.. item.Aliases, "ReactJS"] },
            _ => item
        }),
        new("Docker", "Công nghệ thông tin", []),
        new("C++", "Công nghệ thông tin", []),
        new("MySQL", "Công nghệ thông tin", []),
        new("SQL", "Công nghệ thông tin", []),
        new("MongoDB", "Công nghệ thông tin", []),
        new("Spring Boot", "Công nghệ thông tin", []),
        new("Kotlin", "Công nghệ thông tin", []),
        new("Swift", "Công nghệ thông tin", []),
        new("PHP", "Công nghệ thông tin", []),
        new("Angular", "Công nghệ thông tin", []),
        new("Redis", "Công nghệ thông tin", []),
        new("Figma", "Thiết kế và sáng tạo", [])
    ];

    private static readonly Dictionary<string, string> Aliases = Definitions
        .SelectMany(skill => skill.Aliases.Append(skill.Name)
            .Where(alias => alias != "ASP.NET" && alias != "Automation")
            .Select(alias => (Key: Key(alias), skill.Name)))
        .DistinctBy(pair => pair.Key).ToDictionary(pair => pair.Key, pair => pair.Name);
    private static readonly HashSet<string> General = Definitions
        .Where(skill => skill.Category is "Kỹ năng chung" or "Ngoại ngữ").Select(skill => skill.Name).ToHashSet();
    private static readonly Regex Vocabulary = new(
        @"(?<![\p{L}\p{N}])(?:" + string.Join("|", Aliases.Keys.OrderByDescending(key => key.Length).Select(Regex.Escape))
        + @")(?![\p{L}\p{N}])", RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex Negative = new(
        @"\b(?:chua|khong|thieu|no|not|without|never|lack of)\s+(?:(?:co|biet|tung|su dung|dung|can|yeu cau|kinh nghiem|lam viec|voi|ve|thanh thao|experience|using|in|with|required|used|knowledge|of)\s+)*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
    private static string Key(string value) => Regex.Replace(CandidateAiGenerator.Normalize(value), @"\s+", " ");
    internal static bool IsGeneral(string name) => General.Contains(name);
    internal static bool IsKnown(string name) => Aliases.ContainsKey(Key(name));
    internal static string Label(string name) => Aliases.GetValueOrDefault(Key(name), name.Trim());

    private static bool Affirmative(string text, Match match) =>
        !Negative.IsMatch(text.AsSpan(Math.Max(0, match.Index - 100), Math.Min(100, match.Index)));

    internal static bool ContainsLabel(string text, string label)
    {
        var input = Key(text);
        var matches = Regex.Matches(input, @"(?<![\p{L}\p{N}])" + Regex.Escape(Key(label)) + @"(?![\p{L}\p{N}])",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        return matches.Any(match => Affirmative(input, match));
    }

    internal static bool IsSkillList(string text)
    {
        var remainder = Vocabulary.Replace(Key(text), " ");
        return Regex.IsMatch(remainder, @"^(?:(?:biet|su dung|ky nang|nam vung|knows?|knowledge of|va|and|hoac|or)\b|[\s,;:/&•+.-])+$");
    }

    internal static string[] Read(string text)
    {
        var input = Key(text);
        return Vocabulary.Matches(input).Where(match => Affirmative(input, match))
            .Select(match => Aliases[match.Value]).Distinct().ToArray();
    }

    internal static string[] Names(AiEvidence item) => item.Section switch
    {
        "Kỹ năng yêu cầu" => [Label(item.Text)],
        "Kỹ năng hồ sơ" or "Kỹ năng trong CV" => item.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Label).ToArray(),
        _ => Read(item.Text)
    };

    internal static bool IsCvEvidence(AiEvidence item) =>
        item.Source == "cv" && item.Section is not ("Khu vực" or "Vị trí công việc");

    public static string[] Requirements(IEnumerable<string> tags, string? text) =>
        Skills(CandidateAiEvidence.JobSkills(tags, text));

    public static string[] Profile(IEnumerable<string> tags, string? summary, string? structured, string? extracted) =>
        Skills(CandidateAiEvidence.ProfileSkills(tags, summary, structured, extracted));

    // Return only job-relevant labels by section, never snippets, contacts or file links.
    public static (SkillComparison Skills, string[] WorkSkills, string[] ProjectSkills) Preview(
        string[] required, IEnumerable<string> tags, string? summary, string? structured, string? extracted)
    {
        var sources = CandidateAiEvidence.ProfileSkills(tags, summary, structured, extracted);
        var skills = Compare(required, Skills(sources));
        string[] InSection(string section) => skills.Matched.Intersect(
            Skills(sources.Where(item => item.Section == section)), StringComparer.OrdinalIgnoreCase).ToArray();
        return (skills, InSection("Kinh nghiệm"), InSection("Dự án"));
    }

    internal static string[] Skills(IEnumerable<AiEvidence> sources) =>
        sources.SelectMany(Names).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public static SkillComparison Compare(IEnumerable<string> required, IEnumerable<string> available)
    {
        var known = available.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = required.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(names.Where(known.Contains).ToArray(), names.Where(name => !known.Contains(name)).ToArray());
    }

    public static int? Similarity(double? distance) => distance is double value && double.IsFinite(value)
        ? (int)Math.Round(Math.Clamp(1 - value, 0, 1) * 100) : null;
}
