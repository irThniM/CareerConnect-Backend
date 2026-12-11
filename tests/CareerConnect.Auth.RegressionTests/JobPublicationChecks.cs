using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.Employer.Exceptions;
using CareerConnect.Application.Employer.Requests;
using CareerConnect.Application.Jobs.Exceptions;
using CareerConnect.Application.Jobs.Requests;
using CareerConnect.Application.Jobs.Services;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Ai;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

internal static class JobPublicationChecks
{
    public static async Task RunAsync()
    {
        CheckPolicy();
        await CheckControllerAsync();
        await CheckPersistenceAsync();
    }

    private static void CheckPolicy()
    {
        var createdAt = new DateTime(2026, 10, 1, 9, 15, 37, DateTimeKind.Utc);
        var expiry = createdAt.AddDays(30);
        var job = new Job { Id = 41, Status = "OPEN", CreatedAt = createdAt, ApplicationCount = 7 };

        Check(JobPublicationPolicy.PublicationDays == 30 && JobPublicationPolicy.ExpiresAt(job) == expiry,
            "A legacy job without a deadline expires exactly 30 days after creation.");
        Check(JobPublicationPolicy.IsAccepting(job, expiry.AddTicks(-1))
            && JobPublicationPolicy.EffectiveStatus(job, expiry.AddTicks(-1)) == "OPEN",
            "A job remains open immediately before its exact publication expiry.");
        foreach (var now in new[] { expiry, expiry.AddTicks(1), expiry.AddDays(2) })
        {
            Check(!JobPublicationPolicy.IsAccepting(job, now)
                && JobPublicationPolicy.EffectiveStatus(job, now) == "EXPIRED",
                "Publication expires at the boundary and remains expired afterwards.");
        }
        Check(job.Status == "OPEN" && job.ApplicationCount == 7 && job.Id == 41,
            "Derived expiry preserves the stored job, identity and application count.");

        foreach (var explicitExpiry in new[] { createdAt.AddDays(4), createdAt.AddDays(90) })
        {
            job.ApplicationDeadline = explicitExpiry;
            Check(JobPublicationPolicy.ExpiresAt(job) == explicitExpiry
                && JobPublicationPolicy.IsAccepting(job, explicitExpiry.AddTicks(-1))
                && !JobPublicationPolicy.IsAccepting(job, explicitExpiry),
                "A legacy explicit deadline takes precedence over the 30-day fallback, without date truncation.");
        }

        foreach (var status in new[] { "CLOSED", "DRAFT", "PENDING_REVIEW", "EXPIRED" })
        {
            job.Status = status;
            Check(JobPublicationPolicy.EffectiveStatus(job, expiry.AddDays(120)) == status
                && !JobPublicationPolicy.IsAccepting(job, createdAt),
                $"Stored {status} status cannot become publicly open through the expiry policy.");
        }
    }

