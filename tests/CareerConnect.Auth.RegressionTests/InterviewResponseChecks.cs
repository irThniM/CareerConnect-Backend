using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Security.Claims;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.Interviews.Exceptions;
using CareerConnect.Application.Interviews.Requests;
using CareerConnect.Application.Interviews.Responses;
using CareerConnect.Application.Interviews.Services;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

internal static class InterviewResponseChecks
{
    public static async Task RunAsync()
    {
        await CheckControllerAsync();
        await CheckPersistenceAsync();
    }

    private static async Task CheckControllerAsync()
    {
        Check(typeof(InterviewsController).GetCustomAttribute<AuthorizeAttribute>() is not null
            && typeof(InterviewsController).GetMethod(nameof(InterviewsController.Respond))!
                .GetCustomAttribute<HttpPutAttribute>()?.Template == "{interviewId:long}/response",
            "Interview response is an authorized PUT endpoint.");

        var userId = Guid.NewGuid();
        var request = new RespondInterviewRequestDto { Response = "CONFIRMED", ResponseNote = "See you there" };
        foreach (var idClaim in new[] { ClaimTypes.NameIdentifier, "sub" })
        {
            var service = new StubResponses();
            var controller = Controller(service, "Candidate", idClaim, userId.ToString());
            var result = await controller.Respond(14, request, default);
            Check(result is OkObjectResult { Value: InterviewScheduleDto { Id: 14, Status: "CONFIRMED" } }
                && service.Calls == 1 && service.UserId == userId,
                $"Candidate identified by {idClaim} may respond to their interview.");
        }

        foreach (var accountType in new string?[] { "Employer", "Admin", null })
        {
            var service = new StubResponses();
            var result = await Controller(service, accountType, "sub", userId.ToString()).Respond(14, request, default);
            Check(result is ObjectResult { StatusCode: 403 } && service.Calls == 0,
                $"Non-candidate role {accountType ?? "missing"} cannot answer interviews.");
        }

        foreach (var invalidId in new string?[] { null, "invalid-guid", Guid.Empty.ToString() })
        {
            var service = new StubResponses();
            var result = await Controller(service, "Candidate", "sub", invalidId).Respond(14, request, default);
            Check(result is UnauthorizedObjectResult && service.Calls == 0,
                "Missing, malformed or empty candidate identity cannot reach response service.");
        }

        foreach (var (error, statusCode) in new[]
        {
            (InterviewResponseError.NotFound, 404),
            (InterviewResponseError.Conflict, 409),
            (InterviewResponseError.InvalidRequest, 400)
        })
        {
            var service = new StubResponses { Error = error };
            var result = await Controller(service, "Candidate", "sub", userId.ToString()).Respond(14, request, default);
            Check(result is ObjectResult response && response.StatusCode == statusCode && service.Calls == 1,
                $"Controller maps interview response error {error} to HTTP {statusCode}.");
        }
    }

