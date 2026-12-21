using CareerConnect.Infrastructure.Ai;
using System.Text.Json;
using CareerConnect.Application.Applications.Exceptions;
using CareerConnect.Application.Applications.Requests;
using CareerConnect.Application.Candidates.Models;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

internal static class DemoCandidateSeeder
{
    private const string DemoCvPrefix = "careerconnect-demo-ungvien";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(AppDbContext db, DemoAccount[] accounts, Guid[] employers,
        IConfiguration configuration, bool apply)
    {
        var ids = accounts.Select(account => account.Id).ToArray();
        var candidates = await db.CandidateProfiles.AsNoTracking()
            .Where(profile => ids.Contains(profile.UserId) && profile.User.AccountType == AccountType.Candidate
                && profile.User.Status == UserStatus.Active)
            .Select(profile => new { profile.Id, profile.UserId, profile.User.Email, Resume = profile.Resume == null ? null : profile.Resume.OriginalFileName })
            .ToListAsync();
        if (candidates.Count != accounts.Length || candidates.Any(candidate =>
            !accounts.Any(account => account.Id == candidate.UserId && account.Email == candidate.Email)))
            throw new SeedException("One or more of the original five demo candidates could not be identified by both ID and email.");

        var titles = DemoCandidateFixture.All.SelectMany(fixture => fixture.Applications)
            .SelectMany(title => new[] { title, DemoJobBuilder.LegacyTitlePrefix + title }).Distinct().ToArray();
        var jobs = await DemoJobRenewal.ForDemoCompanies(db).AsNoTracking()
            .Where(job => job.Company.LicensePdfUrl == DemoJobRenewal.GraduationLicense && job.Status == "OPEN"
                && titles.Contains(job.Title) && employers.Contains(job.CreatedByMember.UserId))
            .Select(job => new { job.Id, job.Title, job.CompanyId, OwnerId = job.CreatedByMember.UserId })
            .ToListAsync();

        var companyIds = jobs.Select(job => job.CompanyId).Distinct().ToArray();
        if (await db.CompanyMembers.AnyAsync(member => companyIds.Contains(member.CompanyId) && member.Status == "ACTIVE"
            && member.User.Status == UserStatus.Active && !employers.Contains(member.UserId)))
            throw new SeedException("A destination demo company has an active member outside the demo accounts. No applications were sent.");

        var plans = accounts.Select(account =>
        {
            var candidate = candidates.Single(item => item.UserId == account.Id);
            var fixture = DemoCandidateFixture.All[account.Number - 1];
            var targets = fixture.Applications.Select(title => jobs.SingleOrDefault(job =>
                job.OwnerId == employers[fixture.Employer - 1] && DemoJobBuilder.WithoutLegacyTitlePrefix(job.Title) == title)?.Id
                ?? throw new SeedException($"The open demo job '{title}' could not be found.")).ToArray();
            return (Candidate: candidate, Account: account, Fixture: fixture, Targets: targets);
        }).ToArray();
        if (plans.Any(plan => plan.Candidate.Resume is { } original && original != FileName(plan.Account.Number)))
            throw new SeedException("A demo account already has a different CV. Its file and its applications were kept.");

        var existingApplications = await db.JobApplications.AsNoTracking()
            .Where(item => ids.Contains(item.CandidateProfile.UserId) && companyIds.Contains(item.Job.CompanyId))
            .Select(item => new { item.JobId, item.CandidateProfileId }).ToListAsync();
        if (!apply)
        {
            foreach (var plan in plans)
                Console.WriteLine($"{plan.Account.Email} | resume {(plan.Candidate.Resume is null ? "missing" : "fixture present")} | job IDs {string.Join(", ", plan.Targets)} | already applied {plan.Targets.Count(job => existingApplications.Any(item => item.JobId == job && item.CandidateProfileId == plan.Candidate.Id))}/2");
            var backendTitle = DemoCompany.All[0].Roles[0].Title;
            var legacyBackendTitle = DemoJobBuilder.LegacyTitlePrefix + backendTitle;
            var backendJob = await DemoJobRenewal.ForDemoCompanies(db).AsNoTracking()
                .Where(job => (job.Title == backendTitle || job.Title == legacyBackendTitle)
                    && job.CreatedByMember.UserId == employers[0])
                .Select(job => new { job.Id, job.Status, job.ApplicationCount })
                .SingleOrDefaultAsync();
            if (backendJob is not null)
                Console.WriteLine($"Backend .NET demo | job ID {backendJob.Id} | {backendJob.Status} | {backendJob.ApplicationCount} applications");
            return;
        }

        using var http = new ServiceCollection()
            .AddHttpClient()
            .ConfigureHttpClientDefaults(defaults => defaults.ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(30)))
            .BuildServiceProvider();
        var storage = new CloudinaryResumeStorageService(configuration, http.GetRequiredService<IHttpClientFactory>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var renewed = await DemoJobRenewal.RenewAsync(db, DateTime.UtcNow, timeout.Token);
        var verifiedApplications = 0;
        foreach (var plan in plans)
        {
            var updated = await EnsureProfileAsync(db, storage, plan.Account, plan.Fixture, timeout.Token);
            foreach (var jobId in plan.Targets)
            {
                try
                {
                    await new ApplicationService(db, storage).SubmitAsync(plan.Account.Id, jobId, new SubmitApplicationRequestDto
                    {
                        CoverLetter = $"[DEMO] Tôi muốn ứng tuyển vị trí này để áp dụng kinh nghiệm {plan.Fixture.Title}. Hồ sơ có dự án minh họa {plan.Fixture.Project}."
                    }, timeout.Token);
                }
                catch (ApplicationWorkflowException error) when (error.Error == ApplicationWorkflowError.AlreadyApplied)
                {
                    // Keep any prior send, including its original CV snapshot and current status.
                }
                finally
                {
                    db.ChangeTracker.Clear();
                }
            }

            var stored = await db.JobApplications.AsNoTracking()
                .CountAsync(item => item.CandidateProfileId == plan.Candidate.Id && plan.Targets.Contains(item.JobId)
                    && item.ResumeCloudinaryPublicIdSnapshot != "" && item.StatusHistory.Any(), timeout.Token);
            if (stored != plan.Targets.Length) throw new SeedException("Some expected demo applications were not verified after saving.");
            verifiedApplications += stored;
            Console.WriteLine($"Verified {plan.Account.Email} | {(updated ? "new CV and profile" : "existing demo CV retained")} | {stored} applications");
        }
        Console.WriteLine($"Verified {plans.Length} demo accounts and {verifiedApplications} applications. Renewed {renewed} due demo job postings.");
    }

