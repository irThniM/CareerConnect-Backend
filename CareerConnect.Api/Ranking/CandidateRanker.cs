using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CareerConnect.Api.Ranking;

public sealed class CandidateRanker
{
    private const int FeatureVersion = 1;
    private const string ModelResource = "CareerConnect.Api.Ranking.candidate-ranker.json";
    private static readonly Regex TokenPattern = new(@"[a-z0-9]+(?:\+\+|#)?", RegexOptions.CultureInvariant);
    public static CandidateRanker Instance { get; } = new();

    private readonly double _skillWeight;
    private readonly double _titleWeight;

    private CandidateRanker()
    {
        using var resource = typeof(CandidateRanker).Assembly.GetManifestResourceStream(ModelResource)
            ?? throw new InvalidOperationException("Missing candidate ranking model.");
        var model = JsonSerializer.Deserialize<Model>(resource, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (model is not { FeatureVersion: FeatureVersion, Weights: not null }
            || model.Weights.Count != 2
            || !model.Weights.TryGetValue("skillCoverage", out _skillWeight)
            || !model.Weights.TryGetValue("titleOverlap", out _titleWeight)
            || !double.IsFinite(_skillWeight) || !double.IsFinite(_titleWeight))
            throw new InvalidOperationException("Invalid candidate ranking model.");
    }

    private sealed record Model(int FeatureVersion, Dictionary<string, double> Weights);

    public static HashSet<string> TitleTokens(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var normalized = value.ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD);
        var plain = string.Concat(normalized.Where(character =>
            CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark));
        return TokenPattern.Matches(plain).Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
    }

    public double Score(int matchingSkills, int requiredSkills, IReadOnlySet<string> jobTitle, string? profileTitle)
    {
        var coverage = requiredSkills > 0 ? (double)matchingSkills / requiredSkills : 0;
        var profileTokens = TitleTokens(profileTitle);
        var intersection = profileTokens.Count(jobTitle.Contains);
        var union = profileTokens.Count + jobTitle.Count - intersection;
        var titleOverlap = union > 0 ? (double)intersection / union : 0;
        return coverage * _skillWeight + titleOverlap * _titleWeight;
    }
}
