using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
        if (string.IsNullOrWhiteSpace(text)) return [];
        var input = text.Length <= 4500 ? text : text[..4500];
        if (char.IsHighSurrogate(input[^1])) input = input[..^1];
        var normalized = input.Normalize(NormalizationForm.FormD).Replace('đ', 'd').Replace('Đ', 'D');
        var plain = string.Concat(normalized.Where(character =>
            CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant();
        var counts = new Dictionary<int, int>();
        void Count(string term)
        {
            if (_terms.TryGetValue(term, out var index))
                counts[index] = counts.GetValueOrDefault(index) + 1;
        }

        string? previous = null;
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

        var projected = new double[Dimensions];
        foreach (var (index, count) in counts)
        {
            var weight = (1 + Math.Log(count)) * _model.Weights[index];
            var component = _model.Projection[index];
            for (var dimension = 0; dimension < projected.Length; dimension++)
                projected[dimension] += weight * component[dimension];
        }
        var norm = Math.Sqrt(projected.Sum(value => value * value));
        return norm <= 1e-10 ? [] : projected.Select(value => (float)(value / norm)).ToArray();
    }

    public static Vector? ToVector(float[] values) => values.Length == 0 ? null
        : values.Length == Dimensions && values.All(float.IsFinite) && values.Any(value => value != 0)
            ? new Vector(values) : throw new InvalidDataException("The local embedding has invalid values.");

    private sealed record Model(string Version, int Dimensions, int MinimumSimilarity, string[] Terms, double[] Weights, double[][] Projection);

    [GeneratedRegex(@"[a-z0-9]+(?:\+\+|#)?", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
}