    private static async Task CheckControllerAsync()
    {
        var controllerType = typeof(EmployerJobController);
        Check(controllerType.GetCustomAttribute<AuthorizeAttribute>() is not null
            && controllerType.GetMethod(nameof(EmployerJobController.RepostJob))!
                .GetCustomAttribute<HttpPostAttribute>()?.Template == "{jobId:long}/repost"
            && controllerType.GetMethod(nameof(EmployerJobController.CloseJob))!
                .GetCustomAttribute<HttpPutAttribute>()?.Template == "{jobId:long}/close",
            "Job repost and close expose authorized POST/PUT endpoints on the existing job ID.");

        var userId = Guid.NewGuid();
        var request = new CreateJobRequestDto { Title = "Reposted role", ApplicationDeadline = DateTime.UtcNow.AddYears(2) };
        using var cancellation = new CancellationTokenSource();
        foreach (var idClaim in new[] { ClaimTypes.NameIdentifier, "sub", "id", "UserId" })
        foreach (var accountClaim in new[] { "account_type", "AccountType" })
        {
            var (controller, service) = Controller("Employer", idClaim, userId.ToString(), accountClaim);
            Check(await controller.RepostJob(41, request, cancellation.Token) is OkObjectResult
                && service.Method == nameof(IJobService.RepostJobAsync)
                && service.UserId == userId && service.JobId == 41
                && ReferenceEquals(service.Request, request) && service.CancellationToken == cancellation.Token,
                $"Employer {idClaim}/{accountClaim} identity reposts the same job and passes cancellation to the service.");

            (controller, service) = Controller("Employer", idClaim, userId.ToString(), accountClaim);
            Check(await controller.CloseJob(41, cancellation.Token) is OkObjectResult
                && service.Method == nameof(IJobService.CloseJobAsync) && service.UserId == userId
                && service.JobId == 41 && service.CancellationToken == cancellation.Token,
                "Closing a job passes the owner, existing ID and cancellation to the service.");
        }

        foreach (var accountType in new string?[] { "Candidate", "Admin", null })
        {
            var (controller, service) = Controller(accountType, "sub", userId.ToString());
            Check(await controller.RepostJob(41, request, default) is ObjectResult { StatusCode: 403 }
                && await controller.CloseJob(41, default) is ObjectResult { StatusCode: 403 }
                && service.Calls == 0,
                $"Non-employer role {accountType ?? "missing"} cannot invoke job lifecycle operations.");
        }

        foreach (var invalidId in new string?[] { null, "invalid-guid", Guid.Empty.ToString() })
        {
            var (controller, service) = Controller("Employer", "sub", invalidId);
            Check(await controller.RepostJob(41, request, default) is UnauthorizedObjectResult
                && await controller.CloseJob(41, default) is UnauthorizedObjectResult && service.Calls == 0,
                "Missing, malformed and empty employer identity cannot reach job lifecycle services.");
        }

        foreach (var operation in new[] { "repost", "close" })
        {
            var (controller, service) = Controller("Employer", "sub", userId.ToString());
            service.Found = false;
            Check(await InvokeAsync(controller, operation, request) is NotFoundObjectResult,
                $"A missing {operation} job returns 404.");

            foreach (var (error, status) in new (Exception, int)[]
            {
                (new JobPostingNotAllowedException("Not this employer's job."), 403),
                (new InvalidOperationException("private-offline-database-details"), 500)
            })
            {
                (controller, service) = Controller("Employer", "sub", userId.ToString());
                service.Error = error;
                var result = await InvokeAsync(controller, operation, request);
                Check(result is ObjectResult response && response.StatusCode == status
                    && (status != 500 || !JsonSerializer.Serialize(response.Value)
                        .Contains(error.Message, StringComparison.Ordinal)),
                    $"Job {operation} maps {error.GetType().Name} to HTTP {status} without exposing internal failures.");
            }
        }

        foreach (var (error, status) in new (Exception, int)[]
        {
            (new JobPublicationConflictException("Job state changed."), 409),
            (new JobPostCreditsExhaustedException("No quota."), 409),
            (new InvalidJobCategoryException("Invalid category."), 400),
            (new InvalidJobSkillException("Invalid skill."), 400)
        })
        {
            var (controller, service) = Controller("Employer", "sub", userId.ToString());
            service.Error = error;
            Check(await controller.RepostJob(41, request, default) is ObjectResult response && response.StatusCode == status,
                $"Job repost maps {error.GetType().Name} to HTTP {status}.");
        }

        var (legacyController, legacyService) = Controller("Employer", "sub", userId.ToString());
        legacyService.Error = new JobPublicationConflictException("Use repost.");
        Check(await legacyController.ExtendJobDeadline(41,
                new ExtendJobDeadlineRequestDto { ApplicationDeadline = DateTime.UtcNow.AddYears(2) }, default)
                is ObjectResult { StatusCode: StatusCodes.Status410Gone },
            "The legacy deadline extension endpoint returns 410 instead of providing a free extension.");
    }

    private static Task<IActionResult> InvokeAsync(EmployerJobController controller, string operation, CreateJobRequestDto request)
        => operation == "repost" ? controller.RepostJob(41, request, default) : controller.CloseJob(41, default);