    private static async Task CheckPersistenceAsync()
    {
        var userId = Guid.NewGuid();
        foreach (var invalid in new[]
        {
            new RespondInterviewRequestDto { Response = "RESCHEDULE" },
            new RespondInterviewRequestDto { Response = "" },
            new RespondInterviewRequestDto { Response = "CONFIRMED", ResponseNote = new string('a', 1001) },
            new RespondInterviewRequestDto { Response = "CONFIRMED", RequestedNewTime = DateTimeOffset.UtcNow.AddDays(1) }
        })
        {
            var database = new InterviewDatabase();
            await using var context = CreateContext(database);
            await RejectAsync(() => new InterviewResponseService(context).RespondAsync(userId, 14, invalid),
                InterviewResponseError.InvalidRequest, "Invalid response, oversized note and unsupported time proposal are rejected.");
            Check(database.ReadCount == 0 && database.UpdateCount == 0, "Invalid interview request does not query or update the database.");
        }

        foreach (var response in new[] { "CONFIRMED", "DECLINED" })
        {
            var database = new InterviewDatabase();
            await using var context = CreateContext(database);
            var result = await new InterviewResponseService(context).RespondAsync(userId, 14,
                new RespondInterviewRequestDto { Response = response, ResponseNote = "  Thank you  " });
            Check(result.Status == response && result.ResponseNote == "Thank you" && result.RespondedAt.HasValue
                && database.UpdateCount == 1,
                $"Future owned proposal can be {response} with normalized note and response timestamp.");
            Check(database.ReadSql.Contains("\"UserId\"", StringComparison.Ordinal)
                && database.ReadParameters.Contains(userId), "Interview lookup scopes ownership to candidate user ID.");
            Check(database.UpdateSql.Contains("\"UserId\"", StringComparison.Ordinal)
                && database.UpdateSql.Contains("'INTERVIEW'", StringComparison.Ordinal)
                && database.UpdateSql.Contains("'PROPOSED'", StringComparison.Ordinal)
                && database.UpdateSql.Contains("\"ScheduledStart\" > now()", StringComparison.Ordinal)
                && database.UpdateSql.Contains("\"ScheduledStart\" =", StringComparison.Ordinal)
                && database.UpdateSql.Contains("\"UpdatedAt\" =", StringComparison.Ordinal)
                && database.UpdateParameters.Contains(userId)
                && database.UpdateParameters.Contains(database.ScheduledStart)
                && database.UpdateParameters.Contains(database.UpdatedAt),
                "Atomic response UPDATE includes owner, application status, proposal status, future time and observed version guards.");
        }

        var blankNoteDatabase = new InterviewDatabase();
        await using (var context = CreateContext(blankNoteDatabase))
        {
            var result = await new InterviewResponseService(context).RespondAsync(userId, 14,
                new RespondInterviewRequestDto { Response = "DECLINED", ResponseNote = "   " });
            Check(result.ResponseNote is null, "A blank optional response note is stored as null.");
        }

        // The reader deliberately has no owner-matching row, just as the owner-scoped
        // SELECT returns for another candidate's interview or a nonexistent ID.
        var missingDatabase = new InterviewDatabase { HasOwnedRow = false };
        await using (var context = CreateContext(missingDatabase))
        {
            await RejectAsync(() => new InterviewResponseService(context).RespondAsync(userId, 14,
                new RespondInterviewRequestDto { Response = "CONFIRMED" }), InterviewResponseError.NotFound,
                "Missing and non-owned interview lookup returns indistinguishable not-found error.");
            Check(missingDatabase.UpdateCount == 0, "A non-owned or missing interview is never updated.");
        }

        foreach (var status in new[] { "CANCELLED", "CONFIRMED", "DECLINED", "COMPLETED" })
        {
            var database = new InterviewDatabase { Status = status };
            await using var context = CreateContext(database);
            await RejectAsync(() => new InterviewResponseService(context).RespondAsync(userId, 14,
                new RespondInterviewRequestDto { Response = "CONFIRMED" }), InterviewResponseError.Conflict,
                $"Existing {status} interview rejects a response, including identical retries.");
            Check(database.UpdateCount == 0, "A closed or answered interview does not issue an UPDATE.");
        }

        foreach (var database in new[]
        {
            new InterviewDatabase { ScheduledStart = DateTimeOffset.UtcNow.AddMinutes(-1) },
            new InterviewDatabase { ApplicationStatus = "REJECTED" }
        })
        {
            await using var context = CreateContext(database);
            await RejectAsync(() => new InterviewResponseService(context).RespondAsync(userId, 14,
                new RespondInterviewRequestDto { Response = "DECLINED" }), InterviewResponseError.Conflict,
                "Past interview and application outside INTERVIEW reject responses.");
            Check(database.UpdateCount == 0, "Past or inactive application cannot write a response.");
        }

        var staleDatabase = new InterviewDatabase { AffectedRows = 0 };
        await using (var context = CreateContext(staleDatabase))
        {
            await RejectAsync(() => new InterviewResponseService(context).RespondAsync(userId, 14,
                new RespondInterviewRequestDto { Response = "CONFIRMED" }), InterviewResponseError.Conflict,
                "A proposal cancelled, changed or answered between read and UPDATE returns conflict.");
            Check(staleDatabase.UpdateCount == 1, "A stale response makes one guarded write attempt and never retries unconditionally.");
        }
    }

