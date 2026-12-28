using CareerConnect.Domain.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CareerConnect.Api.Controllers;
using CareerConnect.Api.Extensions;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Auth;
using CareerConnect.Infrastructure.Ai;
using CareerConnect.Infrastructure.Email;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static partial class DefenseDemoChecks
{
    private const string TestPassword = "CareerDemo!before";
    private const string UpdatedPassword = "CareerDemo!after";
    private const string EmployerEmail = "defense-employer@example.test";
    private static readonly string[] CandidateEmails = ["defense-an@example.test", "defense-binh@example.test", "defense-chi@example.test"];

    public static async Task RunAsync()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("CAREERCONNECT_DEFENSE_DB"));
        if (connection.Host is not ("127.0.0.1" or "localhost") || connection.Database != "careerconnect_defense")
            throw new InvalidOperationException("Use a disposable loopback database named careerconnect_defense.");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Configuration["ConnectionStrings:DefaultConnection"] = connection.ConnectionString;
        builder.Configuration["JwtSettings:Key"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        builder.Configuration["PasswordRecovery:FrontendOrigin"] = "http://localhost:5173";
        builder.Configuration["Vnpay:TmnCode"] = "FIXTURE";
        builder.Configuration["Vnpay:PaymentUrl"] = "https://sandbox.vnpaytest.vn/paymentv2/vpcpay.html";
        builder.Configuration["Vnpay:HashSecret"] = SandboxSigningSecret;
        builder.Configuration["Vnpay:ReturnUrl"] = "http://localhost:5173/employer/dashboard/billing";
        builder.Configuration["Vnpay:CandidateReturnUrl"] = "http://localhost:5173/profile/ai-credits";
        builder.Services.AddControllers().AddApplicationPart(typeof(RecruitmentDiscoveryController).Assembly);
        builder.Services.AddRateLimiter(options => options.AddPolicy("password-recovery",
            _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("isolated-demo")));
        builder.Services.AddDatabaseConfiguration(builder.Configuration);
        var paymentQuery = new DemoVnpayQuery();
        builder.Services.AddHttpClient<VnpayTransactionQuery>()
            .ConfigurePrimaryHttpMessageHandler(() => paymentQuery);
        var email = new DemoEmail();
        builder.Services.RemoveAll<IPasswordResetEmailSender>();
        builder.Services.AddSingleton<IPasswordResetEmailSender>(email);
        builder.Services.RemoveAll<IResumeStorageService>();
        builder.Services.AddSingleton<IResumeStorageService, DemoResume>();
        var model = new DemoCvReview();
        builder.Services.RemoveAll<ICandidateAiGenerator>();
        builder.Services.AddSingleton<ICandidateAiGenerator>(model);
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseRateLimiter();
        app.UseAuthorization();
        app.MapControllers();

        long jobId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();
            Check((await db.Database.GetAppliedMigrationsAsync()).Any(name => name.EndsWith("_AddStructuredJobOffers"))
                && !(await db.Database.GetPendingMigrationsAsync()).Any(), "Migrations applied to the isolated demo database.");
            if (await db.Users.AnyAsync()) throw new InvalidOperationException("The isolated demo database must start without users.");
            jobId = await SeedAsync(db, scope.ServiceProvider.GetRequiredService<PasswordHasher>());
        }

        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(45) };
        var employer = await LoginAsync(http, "employer", EmployerEmail);
        var an = await LoginAsync(http, "candidate", CandidateEmails[0]);
        var binh = await LoginAsync(http, "candidate", CandidateEmails[1]);
        var chi = await LoginAsync(http, "candidate", CandidateEmails[2]);
        var employerToken = Token(employer);
        var anToken = Token(an);
        var binhToken = Token(binh);
        var chiToken = Token(chi);
        var employerApplications = $"api/applications/employer?jobId={jobId}";
        var candidateApplications = $"api/applications/me?jobId={jobId}";
        var discovery = $"api/recruitment/jobs/{jobId}";

        await CheckRecruitmentChatAsync(http, app.Services, jobId, anToken, binhToken, employerToken);

        Check((await SendAsync(http, HttpMethod.Get, employerApplications, employerToken)).GetArrayLength() == 0,
            ".NET job starts with 0 applications.");
        var suggestions = (await SendAsync(http, HttpMethod.Get, discovery + "/candidates", employerToken)).GetProperty("candidates");
        Check(suggestions.EnumerateArray().All(item => !item.TryGetProperty("extracted", out _) &&
            !item.TryGetProperty("structured", out _) && !item.TryGetProperty("summary", out _) &&
            !item.TryGetProperty("email", out _) && !item.TryGetProperty("resume", out _)),
            "Suggested profiles disclose only relevant skill names, never CV text or contacts.");
        var ranking = suggestions.EnumerateArray().Select(entry =>
            (Name: entry.GetProperty("fullName").GetString(), Skills: entry.GetProperty("matchingSkills").GetArrayLength())).ToArray();
        Check(ranking.SequenceEqual(new (string? Name, int Skills)[] { ("An", 3), ("Bình", 2), ("Chi", 1) }),
            "Employer suggestions rank An 3/3, Bình 2/3, Chi 1/3.");
        var learnedPath = discovery + "/candidates?ranking=learned";
        var learned = await SendAsync(http, HttpMethod.Get, learnedPath, employerToken);
        var learnedCandidates = learned.GetProperty("candidates").EnumerateArray().ToArray();
        Check(learned.GetProperty("ranking").GetString() == "learned"
            && learnedCandidates.Select(item => item.GetProperty("fullName").GetString()).SequenceEqual(["An", "Bình", "Chi"])
            && learnedCandidates[0].GetProperty("rankScore").GetDouble() > learnedCandidates[1].GetProperty("rankScore").GetDouble()
            && learnedCandidates.All(item => item.GetProperty("similarity").ValueKind == JsonValueKind.Null
                && !item.TryGetProperty("email", out _) && !item.TryGetProperty("resume", out _)),
            "The embedded model orders eligible candidates, including Chi without an embedding, and keeps contact and CV private.");
        await SendAsync(http, HttpMethod.Put, "api/recruitment/visibility", chiToken, new { enabled = false });
        Check((await SendAsync(http, HttpMethod.Get, learnedPath, employerToken)).GetProperty("candidates").GetArrayLength() == 2,
            "Learned suggestions honor the candidate's visibility opt-out.");
        await SendAsync(http, HttpMethod.Put, "api/recruitment/visibility", chiToken, new { enabled = true });
        var recommendations = await SendAsync(http, HttpMethod.Get, "api/CandidateProfile/me/recommendations", anToken);
        Check(recommendations.GetProperty("items").EnumerateArray().Any(item => item.GetProperty("job").GetProperty("id").GetInt64() == jobId),
            "The candidate recommendation API also finds the .NET job.");

        const string matchSearch = "api/CandidateProfile/me/recommendations/search";
        var first = await SendAsync(http, HttpMethod.Get, matchSearch + "?page=1&pageSize=1", anToken);
        var second = (await SendAsync(http, HttpMethod.Get, matchSearch + "?page=2&pageSize=1", anToken)).GetProperty("results");
        var firstPage = first.GetProperty("results");
        Check(first.GetProperty("isProfileReady").GetBoolean() && firstPage.GetProperty("totalCount").GetInt32() == 2
            && firstPage.GetProperty("items")[0].GetProperty("title").GetString() == "Senior .NET Backend Developer"
            && second.GetProperty("items")[0].GetProperty("id").GetInt64() == jobId,
            "Personalized search orders the matching jobs by date before pagination and omits accounting and education jobs.");
        var filtered = await SendAsync(http, HttpMethod.Get, matchSearch +
            "?keyword=SQL%20Server&location=H%C3%A0%20N%E1%BB%99i&workMode=ONSITE&salaryMin=20000000&pageSize=1", anToken);
        var filteredResults = filtered.GetProperty("results");
        Check(filteredResults.GetProperty("totalCount").GetInt32() == 1
            && filteredResults.GetProperty("items")[0].GetProperty("id").GetInt64() == jobId,
            "Keyword, location, work mode and salary narrow the matching jobs before pagination.");
        var accountingQuery = "?keyword=" + Uri.EscapeDataString("kế toán tổng hợp");
        var publicSearch = await SendAsync(http, HttpMethod.Get, "api/jobs" + accountingQuery);
        var personalizedSearch = await SendAsync(http, HttpMethod.Get, matchSearch + accountingQuery, anToken);
        Check(publicSearch.GetProperty("totalCount").GetInt32() == 1
            && personalizedSearch.GetProperty("results").GetProperty("totalCount").GetInt32() == 0,
            "A keyword matching an unrelated job returns it in public search but cannot add it to personalized search.");

        var binhId = suggestions[1].GetProperty("id").GetInt64();
        var chiId = suggestions[2].GetProperty("id").GetInt64();
        foreach (var id in new[] { binhId, chiId })
            await SendAsync(http, HttpMethod.Post, discovery + "/invitations", employerToken,
                new { candidateProfileId = id }, HttpStatusCode.NoContent);
        Check((await SendAsync(http, HttpMethod.Get, learnedPath, employerToken)).GetProperty("candidates").GetArrayLength() == 1,
            "Learned suggestions exclude already invited candidates.");
        Check((await SendAsync(http, HttpMethod.Get, employerApplications, employerToken)).GetArrayLength() == 0
            && await HasNoticeAsync(http, binhToken, "JOB_INVITATION"), "Invitations notify candidates while the job remains at 0 applications.");
        var inbox = "api/recruitment/invitations/me";
        var accepted = (await SendAsync(http, HttpMethod.Get, inbox, binhToken))[0].GetProperty("id").GetInt64();
        var declined = (await SendAsync(http, HttpMethod.Get, inbox, chiToken))[0].GetProperty("id").GetInt64();
        await SendAsync(http, HttpMethod.Put, $"api/recruitment/invitations/{declined}/decline", chiToken, expected: HttpStatusCode.NoContent);
        var applicationId = (await SendAsync(http, HttpMethod.Post, $"api/applications/jobs/{jobId}", binhToken,
            new { invitationId = accepted, coverLetter = "CareerConnect integration fixture" })).GetProperty("id").GetInt64();
        var submitted = await SendAsync(http, HttpMethod.Get, employerApplications, employerToken);
        Check(submitted.GetArrayLength() == 1 && submitted[0].GetProperty("candidateName").GetString() == "Bình"
            && submitted[0].GetProperty("resumeFileName").GetString() == "demo-binh.pdf"
            && (await SendAsync(http, HttpMethod.Get, candidateApplications, chiToken)).GetArrayLength() == 0,
            "Bình's accepted invitation creates one real CV snapshot and Chi's decline creates no application.");
        using (var download = new HttpRequestMessage(HttpMethod.Get, $"api/applications/{applicationId}/resume"))
        {
            download.Headers.Authorization = new AuthenticationHeaderValue("Bearer", employerToken);
            using var response = await http.SendAsync(download);
            Check(response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/pdf"
                && (await response.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(DemoResume.Bytes),
                "The employer can download the authorized CV snapshot from fixture storage.");
        }

        var localStart = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            .AddHours(1).AddTicks(7).ToOffset(TimeSpan.FromHours(7));
        var statusPath = $"api/applications/{applicationId}/status";
        var firstRound = new { newStatus = "INTERVIEW", scheduledStart = localStart, note = "Phòng Demo, giờ đã thống nhất" };
        var schedule = await SendAsync(http, HttpMethod.Put, statusPath, employerToken, firstRound);
        Check(await HasNoticeAsync(http, binhToken, "INTERVIEW_PROPOSED"), "Bình receives the saved interview notification.");
        var interviewId = schedule.GetProperty("interviews")[0].GetProperty("id").GetInt64();
        await SendAsync(http, HttpMethod.Put, $"api/interviews/{interviewId}/response", binhToken, new { response = "CONFIRMED" });
        submitted = await SendAsync(http, HttpMethod.Get, employerApplications, employerToken);
        Check(submitted[0].GetProperty("interviews")[0].GetProperty("status").GetString() == "CONFIRMED",
            "The employer sees the candidate's confirmed interview.");
        var unchanged = (await SendAsync(http, HttpMethod.Put, statusPath, employerToken, firstRound)).GetProperty("interviews");
        Check(unchanged.GetArrayLength() == 1 && unchanged[0].GetProperty("status").GetString() == "CONFIRMED"
            && unchanged[0].GetProperty("scheduledStart").GetDateTimeOffset() == localStart.AddTicks(-7),
            "A +07:00 interview persists at the correct instant and a retry preserves the confirmation.");
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
            await db.InterviewSchedules.Where(item => item.Id == interviewId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ScheduledStart, yesterday));
        }
        var secondRound = (await SendAsync(http, HttpMethod.Put, statusPath, employerToken,
            new { newStatus = "INTERVIEW", scheduledStart = DateTimeOffset.UtcNow.AddDays(2), note = "Vòng 2" })).GetProperty("interviews");
        Check(secondRound.GetArrayLength() == 2
            && secondRound.EnumerateArray().Single(item => item.GetProperty("id").GetInt64() == interviewId).GetProperty("status").GetString() == "CONFIRMED",
            "Scheduling the next round preserves the candidate's response to a past interview.");
        var reviewing = (await SendAsync(http, HttpMethod.Put, statusPath, employerToken, new { newStatus = "REVIEWING" })).GetProperty("interviews");
        Check(reviewing.EnumerateArray().Single(item => item.GetProperty("id").GetInt64() != interviewId).GetProperty("status").GetString() == "CANCELLED"
            && reviewing.EnumerateArray().Single(item => item.GetProperty("id").GetInt64() == interviewId).GetProperty("status").GetString() == "CONFIRMED",
            "Changing application stage cancels the upcoming round and keeps the past round.");

        var offers = $"api/offers?applicationId={applicationId}";
        await SendAsync(http, HttpMethod.Post, $"api/offers/applications/{applicationId}", employerToken,
            new { grossSalaryVnd = 20_000_000, startDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7)), respondBy = DateTimeOffset.UtcNow.AddDays(2) },
            HttpStatusCode.NoContent);
        var offerId = (await SendAsync(http, HttpMethod.Get, offers, binhToken)).GetProperty("items")[0].GetProperty("id").GetInt64();
        await SendAsync(http, HttpMethod.Put, $"api/offers/{offerId}/response", binhToken, new { action = "ACCEPT" }, HttpStatusCode.NoContent);
        await SendAsync(http, HttpMethod.Put, $"api/offers/{offerId}/decision", employerToken, new { action = "HIRE" }, HttpStatusCode.NoContent);
        submitted = await SendAsync(http, HttpMethod.Get, employerApplications, employerToken);
        Check(submitted[0].GetProperty("status").GetString() == "HIRED", "The isolated demo also completes offer acceptance and hiring.");

        await CheckCandidateAiAsync(http, model, paymentQuery, jobId, binhToken, chiToken, employerToken);
        await CheckCompanyPaymentAsync(http, employerToken);
        await CheckPasswordRecoveryAsync(http, email, an);
        await CheckEmbeddingRefreshAsync(app.Services, jobId);
        await CheckDemoJobRenewalAsync(app.Services);
        await app.StopAsync();
    }

    private static async Task CheckCompanyPaymentAsync(HttpClient http, string employerToken)
    {
        const string billing = "api/company/billing";
        var packages = await SendAsync(http, HttpMethod.Get, $"{billing}/packages", employerToken);
        var package = packages[0];
        var price = package.GetProperty("price").GetDecimal();
        var checkout = await SendAsync(http, HttpMethod.Post, $"{billing}/checkout", employerToken,
            new { packageId = package.GetProperty("id").GetInt64(), expectedAmount = price });
        var reference = checkout.GetProperty("transactionRef").GetString()!;
        var statusPath = $"{billing}/payments/{reference}";
        var pending = await SendAsync(http, HttpMethod.Get, statusPath, employerToken);
        Check(pending.GetProperty("status").GetString() == "PENDING", "Company checkout waits for provider confirmation.");

        var amount = decimal.ToInt64(price * 100);
        var callback = $"{billing}/vnpay/ipn?{VnpayCallback(reference, amount)}";
        var confirmation = await SendAsync(http, HttpMethod.Get, callback);
        var repeated = await SendAsync(http, HttpMethod.Get, callback);
        var paid = await SendAsync(http, HttpMethod.Get, statusPath, employerToken);
        var subscription = await SendAsync(http, HttpMethod.Get, $"{billing}/current", employerToken);
        Check(confirmation.GetProperty("RspCode").GetString() == "00"
            && repeated.GetProperty("RspCode").GetString() == "02"
            && paid.GetProperty("status").GetString() == "SUCCESS"
            && subscription.GetProperty("packageName").GetString() == package.GetProperty("name").GetString()
            && subscription.GetProperty("remainingJobPosts").GetInt32() == package.GetProperty("jobPostLimit").GetInt32(),
            "A signed company IPN activates the package with its posting quota once.");

        var upgrade = packages[1];
        var upgradePrice = upgrade.GetProperty("price").GetDecimal();
        var discount = upgrade.GetProperty("upgradeDiscountPercent").GetInt32();
        var discountedPrice = Math.Round(upgradePrice * (100 - discount) / 100, 0, MidpointRounding.AwayFromZero);
        var upgradeCheckout = await SendAsync(http, HttpMethod.Post, $"{billing}/checkout", employerToken,
            new { packageId = upgrade.GetProperty("id").GetInt64(), expectedAmount = discountedPrice });
        var upgradeReference = upgradeCheckout.GetProperty("transactionRef").GetString()!;
        var pendingUpgrade = await SendAsync(http, HttpMethod.Get, $"{billing}/payments/{upgradeReference}", employerToken);
        Check(discount > 0 && pendingUpgrade.GetProperty("status").GetString() == "PENDING"
            && pendingUpgrade.GetProperty("amount").GetDecimal() == discountedPrice,
            "An upgrade from an active plan records the discounted amount and waits for confirmation.");

        var upgradeIpn = $"{billing}/vnpay/ipn";
        var wrongAmount = await SendAsync(http, HttpMethod.Get,
            $"{upgradeIpn}?{VnpayCallback(upgradeReference, decimal.ToInt64(upgradePrice * 100))}");
        var correctUpgradeIpn = $"{upgradeIpn}?{VnpayCallback(upgradeReference, decimal.ToInt64(discountedPrice * 100))}";
        var confirmReturn = $"{billing}/payments/{upgradeReference}/confirm-return";
        await SendAsync(http, HttpMethod.Post, confirmReturn, employerToken, SignedReturn(upgradeReference, decimal.ToInt64(upgradePrice * 100)), HttpStatusCode.BadRequest);
        var upgradeConfirmed = await SendAsync(http, HttpMethod.Post, confirmReturn, employerToken, SignedReturn(upgradeReference, decimal.ToInt64(discountedPrice * 100)));
        var upgradeRepeated = await SendAsync(http, HttpMethod.Get, correctUpgradeIpn);
        var paidUpgrade = await SendAsync(http, HttpMethod.Get, $"{billing}/payments/{upgradeReference}", employerToken);
        var upgradedSubscription = await SendAsync(http, HttpMethod.Get, $"{billing}/current", employerToken);
        Check(wrongAmount.GetProperty("RspCode").GetString() == "04"
            && upgradeConfirmed.GetProperty("status").GetString() == "SUCCESS"
            && upgradeRepeated.GetProperty("RspCode").GetString() == "02"
            && paidUpgrade.GetProperty("status").GetString() == "SUCCESS"
            && upgradedSubscription.GetProperty("packageName").GetString() == upgrade.GetProperty("name").GetString()
            && upgradedSubscription.GetProperty("remainingJobPosts").GetInt32() ==
                subscription.GetProperty("remainingJobPosts").GetInt32() + upgrade.GetProperty("jobPostLimit").GetInt32(),
            "A signed discounted company upgrade rejects the full price and carries over the previous quota only once.");
    }

    private static async Task CheckEmbeddingRefreshAsync(IServiceProvider services, long jobId)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var oldValues = new float[3072];
        oldValues[0] = 1f;
        var oldVector = new Pgvector.Vector(oldValues);
        var job = await db.Jobs.Include(item => item.JobProfile).SingleAsync(item => item.Id == jobId);
        var candidate = await db.CandidateProfiles.SingleAsync(item => item.User.Email == CandidateEmails[0]);
        job.JobProfile.Embedding = oldVector;
        job.JobProfile.LocalEmbedding = null;
        job.JobProfile.LocalEmbeddingVersion = null;
        candidate.Embedding = oldVector;
        candidate.LocalEmbedding = null;
        candidate.LocalEmbeddingVersion = null;
        await db.SaveChangesAsync();
        var updated = await LocalEmbeddingRefresh.RunBatchAsync(db, CancellationToken.None);
        await db.Entry(job.JobProfile).ReloadAsync();
        await db.Entry(candidate).ReloadAsync();
        var version = LocalTextEmbedding.Instance.Version;
        Check(updated == (1, 1)
            && job.JobProfile.LocalEmbeddingVersion == version
            && job.JobProfile.LocalEmbedding?.Memory.Length == 24
            && candidate.LocalEmbeddingVersion == version
            && candidate.LocalEmbedding?.Memory.Length == 24
            && job.JobProfile.Embedding?.Memory.Span.SequenceEqual(oldValues) == true
            && candidate.Embedding?.Memory.Span.SequenceEqual(oldValues) == true,
            "Local embedding refresh rebuilds pre-existing jobs and candidate profiles without changing legacy vectors.");
        Check(await LocalEmbeddingRefresh.RunBatchAsync(db, CancellationToken.None) == (0, 0),
            "Local embedding refresh skips rows already on the current model.");
    }

    private static async Task CheckDemoJobRenewalAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);
        var regular = await db.CompanyMembers.Include(member => member.CompanyProfile).FirstAsync();
        var demo = new CompanyMember
        {
            CompanyProfile = new CompanyProfile
            {
                CompanyName = "Renewal fixture", LicensePdfUrl = DemoJobRenewal.GraduationLicense, Status = "ACTIVE"
            },
            User = new User { Email = "renewal-fixture@example.test", AccountType = AccountType.Employer, Status = UserStatus.Active },
            FullName = "Renewal fixture"
        };
        var due = JobFor(demo, "OPEN", now.AddDays(-1));
        var soon = JobFor(demo, "OPEN", now.AddHours(4));
        var recent = JobFor(demo, "OPEN", now.AddDays(5));
        var closed = JobFor(demo, "CLOSED", now.AddDays(-1));
        var ordinary = JobFor(regular, "OPEN", now.AddDays(-1));
        db.Jobs.AddRange(due, soon, recent, closed, ordinary);
        await db.SaveChangesAsync();
        Check(await DemoJobRenewal.RenewAsync(db, now) == 2 && await DemoJobRenewal.RenewAsync(db, now) == 0,
            "Auto-renewal extends due demo jobs once per window.");
        var ids = new[] { due.Id, soon.Id, recent.Id, closed.Id, ordinary.Id };
        var stored = await db.Jobs.AsNoTracking().Where(job => ids.Contains(job.Id)).ToDictionaryAsync(job => job.Id);
        Check(stored[due.Id].ApplicationDeadline == now.AddDays(30)
            && stored[soon.Id].ApplicationDeadline == now.AddDays(30)
            && stored[recent.Id].ApplicationDeadline == recent.ApplicationDeadline
            && stored[closed.Id].ApplicationDeadline == closed.ApplicationDeadline
            && stored[ordinary.Id].ApplicationDeadline == ordinary.ApplicationDeadline
            && stored[due.Id].ApplicationCount == due.ApplicationCount && stored[due.Id].CreatedAt == due.CreatedAt,
            "Only due open demo jobs are renewed. Closed jobs, production jobs, counts and posting dates are preserved.");

        Job JobFor(CompanyMember member, string status, DateTime deadline) => new()
        {
            Company = member.CompanyProfile, CreatedByMember = member, Title = "Auto-renewal test", Position = "Test",
            Status = status, ApplicationCount = 3, CreatedAt = now.AddDays(-31), ApplicationDeadline = deadline
        };
    }

    private static async Task CheckPasswordRecoveryAsync(HttpClient http, DemoEmail email, JsonElement originalLogin)
    {
        const string forgot = "api/auth/candidate/forgot-password";
        const string reset = "api/auth/candidate/reset-password";
        var unknown = await SendAsync(http, HttpMethod.Post, forgot, body: new { email = "no-account@example.test" });
        await SendAsync(http, HttpMethod.Post, "api/auth/employer/forgot-password", body: new { email = CandidateEmails[0] });
        Check(email.Deliveries == 0, "Unknown addresses and requests in the wrong portal do not send mail.");
        var known = await SendAsync(http, HttpMethod.Post, forgot, body: new { email = CandidateEmails[0] });
        await SendAsync(http, HttpMethod.Post, forgot, body: new { email = CandidateEmails[0] });
        Check(known.GetRawText() == unknown.GetRawText() && email.Deliveries == 1, "Recovery replies are generic and repeat requests are throttled.");
        var link = email.Link ?? throw new InvalidOperationException("Reset email was not captured.");
        Check(link.AbsolutePath == "/reset-password" && link.Query.Length == 0, "The reset link uses the configured candidate route and keeps the token in the fragment.");
        var token = link.Fragment["#token=".Length..];
        var payload = new { token, newPassword = UpdatedPassword };
        await SendAsync(http, HttpMethod.Post, "api/auth/employer/reset-password", body: payload, expected: HttpStatusCode.BadRequest);
        await SendAsync(http, HttpMethod.Post, reset, body: payload);
        await SendAsync(http, HttpMethod.Post, reset, body: payload, expected: HttpStatusCode.BadRequest);
        await SendAsync(http, HttpMethod.Post, "api/auth/login/candidate", body: new { email = CandidateEmails[0], password = TestPassword },
            expected: HttpStatusCode.BadRequest);
        await LoginAsync(http, "candidate", CandidateEmails[0], UpdatedPassword);
        await SendAsync(http, HttpMethod.Post, "api/auth/refresh-token",
            body: new { refreshToken = originalLogin.GetProperty("refreshToken").GetString() }, expected: HttpStatusCode.Unauthorized);
        Check(true, "The reset link is portal-bound and single-use. The new password works and the old refresh token is revoked.");

        await SendAsync(http, HttpMethod.Post, "api/auth/employer/forgot-password", body: new { email = EmployerEmail });
        var employerLink = email.Link ?? throw new InvalidOperationException("Employer reset email was not captured.");
        Check(email.Deliveries == 2 && employerLink.AbsolutePath == "/employer/reset-password", "Employer accounts receive a reset link for their portal.");
        await SendAsync(http, HttpMethod.Post, "api/auth/employer/reset-password",
            body: new { token = employerLink.Fragment["#token=".Length..], newPassword = UpdatedPassword });
        await LoginAsync(http, "employer", EmployerEmail, UpdatedPassword);
        Check(true, "The employer can log in with the new password.");
    }

    private static async Task<long> SeedAsync(AppDbContext db, PasswordHasher hasher)
    {
        var password = hasher.HashPassword(TestPassword);
        var names = new[] { "C#", "SQL Server", "Docker" };
        var skills = new List<Skill>();
        foreach (var name in names)
        {
            var skill = await db.Skills.FirstOrDefaultAsync(item => item.Name == name && item.IsActive);
            if (skill is null) db.Skills.Add(skill = new Skill { Name = name });
            skills.Add(skill);
        }

        var company = new CompanyProfile { CompanyName = "CareerConnect Defense Demo", Status = "ACTIVE", LicensePdfUrl = "demo://defense" };
        var member = new CompanyMember { CompanyProfile = company, User = Account(EmployerEmail, AccountType.Employer), FullName = "Demo employer" };
        var job = new Job
        {
            Company = company, CreatedByMember = member, Title = ".NET Backend Developer", Position = ".NET Backend Developer",
            Status = "OPEN", ApplicationDeadline = DateTime.UtcNow.AddDays(14), ApplicationCount = 0,
            CreatedAt = DateTime.UtcNow.AddHours(-2),
            JobProfile = new JobProfile
            {
                EmploymentType = "FULL_TIME", WorkMode = "ONSITE", Location = "Hà Nội",
                SalaryMin = 18_000_000, SalaryMax = 25_000_000,
                JobDescription = "Develop ASP.NET Core services in C# with SQL Server.", JobRequirements = "C#, SQL Server, Docker",
                LocalEmbedding = VectorFor(1), LocalEmbeddingVersion = LocalTextEmbedding.Instance.Version,
                RequiredSkills = skills.Select(skill => new JobRequiredSkill { Skill = skill }).ToList()
            }
        };
        db.Jobs.AddRange(job,
            SearchFixtureJob("Senior .NET Backend Developer", "Đà Nẵng", "REMOTE", DateTime.UtcNow.AddHours(-1)),
            SearchFixtureJob("Nhân viên kế toán tổng hợp", "Hà Nội", "ONSITE", DateTime.UtcNow),
            SearchFixtureJob("Điều phối đào tạo", "Hà Nội", "ONSITE", DateTime.UtcNow),
            SearchFixtureJob("Chuyên viên tư vấn khóa học", "Hà Nội", "ONSITE", DateTime.UtcNow));
        var candidates = new[] { "An", "Bình", "Chi" };
        for (var i = 0; i < candidates.Length; i++)
        {
            var alias = new[] { "an", "binh", "chi" }[i];
            db.CandidateProfiles.Add(new CandidateProfile
            {
                User = Account(CandidateEmails[i], AccountType.Candidate), FullName = candidates[i], Address = "Hà Nội",
                ProfessionalTitle = i == 2 ? "QA Automation" : ".NET Backend Developer",
                Summary = "CareerConnect synthetic recruitment demo", RecruiterSearchEnabled = true, IsLookingForJob = true,
                LocalEmbedding = i == 2 ? null : VectorFor(0.8f + i * 0.1f),
                LocalEmbeddingVersion = LocalTextEmbedding.Instance.Version,
                Skills = (i == 2 ? skills.Skip(1).Take(1) : skills.Take(3 - i)).Select(skill => new CandidateSkill { Skill = skill }).ToList(),
                Resume = new Resume
                {
                    OriginalFileName = $"demo-{alias}.pdf", CloudinaryPublicId = $"fixture/{alias}", FileUrl = $"demo://cv/{alias}",
                    ContentType = "application/pdf", FileSizeBytes = DemoResume.Bytes.Length, ProcessingStatus = "COMPLETED",
                    ExtractedText = "Synthetic CV with verified demo skills."
                }
            });
        }
        await db.SaveChangesAsync();
        return job.Id;

        Job SearchFixtureJob(string title, string location, string workMode, DateTime createdAt) => new()
        {
            Company = company, CreatedByMember = member, Title = title, Position = title, Status = "OPEN",
            CreatedAt = createdAt, ApplicationDeadline = DateTime.UtcNow.AddDays(14),
            JobProfile = new JobProfile
            {
                EmploymentType = "FULL_TIME", WorkMode = workMode, Location = location,
                SalaryMin = 18_000_000, SalaryMax = 25_000_000, JobDescription = title,
                LocalEmbedding = VectorFor(1), LocalEmbeddingVersion = LocalTextEmbedding.Instance.Version,
            }
        };

        User Account(string email, AccountType type) => new()
        {
            Email = email, AccountType = type, PasswordHash = password, Status = UserStatus.Active
        };
    }

    private static Pgvector.Vector VectorFor(float cosine)
    {
        var values = new float[LocalTextEmbedding.Dimensions];
        values[0] = cosine;
        values[1] = MathF.Sqrt(1 - cosine * cosine);
        return new Pgvector.Vector(values);
    }

    private static Task<JsonElement> LoginAsync(HttpClient http, string portal, string email, string password = TestPassword) =>
        SendAsync(http, HttpMethod.Post, $"api/auth/login/{portal}", body: new { email, password });

    private static string Token(JsonElement login) => login.GetProperty("accessToken").GetString()!;

    private static async Task<bool> HasNoticeAsync(HttpClient http, string token, string type) =>
        (await SendAsync(http, HttpMethod.Get, "api/notifications", token)).GetProperty("items").EnumerateArray()
            .Any(item => item.GetProperty("type").GetString() == type);

    private static async Task<JsonElement> SendAsync(HttpClient http, HttpMethod method, string path, string? token = null,
        object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request);
        if (response.StatusCode != expected)
            throw new InvalidOperationException($"{method} {path} returned {(int)response.StatusCode}, expected {(int)expected}.");
        var content = await response.Content.ReadAsStringAsync();
        return string.IsNullOrWhiteSpace(content) ? default : JsonSerializer.Deserialize<JsonElement>(content);
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS: {message}");
    }

    private sealed class DemoEmail : IPasswordResetEmailSender
    {
        public bool IsConfigured => true;
        public Uri? Link { get; private set; }
        public int Deliveries { get; private set; }
        public Task SendAsync(string recipient, Uri link, CancellationToken cancellationToken)
        {
            Link = link;
            Deliveries++;
            return Task.CompletedTask;
        }
    }

    private sealed class DemoResume : IResumeStorageService
    {
        public static readonly byte[] Bytes = BuildFixture();
        public Task<StoredResumeAsset> UploadAsync(long candidateProfileId, string fileName, string extension, Stream content,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> DownloadAsync(string publicId, string fileName, string extension, CancellationToken cancellationToken = default) =>
            Task.FromResult(publicId == "fixture/binh" ? Bytes : throw new FileNotFoundException());
        public Task DeleteAsync(string publicId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        private static byte[] BuildFixture()
        {
            const string content = "BT /F1 20 Tf 72 720 Td (CareerConnect demo CV - Binh) Tj ET\n";
            string[] objects =
            [
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
                $"<< /Length {content.Length} >>\nstream\n{content}endstream"
            ];
            var pdf = new StringBuilder("%PDF-1.4\n");
            var offsets = new List<int>();
            foreach (var item in objects)
            {
                offsets.Add(pdf.Length);
                pdf.Append($"{offsets.Count} 0 obj\n{item}\nendobj\n");
            }
            var xref = pdf.Length;
            pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
            foreach (var offset in offsets)
                pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
            return Encoding.ASCII.GetBytes(pdf.ToString());
        }
    }
}
