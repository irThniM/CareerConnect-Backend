using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CareerConnect.Domain.Entities;
using Pgvector;

namespace CareerConnect.Infrastructure.Ai;

public interface ITextEmbedding
{
    string Version => LocalTextEmbedding.Instance.Version;
    int MinimumSimilarity => LocalTextEmbedding.Instance.MinimumSimilarity;
    Task<float[]> GetEmbeddingAsync(string text, CancellationToken cancellationToken = default);
}

/// <summary>TF-IDF with subword terms projected into a corpus-trained SVD basis.</summary>
public sealed partial class LocalTextEmbedding : ITextEmbedding
{
    public const int Dimensions = 24;
    private static readonly HashSet<string> StopWords = new(
        "a the of and or to in with for from at on is an by as your you we our job demo ung vien cong viec va cac cua cho voi trong can mot tai nay da duoc la tu".Split(' '),
        StringComparer.Ordinal);
    private static readonly Lazy<LocalTextEmbedding> Loaded = new(() => new LocalTextEmbedding());
    private readonly Dictionary<string, int> _terms;
    private readonly Model _model;

    public static LocalTextEmbedding Instance => Loaded.Value;
    public string Version => _model.Version;
    public int MinimumSimilarity => _model.MinimumSimilarity;

    private LocalTextEmbedding()
    {
        using var stream = typeof(LocalTextEmbedding).Assembly.GetManifestResourceStream("CareerConnect.EmbeddingModel")
            ?? throw new InvalidOperationException("Local embedding model is missing.");
        _model = JsonSerializer.Deserialize<Model>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("Local embedding model is empty.");
        if (_model.Dimensions != Dimensions || _model.MinimumSimilarity is < 1 or > 100
            || string.IsNullOrWhiteSpace(_model.Version) || _model.Terms.Length != _model.Weights.Length
            || _model.Projection.Length != _model.Terms.Length || _model.Terms.Length < _model.Dimensions
            || _model.Weights.Any(weight => !double.IsFinite(weight) || weight <= 0)
            || _model.Projection.Any(row => row.Length != _model.Dimensions || row.Any(value => !double.IsFinite(value))))
            throw new InvalidOperationException("Local embedding model has invalid dimensions or weights.");
        _terms = _model.Terms.Select((term, index) => (term, index))
            .ToDictionary(item => item.term, item => item.index, StringComparer.Ordinal);
    }