    private static async Task<bool> EnsureProfileAsync(AppDbContext db, IResumeStorageService storage,
        DemoAccount account, DemoCandidateFixture fixture, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var locked = await db.CandidateProfiles.Where(item => item.UserId == account.Id && item.User.Email == account.Email
                && item.User.AccountType == AccountType.Candidate && item.User.Status == UserStatus.Active)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt), ct);
        if (locked != 1) throw new SeedException("A demo profile changed before the update. Run the preflight again.");

        var profile = await db.CandidateProfiles.Include(item => item.Resume).Include(item => item.Skills)
            .SingleAsync(item => item.UserId == account.Id, ct);
        var fileName = FileName(account.Number);
        if (profile.Resume is { } existing)
        {
            if (existing.OriginalFileName != fileName || existing.ProcessingStatus != "COMPLETED")
                throw new SeedException("The existing CV is outside this fixture. It was kept.");
            await transaction.CommitAsync(ct);
            db.ChangeTracker.Clear();
            return false;
        }

        var now = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(profile.FullName) || DemoJobBuilder.WithoutLegacyTitlePrefix(profile.FullName) == $"Ứng viên {account.Number}")
            profile.FullName = fixture.Name;
        if (string.IsNullOrWhiteSpace(profile.ProfessionalTitle)) profile.ProfessionalTitle = fixture.Title;
        if (string.IsNullOrWhiteSpace(profile.Address)) profile.Address = fixture.Location;
        if (string.IsNullOrWhiteSpace(profile.Summary)) profile.Summary = fixture.Summary;
        if (string.IsNullOrWhiteSpace(profile.PhoneNumber)) profile.PhoneNumber = $"000000000{account.Number}";
        if (string.IsNullOrWhiteSpace(profile.PortfolioUrl)) profile.PortfolioUrl = $"https://example.test/portfolio/ungvien{account.Number}";
        profile.IsLookingForJob = true;
        profile.RecruiterSearchEnabled = true;
        profile.UpdatedAt = now;

        var expectedSkills = fixture.Skills.Select(name => name.ToLowerInvariant()).ToArray();
        var skills = (await db.Skills.Where(skill => skill.IsActive && expectedSkills.Contains(skill.Name.ToLower()))
            .OrderBy(skill => skill.Id).ToListAsync(ct)).GroupBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var name in fixture.Skills)
        {
            if (!skills.TryGetValue(name, out var skill)) skill = new Skill { Name = name };
            if (skill.Id == 0 || profile.Skills.All(item => item.SkillId != skill.Id))
                profile.Skills.Add(new CandidateSkill { Skill = skill, SourceType = "CV" });
        }
        var structured = new CandidateResumeStructuredData
        {
            SuggestedFullName = profile.FullName, SuggestedProfessionalTitle = profile.ProfessionalTitle,
            SuggestedLocation = profile.Address, SuggestedSummary = profile.Summary, SuggestedPhoneNumber = profile.PhoneNumber,
            SuggestedPortfolioUrl = profile.PortfolioUrl, ContactEmail = account.Email, UserEditedSections = true,
            Languages = ["Vietnamese", "English"],
            ExtractedSkills = fixture.Skills.Select(skill => new CandidateResumeSkillDto { Name = skill }).ToList(),
            WorkExperiences = [new() { Title = fixture.Work, Organization = "CareerConnect Demo Lab", Period = "2024–2025", Description = fixture.ProjectDescription }],
            Projects = [new() { Title = fixture.Project, Period = "2025", Description = fixture.ProjectDescription }],
            Education = [new() { Title = fixture.Study, Organization = "CareerConnect Demo Academy", Period = "2020–2024" }],
            Certifications = [new() { Title = fixture.Certification, Organization = "CareerConnect Demo Lab", Period = "2025" }]
        };
        var (bytes, text) = fixture.BuildResume(structured);
        structured.TextLength = text.Length;
        profile.NormalizedText = $"{profile.ProfessionalTitle}. {profile.Address}. {profile.Summary}. {text}";
        var encoder = LocalTextEmbedding.Instance;
        var document = string.Join(" ", fixture.Title, fixture.Title, string.Join(", ", fixture.Skills), fixture.Summary, text);
        profile.LocalEmbedding = LocalTextEmbedding.ToVector(encoder.Encode(document));
        profile.LocalEmbeddingVersion = encoder.Version;

        using var file = new MemoryStream(bytes);
        var asset = await storage.UploadAsync(profile.Id, fileName, ".pdf", file, ct);
        try
        {
            var downloaded = await storage.DownloadAsync(asset.PublicId, fileName, "pdf", ct);
            if (!downloaded.AsSpan().SequenceEqual(bytes))
                throw new SeedException("The uploaded demo CV did not match the original file on download.");
            profile.Resume = new Resume
            {
                OriginalFileName = fileName, ContentType = "application/pdf", FileSizeBytes = bytes.Length,
                FileUrl = asset.SecureUrl, CloudinaryPublicId = asset.PublicId, ExtractionMethod = "TEXT",
                ExtractedText = text, StructuredData = JsonSerializer.Serialize(structured, Json),
                ProcessingStatus = "COMPLETED", CreatedAt = now, UpdatedAt = now, ProcessedAt = now
            };
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await storage.DeleteAsync(asset.PublicId, cleanup.Token); }
            catch (Exception error)
            {
                Console.Error.WriteLine($"The unused demo CV could not be cleaned up ({error.GetType().Name}).");
            }
            throw;
        }

        // A lost commit response is ambiguous. Keep the asset so a committed CV remains downloadable.
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return true;
    }

    private static string FileName(int number) => $"{DemoCvPrefix}{number}.pdf";
}