    private static AppDbContext CreateContext(InterviewDatabase database) => new(new DbContextOptionsBuilder<AppDbContext>()
        // Every open and command is intercepted below; this fixture cannot contact a database.
        .UseNpgsql("Host=offline.invalid;Database=offline;Username=offline;Password=offline", options => options.UseVector())
        .AddInterceptors(new NoDatabaseConnection(), database)
        .Options);

    private static InterviewsController Controller(StubResponses service, string? accountType, string idClaim, string? id)
    {
        var claims = new List<Claim>();
        if (accountType is not null) claims.Add(new Claim("account_type", accountType));
        if (id is not null) claims.Add(new Claim(idClaim, id));
        return new InterviewsController(service)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "offline")) }
            }
        };
    }

    private static async Task RejectAsync(Func<Task> operation, InterviewResponseError expected, string description)
    {
        try { await operation(); }
        catch (InterviewResponseException error) when (error.Error == expected) { Check(true, description); return; }
        throw new InvalidOperationException($"FAIL: {description}");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"FAIL: {description}");
        Console.WriteLine($"PASS: {description}");
    }

    private sealed class StubResponses : IInterviewResponseService
    {
        public int Calls { get; private set; }
        public Guid UserId { get; private set; }
        public long InterviewId { get; private set; }
        public RespondInterviewRequestDto? Request { get; private set; }
        public InterviewResponseError? Error { get; init; }

        public Task<InterviewScheduleDto> RespondAsync(Guid candidateUserId, long interviewId,
            RespondInterviewRequestDto request, CancellationToken cancellationToken = default)
        {
            Calls++;
            UserId = candidateUserId;
            InterviewId = interviewId;
            Request = request;
            if (Error.HasValue) throw new InterviewResponseException(Error.Value, "Offline interview failure.");
            return Task.FromResult(new InterviewScheduleDto
            {
                Id = interviewId, Status = request.Response, ResponseNote = request.ResponseNote, RespondedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private sealed class NoDatabaseConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class InterviewDatabase : DbCommandInterceptor
    {
        public bool HasOwnedRow { get; init; } = true;
        public string Status { get; init; } = "PROPOSED";
        public string ApplicationStatus { get; init; } = "INTERVIEW";
        public DateTimeOffset ScheduledStart { get; init; } = DateTimeOffset.UtcNow.AddDays(2);
        public DateTimeOffset UpdatedAt { get; } = DateTimeOffset.UtcNow.AddHours(-1);
        public int AffectedRows { get; init; } = 1;
        public int ReadCount { get; private set; }
        public int UpdateCount { get; private set; }
        public string ReadSql { get; private set; } = string.Empty;
        public string UpdateSql { get; private set; } = string.Empty;
        public object?[] ReadParameters { get; private set; } = [];
        public object?[] UpdateParameters { get; private set; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            ReadSql = command.CommandText;
            ReadParameters = command.Parameters.Cast<DbParameter>().Select(item => item.Value).ToArray();
            var table = new DataTable();
            table.Columns.Add("Id", typeof(long));
            table.Columns.Add("ApplicationId", typeof(long));
            table.Columns.Add("ScheduledStart", typeof(DateTimeOffset));
            table.Columns.Add("Note", typeof(string));
            table.Columns.Add("Status", typeof(string));
            table.Columns.Add("UpdatedAt", typeof(DateTimeOffset));
            table.Columns.Add("ApplicationStatus", typeof(string));
            if (HasOwnedRow) table.Rows.Add(14L, 7L, ScheduledStart, "Interview proposal", Status, UpdatedAt, ApplicationStatus);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            UpdateCount++;
            UpdateSql = command.CommandText;
            UpdateParameters = command.Parameters.Cast<DbParameter>().Select(item => item.Value).ToArray();
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(AffectedRows));
        }
    }
}