    public Task<float[]> GetEmbeddingAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Encode(text));
    }

    public float[] Encode(string text)
    {
        var counts = new Dictionary<int, int>();
        string? previous = null;
        CountTerms(text, counts, ref previous);
        return NormalizeProjection(Project(counts));
    }

    private void CountTerms(string text, Dictionary<int, int> counts, ref string? previous)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var input = text.Length <= 4500 ? text : text[..4500];
        if (char.IsHighSurrogate(input[^1])) input = input[..^1];
        var normalized = input.Normalize(NormalizationForm.FormD).Replace('đ', 'd').Replace('Đ', 'D');
        var plain = string.Concat(normalized.Where(character =>
            CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant();
        void Count(string term)
        {
            if (_terms.TryGetValue(term, out var index))
                counts[index] = counts.GetValueOrDefault(index) + 1;
        }

        foreach (Match token in TokenPattern().Matches(plain))
        {
            var word = token.Value;
            if (word.Length is < 2 or > 40 || word.All(char.IsAsciiDigit) || StopWords.Contains(word)) continue;
            Count(word);
            if (previous is not null) Count($"{previous} {word}");
            previous = word;
            var framed = $"^{word}$";
            for (var index = 0; index < framed.Length - 2; index++)
                Count("~" + framed.Substring(index, 3));
        }
    }

    private double[] Project(Dictionary<int, int> counts, Dictionary<int, int>? fullCounts = null)
    {
        var projected = new double[Dimensions];
        foreach (var (index, count) in counts)
        {
            var total = fullCounts?.GetValueOrDefault(index) ?? count;
            var weight = (1 + Math.Log(total)) * _model.Weights[index] * ((double)count / total);
            var component = _model.Projection[index];
            for (var dimension = 0; dimension < projected.Length; dimension++)
                projected[dimension] += weight * component[dimension];
        }
        return projected;
    }

    private static float[] NormalizeProjection(double[] projected)
    {
        var norm = Math.Sqrt(projected.Sum(value => value * value));
        return norm <= 1e-10 ? [] : projected.Select(value => (float)(value / norm)).ToArray();
    }

    public CandidateSimilarityScore ExplainJob(Vector candidate, Vector job, Job listing, CandidateProfile? profile = null)
    {
        var candidateValues = candidate.ToArray();
        var storedJob = job.ToArray();
        var candidateUnit = UnitVector(candidateValues);
        var jobUnit = UnitVector(storedJob);
        var components = jobUnit.Select((value, index) => candidateUnit[index] * value * 100).ToArray();
        var cosine = components.Sum() / 100;
        var percentage = (int)Math.Round(Math.Clamp(cosine * 100, 0, 100));

        var jobFields = TraceFields(EmbeddingSourceText.JobParts(listing), storedJob);
        if (jobFields is null)
        {
            // Older stored vectors may come from a different input snapshot.
            return new(percentage, cosine, "dimensions", components.Chunk(6)
                .Select((group, index) => new SimilarityContribution($"dimensions-{index + 1}", group.Sum())).ToArray());
        }

        var profileFields = profile is null ? null : TraceFields(EmbeddingSourceText.CandidateParts(profile), candidateValues);
        var rows = jobFields.Select(part => new SimilarityContribution(part.Key,
            Dot(part.Vector, candidateUnit) * 100,
            profileFields?.Select(field => new SimilarityContribution(field.Key, Dot(part.Vector, field.Vector) * 100)).ToArray()))
            .ToArray();
        return new(percentage, cosine, "job-fields", rows);
    }

    private (string Key, double[] Vector)[]? TraceFields(EmbeddingPart[] parts, float[] stored)
    {
        var counts = new Dictionary<int, int>();
        string? previous = null;
        var allocatedCounts = parts.Select(part =>
        {
            var local = new Dictionary<int, int>();
            CountTerms(part.Text, local, ref previous);
            foreach (var (term, count) in local)
                counts[term] = counts.GetValueOrDefault(term) + count;
            return (part.Key, Counts: local);
        }).ToArray();
        var projection = Project(counts);
        var reconstructed = NormalizeProjection(projection);
        if (reconstructed.Length != stored.Length ||
            reconstructed.Where((value, index) => Math.Abs(value - stored[index]) > 1e-6).Any())
            return null;

        var projectionNorm = Math.Sqrt(Dot(projection, projection));
        // Split each full TF-IDF weight by occurrences, retaining the whole-document normalization.
        return allocatedCounts.Select(part => (part.Key,
            Project(part.Counts, counts).Select(value => value / projectionNorm).ToArray())).ToArray();
    }

    private static double[] UnitVector(float[] values)
    {
        var norm = Math.Sqrt(values.Sum(value => (double)value * value));
        return values.Select(value => value / norm).ToArray();
    }

    private static double Dot(double[] left, double[] right) => left.Select((value, index) => value * right[index]).Sum();

    public static Vector? ToVector(float[] values) => values.Length == 0 ? null
        : values.Length == Dimensions && values.All(float.IsFinite) && values.Any(value => value != 0)
            ? new Vector(values) : throw new InvalidDataException("The local embedding has invalid values.");

    private sealed record Model(string Version, int Dimensions, int MinimumSimilarity, string[] Terms, double[] Weights, double[][] Projection);

    [GeneratedRegex(@"[a-z0-9]+(?:\+\+|#)?", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
}

public sealed record SimilarityContribution(string Key, double Points, SimilarityContribution[]? ProfileContributions = null);
public sealed record CandidateSimilarityScore(int Percentage, double Cosine, string Breakdown, SimilarityContribution[] Contributions);
