using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CareerConnect.Infrastructure.Persistence;

public sealed record CandidateAnalysisView(AiReview Review, int Credits, bool Reused);

public sealed class CandidateAiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed class CandidateAiAnalysisService(AppDbContext db, ICandidateAiGenerator generator,
    ILogger<CandidateAiAnalysisService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan LeaseLength = TimeSpan.FromMinutes(2);

    public async Task<CandidateAnalysisView> AnalyzeAsync(Guid userId, long jobId, string language, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking()
            .Include(item => item.JobProfile).ThenInclude(item => item.RequiredSkills).ThenInclude(item => item.Skill)
            .SingleOrDefaultAsync(item => item.Id == jobId && item.Company.Status == "ACTIVE", ct);
        if (job?.JobProfile is null || !JobPublicationPolicy.IsAccepting(job, DateTime.UtcNow))
            throw new CandidateAiException(404, "Tin tuyển dụng không còn nhận hồ sơ.");

        var profile = await db.CandidateProfiles.AsNoTracking().Include(item => item.User).Include(item => item.Resume)
            .Include(item => item.Skills).ThenInclude(item => item.Skill).AsSplitQuery()
            .SingleOrDefaultAsync(item => item.UserId == userId, ct);
        if (profile is null)
            throw new CandidateAiException(422, "Hãy cập nhật hồ sơ ứng viên trước khi phân tích.");

        var sources = CandidateAiEvidence.Retrieve(profile, job);
        if (!sources.Any(item => item.Source == "cv"))
            throw new CandidateAiException(422, "Hãy bổ sung kỹ năng, kinh nghiệm hoặc tải CV trước khi phân tích.");
        if (!sources.Any(item => item.Source == "job"))
            throw new CandidateAiException(422, "Tin tuyển dụng chưa có đủ yêu cầu để phân tích.");

        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { version = 1, job.Title, generator.Model, language, sources }, Json))));
        var request = new CandidateAiAnalysis
        {
            UserId = userId, JobId = jobId, Fingerprint = fingerprint, StartedAt = DateTimeOffset.UtcNow
        };

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await CandidateAiBilling.LockWalletAsync(db, userId, ct);
            var credits = await CreditsAsync(userId, ct);
            var existing = await db.CandidateAiAnalyses.AsNoTracking()
                .Where(item => item.UserId == userId && item.JobId == jobId && item.Fingerprint == fingerprint && item.ResultJson != null)
                .Select(item => item.ResultJson).SingleOrDefaultAsync(ct);
            if (existing is not null)
                return new(JsonSerializer.Deserialize<AiReview>(existing, Json)!, credits, true);
            if (credits < 1)
                throw new CandidateAiException(402, "Bạn đã hết lượt phân tích CV.");

            var pending = db.CandidateAiAnalyses.Where(item => item.UserId == userId && item.ResultJson == null);
            var olderThan = DateTimeOffset.UtcNow - LeaseLength;
            await pending.Where(item => item.StartedAt <= olderThan).ExecuteDeleteAsync(ct);
            if (await pending.AnyAsync(ct))
                throw new CandidateAiException(409, "Một lượt phân tích đang chạy. Vui lòng thử lại sau.");
            request.StartedAt = DateTimeOffset.UtcNow;
            db.CandidateAiAnalyses.Add(request);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        AiReview report;
        try
        {
            report = await generator.GenerateAsync(job.Title, sources, language, ct);
        }
        catch (Exception error)
        {
            await db.CandidateAiAnalyses.Where(item => item.Id == request.Id && item.ResultJson == null)
                .ExecuteDeleteAsync(CancellationToken.None);
            if (ct.IsCancellationRequested) throw;
            logger.LogWarning("Candidate CV review failed ({ErrorType}).", error.GetType().Name);
            throw new CandidateAiException(503, "Chưa tạo được bản đối chiếu CV. Bạn vẫn còn lượt để thử lại.");
        }

        // Complete the report and the debit in one transaction, even if the browser closes.
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var settle = completion.Token;
        await using var settlement = await db.Database.BeginTransactionAsync(settle);
        await CandidateAiBilling.LockWalletAsync(db, userId, settle);
        var reportJson = JsonSerializer.Serialize(report, Json);
        var saved = await db.CandidateAiAnalyses.Where(item => item.Id == request.Id && item.ResultJson == null)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.ResultJson, reportJson), settle);
        if (saved != 1) throw new CandidateAiException(409, "Phiên phân tích đã hết hạn. Vui lòng thử lại.");
        var debited = await db.CandidateAiWallets.Where(wallet => wallet.UserId == userId && wallet.Credits > 0)
            .ExecuteUpdateAsync(update => update.SetProperty(wallet => wallet.Credits, wallet => wallet.Credits - 1), settle);
        if (debited != 1) throw new CandidateAiException(402, "Bạn đã hết lượt phân tích CV.");
        var remaining = await CreditsAsync(userId, settle);
        await settlement.CommitAsync(settle);
        return new(report, remaining, false);
    }

    private Task<int> CreditsAsync(Guid userId, CancellationToken ct) =>
        db.CandidateAiWallets.Where(wallet => wallet.UserId == userId).Select(wallet => wallet.Credits).SingleAsync(ct);
}
