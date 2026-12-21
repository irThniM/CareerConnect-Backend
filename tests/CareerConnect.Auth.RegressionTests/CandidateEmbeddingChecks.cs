using System.Data.Common;
using System.Reflection;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Ai;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Pgvector;

internal static class CandidateEmbeddingChecks
{
    public static async Task RunAsync()
    {
        CheckSimilarityContributions();
        foreach (var current in new[] { false, true })
        {
            var writes = new EmbeddingWrite(current ? 1 : 0);
            await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql("Host=offline.invalid;Database=unused;Username=unused;Password=unused", provider => provider.UseVector())
                .AddInterceptors(writes, new SuppressConnections(), new ForbidSave()).Options);
            var profile = new CandidateProfile
            {
                Id = 12, UserId = Guid.NewGuid(), FullName = "Offline candidate",
                UpdatedAt = new DateTime(2026, 11, 14, 1, 0, 0, DateTimeKind.Utc),
                NormalizedText = "Old profile content"
            };
            var services = new NoExternalServices();
            var controller = new CandidateProfileController(context, services, services, services, services,
                NullLogger<CandidateProfileController>.Instance);
            var store = typeof(CandidateProfileController).GetMethod("TryStoreCandidateEmbeddingAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var vector = new Vector(LocalTextEmbedding.Instance.Encode("C# SQL Server"));
            var saved = await (Task<bool>)store.Invoke(controller, [profile, vector, CancellationToken.None])!;
            Check(saved == current && (current
                    ? ReferenceEquals(profile.LocalEmbedding, vector) && profile.LocalEmbeddingVersion == LocalTextEmbedding.Instance.Version
                    : profile.LocalEmbedding is null && profile.LocalEmbeddingVersion is null),
                current ? "Embedding generated for the current profile can be retained."
                    : "An embedding generated before a concurrent profile change is discarded, including from the response snapshot.");
            var where = writes.Sql[(writes.Sql.IndexOf("WHERE", StringComparison.Ordinal))..];
            Check(writes.Count == 1 && where.Contains("\"Id\"", StringComparison.Ordinal)
                && where.Contains("\"UserId\"", StringComparison.Ordinal)
                && where.Contains("\"UpdatedAt\"", StringComparison.Ordinal)
                && where.Contains("\"NormalizedText\"", StringComparison.Ordinal),
                "The real Npgsql embedding write checks both ownership and the profile version/content in its atomic predicate.");
        }
    }

    private static void CheckSimilarityContributions()
    {
        var encoder = LocalTextEmbedding.Instance;
        var job = new Job
        {
            Title = "Backend Developer C#",
            Position = "Lập trình viên Backend",
            JobProfile = new JobProfile
            {
                JobRequirements = "Biết C# và REST API, có kinh nghiệm dùng PostgreSQL.",
                JobDescription = "Phát triển REST API và kiểm thử các dịch vụ bằng C#.",
                ExperienceRequired = "Một năm kinh nghiệm"
            }
        };
        var profile = new CandidateProfile
        {
            ProfessionalTitle = "Lập trình viên",
            Summary = "Dự án dùng C# và REST API",
            NormalizedText = "Dự án TMDB"
        };
        var candidate = new Vector(encoder.Encode(EmbeddingSourceText.Candidate(profile)));
        var stored = new Vector(encoder.Encode(EmbeddingSourceText.Job(job)));
        var explained = encoder.ExplainJob(candidate, stored, job, profile);
        Check(explained.Breakdown == "job-fields"
            && explained.Contributions.Single(item => item.Key == "skills").Points == 0
            && explained.Contributions.Single(item => item.Key == "requirements").Points != 0
            && Math.Abs(explained.Contributions.Sum(item => item.Points) - explained.Cosine * 100) < 0.00001
            && explained.Percentage == (int)Math.Round(Math.Clamp(explained.Cosine * 100, 0, 100)),
            "Job-field contributions preserve the full TF-IDF normalization and sum to the recommendation score before rounding.");
        var description = explained.Contributions.Single(item => item.Key == "description");
        Check(description.ProfileContributions is { Length: 5 } profileParts
            && profileParts.Single(item => item.Key == "profile-skills").Points == 0
            && profileParts.Single(item => item.Key == "profile-summary").Points != 0
            && Math.Abs(profileParts.Sum(item => item.Points) - description.Points) < 0.00001,
            "Each job field can be traced to contributions from the actual profile fields.");
        profile.Summary = "Kế toán và hóa đơn";
        Check(encoder.ExplainJob(candidate, stored, job, profile).Contributions.All(item => item.ProfileContributions is null),
            "A stale CV vector is not attributed to profile text that did not produce it.");
        job.JobProfile.JobDescription = "Sắp xếp công việc tại cửa hàng, bán hàng và tiếp nhận đặt chỗ.";
        var fallback = encoder.ExplainJob(candidate, stored, job);
        Check(fallback.Breakdown == "dimensions" && fallback.Contributions.Length == 4
            && Math.Abs(fallback.Contributions.Sum(item => item.Points) - explained.Cosine * 100) < 0.00001
            && explained.Percentage == fallback.Percentage,
            "An older job vector retains its original score and reports contributions by dimension instead of misattributing them to new text.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    private sealed class SuppressConnections : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class EmbeddingWrite(int affectedRows) : DbCommandInterceptor
    {
        public string Sql = "";
        public int Count;
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Sql = command.CommandText;
            Count++;
            if (!Sql.StartsWith("UPDATE candidate_profiles", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected offline embedding command.");
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(affectedRows));
        }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No database read is expected in the embedding write check.");
    }

    private sealed class ForbidSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Embedding writes must not save a stale tracked profile.");
    }

    private sealed class NoExternalServices : IResumeStorageService, IResumeProcessingService, IAvatarStorageService, ITextEmbedding
    {
        public Task<StoredResumeAsset> UploadAsync(long candidateProfileId, string fileName, string extension, Stream content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> DownloadAsync(string publicId, string fileName, string extension, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string publicId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ResumeProcessingResult> ProcessAsync(Stream file, string extension, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StoredAvatarAsset> UploadAsync(long candidateProfileId, Stream content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteOwnedAsync(long candidateProfileId, string? imageUrl, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<float[]> GetEmbeddingAsync(string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