    private static async Task CheckPersistenceAsync()
    {
        var database = new PublicationDatabase();
        await using (var context = CreateContext(database))
        {
            var service = new JobService(context, new NoEmbedding());
            var results = await service.SearchPublicJobsAsync(new JobSearchRequestDto());
            Check(results.TotalCount == 0 && results.Items.Count == 0, "Public search executes safely through the offline SQL fixture.");
            Check(await service.GetPublicJobDetailsAsync(41) is null, "Missing public job details return null.");
            Check(database.ReadSql.Count == 3 && database.ReadSql.All(sql =>
                    sql.Contains("\"ApplicationDeadline\"", StringComparison.Ordinal)
                    && sql.Contains("\"CreatedAt\"", StringComparison.Ordinal)
                    && sql.Contains("COALESCE", StringComparison.Ordinal)
                    && sql.Contains("interval", StringComparison.OrdinalIgnoreCase)
                    && (sql.Contains("now()", StringComparison.OrdinalIgnoreCase)
                        || sql.Contains("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase))
                    && sql.Contains(" > ", StringComparison.Ordinal)
                    && sql.Contains("'OPEN'", StringComparison.Ordinal)
                    && sql.Contains("'ACTIVE'", StringComparison.Ordinal)),
                "Actual public search count, rows and detail SQL evaluate current database time with explicit expiry and legacy fallback.");
            Check(database.WriteSql.Count == 0, "Public expiry is derived without updating or deleting jobs.");
            var outsideRange = await service.SearchPublicJobsAsync(new JobSearchRequestDto { Page = int.MaxValue, PageSize = 50 });
            Check(outsideRange.Page == int.MaxValue && outsideRange.Items.Count == 0 && database.ReadSql.Count == 4,
                "An out-of-range page returns its count without issuing a wrapped SQL offset.");

            await service.SearchPublicJobsAsync(new JobSearchRequestDto { Keyword = "Power BI" });
            Check(database.ReadSql.Skip(4).Count() == 2 && database.ReadSql.Skip(4).All(sql =>
                    sql.Contains("EXISTS", StringComparison.Ordinal) && sql.Contains("job_required_skills", StringComparison.Ordinal)
                    && sql.Contains("ILIKE", StringComparison.Ordinal))
                && database.ReadParameters.Contains("%Power BI%"),
                "Keyword search checks catalog skills in both the count and page queries.");
        }

        var userId = Guid.NewGuid();
        database = new PublicationDatabase();
        await using (var context = CreateContext(database))
        {
            Check(await new JobService(context, new NoEmbedding()).CloseJobAsync(userId, 41),
                "An owned existing job can be closed through the real service.");
            Check(database.ReadSql.Any(sql => sql.Contains("\"UserId\"", StringComparison.Ordinal))
                && database.ReadParameters.Contains(userId)
                && database.WriteSql.Count == 1
                && database.WriteSql[0].Contains("'CLOSED'", StringComparison.Ordinal)
                && database.WriteSql[0].Contains("\"Id\"", StringComparison.Ordinal)
                && !database.WriteSql[0].Contains("ApplicationDeadline", StringComparison.Ordinal)
                && !database.WriteSql[0].Contains("ApplicationCount", StringComparison.Ordinal)
                && !database.WriteSql[0].Contains("DELETE", StringComparison.OrdinalIgnoreCase)
                && !database.WriteSql[0].Contains("job_applications", StringComparison.Ordinal)
                && !database.WriteSql[0].Contains("JobPostCreditsRemaining", StringComparison.Ordinal),
                "Close checks owner and only changes job status/timestamp while retaining expiry, applications and quota.");
        }

        database = new PublicationDatabase { IsOwner = false };
        await using (var context = CreateContext(database))
        {
            try { await new JobService(context, new NoEmbedding()).CloseJobAsync(userId, 41); }
            catch (JobPostingNotAllowedException)
            {
                Check(database.WriteSql.Count == 0, "A non-owner cannot close a job or mutate its data.");
                return;
            }
            throw new InvalidOperationException("FAIL: The real close service must reject non-owners.");
        }
    }

    private static AppDbContext CreateContext(PublicationDatabase database) => new(new DbContextOptionsBuilder<AppDbContext>()
        // Opening and every command are suppressed: this test cannot contact a database.
        .UseNpgsql("Host=offline.invalid;Database=offline;Username=offline;Password=offline", options => options.UseVector())
        .AddInterceptors(new NoConnection(), database)
        .Options);

    private static (EmployerJobController Controller, JobPublicationProxy Service) Controller(
        string? accountType, string idClaim, string? id, string accountClaim = "account_type")
    {
        var service = DispatchProxy.Create<IJobService, JobPublicationProxy>();
        var claims = new List<Claim>();
        if (accountType is not null) claims.Add(new Claim(accountClaim, accountType));
        if (id is not null) claims.Add(new Claim(idClaim, id));
        return (new EmployerJobController(service, NullLogger<EmployerJobController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "offline")) }
            }
        }, (JobPublicationProxy)(object)service);
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"FAIL: {description}");
        Console.WriteLine($"PASS: {description}");
    }

    private sealed class NoEmbedding : ITextEmbedding
    {
        public Task<float[]> GetEmbeddingAsync(string text, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Job reads and closing must not request an embedding.");
    }

    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class PublicationDatabase : DbCommandInterceptor
    {
        public bool IsOwner { get; init; } = true;
        public List<string> ReadSql { get; } = [];
        public List<object?> ReadParameters { get; } = [];
        public List<string> WriteSql { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ReadSql.Add(command.CommandText);
            ReadParameters.AddRange(command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value));
            var table = new DataTable();
            if (command.CommandText.StartsWith("SELECT count", StringComparison.OrdinalIgnoreCase))
            {
                table.Columns.Add("Count", typeof(int));
                table.Rows.Add(0);
            }
            else if (command.CommandText.StartsWith("SELECT EXISTS", StringComparison.Ordinal))
            {
                table.Columns.Add("Exists", typeof(bool));
                table.Rows.Add(IsOwner);
            }
            else if (command.CommandText.StartsWith("SELECT j.\"CompanyId\"", StringComparison.Ordinal))
            {
                table.Columns.Add("CompanyId", typeof(long));
                table.Rows.Add(7L);
            }
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            WriteSql.Add(command.CommandText);
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
        }
    }
}

public class JobPublicationProxy : DispatchProxy
{
    public int Calls { get; private set; }
    public string? Method { get; private set; }
    public Guid UserId { get; private set; }
    public long JobId { get; private set; }
    public CreateJobRequestDto? Request { get; private set; }
    public CancellationToken CancellationToken { get; private set; }
    public bool Found { get; set; } = true;
    public Exception? Error { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        Calls++;
        Method = targetMethod!.Name;
        UserId = (Guid)args![0]!;
        JobId = (long)args[1]!;
        Request = args.OfType<CreateJobRequestDto>().SingleOrDefault();
        CancellationToken = args.OfType<CancellationToken>().SingleOrDefault();
        return Error is null ? Task.FromResult(Found) : Task.FromException<bool>(Error);
    }
}
