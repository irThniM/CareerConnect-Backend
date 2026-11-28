using System.Data;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using CareerConnect.Api.Controllers;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

internal static class AdminRecruitingChecks
{
    public static async Task RunAsync()
    {
        var commands = new RecruitingDatabase();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=offline.invalid;Database=offline;Username=offline;Password=offline", options => options.UseVector())
            .AddInterceptors(new NoConnection(), commands).Options);
        var adminId = Guid.NewGuid();
        var controller = new AdminRecruitingController(db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        foreach (var role in new[] { "Candidate", "Employer" })
        {
            controller.HttpContext.User = Principal(adminId, role);
            Check(await controller.Insights() is ForbidResult && await controller.Jobs(null, null) is ForbidResult
                && await controller.JobDetails(12, default) is ForbidResult && commands.Reads.Count == 0,
                $"{role} cannot query platform recruiting insights or inspect job details.");
        }

        controller.HttpContext.User = Principal(adminId, "Admin");
        Check(await controller.Insights(31) is BadRequestObjectResult && commands.Reads.Count == 0,
            "Admin recruiting insights only accept 7, 30 or 90 days.");
        var insights = await controller.Insights(7);
        Check(insights is OkObjectResult value && JsonSerializer.Serialize(value.Value).Contains("\"invitedApplications\":3")
            && commands.Reads.Single().Contains("\"SourceType\"")
            && commands.Reads.Single().Contains("employer_support_tickets"),
            "Recruiting insights query the application source and work queue with aggregate counts.");

        Check(await controller.Jobs(null, null, int.MaxValue) is BadRequestObjectResult,
            "Job monitoring rejects a page index that could overflow the offset.");
        var jobs = await controller.Jobs("backend", "EXPIRING", 2);
        Check(jobs is OkObjectResult && commands.Reads.TakeLast(2).All(sql =>
                sql.Contains("\"ApplicationDeadline\"") && sql.Contains("\"CreatedAt\"") && sql.Contains("COALESCE")),
            "Job monitoring uses the configured deadline with a legacy fallback for expiring listings.");
        Check(await controller.JobDetails(12, default) is NotFoundObjectResult
            && commands.Reads.Last().Contains("\"JobDescription\"")
            && !commands.Reads.Last().Contains("Resume", StringComparison.OrdinalIgnoreCase)
            && !commands.Reads.Last().Contains("\"CandidateProfileId\""),
            "Admin job inspection returns job content and counts within its authorization boundary.");
    }

    private static ClaimsPrincipal Principal(Guid user, string role) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, user.ToString()), new Claim("account_type", role)], "offline"));

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }

    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result) => throw new InvalidOperationException("Recruiting requests must use asynchronous SQL.");

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class RecruitingDatabase : DbCommandInterceptor
    {
        public List<string> Reads { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var sql = command.CommandText;
            Reads.Add(sql);
            var table = new DataTable();
            if (sql.Contains("employer_support_tickets", StringComparison.Ordinal))
            {
                for (var i = 0; i < 10; i++) table.Columns.Add($"metric{i}", typeof(int));
                table.Rows.Add(9, 7, 3, 5, 3, 4, 2, 1, 1, 2);
            }
            else if (sql.StartsWith("SELECT EXISTS", StringComparison.Ordinal))
            {
                table.Columns.Add("exists", typeof(bool));
                table.Rows.Add(true);
            }
            else if (sql.StartsWith("SELECT count(", StringComparison.OrdinalIgnoreCase))
            {
                table.Columns.Add("count", typeof(int));
                table.Rows.Add(25);
            }
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }
    }
}
