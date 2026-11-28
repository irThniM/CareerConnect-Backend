using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Ai;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Infrastructure.Persistence;

public static class LocalEmbeddingRefresh
{
    public static async Task<(int Jobs, int Profiles)> RunBatchAsync(AppDbContext db, CancellationToken ct)
    {
        const int batchSize = 25;
        var encoder = LocalTextEmbedding.Instance;
        var version = encoder.Version;
        var jobs = await db.Jobs.AsNoTracking()
            .Where(item => item.JobProfile != null && item.JobProfile.LocalEmbeddingVersion != version)
            .OrderByDescending(item => item.Status == "OPEN").ThenBy(item => item.Id)
            .Take(batchSize).Include(item => item.JobProfile).ThenInclude(profile => profile.RequiredSkills)
            .ThenInclude(skill => skill.Skill).ToListAsync(ct);
        var updatedJobs = 0;
        foreach (var job in jobs)
        {
            ct.ThrowIfCancellationRequested();
            var vector = LocalTextEmbedding.ToVector(encoder.Encode(EmbeddingSourceText.Job(job)));
            updatedJobs += await db.JobProfiles
                .Where(item => item.Id == job.JobProfile.Id && item.LocalEmbeddingVersion != version
                    && item.Job.UpdatedAt == job.UpdatedAt)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.LocalEmbedding, vector)
                    .SetProperty(item => item.LocalEmbeddingVersion, version), ct);
        }

        var profiles = await db.CandidateProfiles.AsNoTracking()
            .Where(item => item.User.Status == UserStatus.Active && item.LocalEmbeddingVersion != version)
            .OrderBy(item => item.Id).Take(batchSize).Include(item => item.Resume)
            .Include(item => item.Skills).ThenInclude(skill => skill.Skill).ToListAsync(ct);
        var updatedProfiles = 0;
        foreach (var profile in profiles)
        {
            ct.ThrowIfCancellationRequested();
            var vector = LocalTextEmbedding.ToVector(encoder.Encode(EmbeddingSourceText.Candidate(profile)));
            updatedProfiles += await db.CandidateProfiles
                .Where(item => item.Id == profile.Id && item.LocalEmbeddingVersion != version
                    && item.UpdatedAt == profile.UpdatedAt && item.NormalizedText == profile.NormalizedText)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.LocalEmbedding, vector)
                    .SetProperty(item => item.LocalEmbeddingVersion, version), ct);
        }
        return (updatedJobs, updatedProfiles);
    }
}
