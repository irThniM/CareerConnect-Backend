using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using CareerConnect.Api.Auth;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.Applications.Requests;
using CareerConnect.Application.Applications.Responses;
using CareerConnect.Application.Applications.Services;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

internal static class DirectRecruitmentChecks
{
    public static async Task RunAsync()
    {
        var application = new JobApplication
        {
            EmployerLabels = ["Screening"],
            Job = new Job
            {
                Status = "OPEN", ApplicationDeadline = DateTime.UtcNow.AddDays(1),
                Company = new CompanyProfile { CompanyName = "Test Company", ContactEmail = "company@example.test", PhoneNumber = "0901234567" }
            },
            CandidateProfile = new CandidateProfile
            {
                FullName = "Test Candidate", PhoneNumber = "0912345678",
                User = new User { Email = "candidate@example.test" }
            }
        };
        var map = typeof(ApplicationService).GetMethod("ToSummary", BindingFlags.NonPublic | BindingFlags.Static)!;
        var candidate = (ApplicationSummaryDto)map.Invoke(null, new object?[] { application, null, false })!;
        var employer = (ApplicationSummaryDto)map.Invoke(null, new object?[] { application, null, true })!;
        Check(candidate.CandidateEmail is null && candidate.CandidatePhoneNumber is null
            && candidate.CompanyContactEmail == "company@example.test" && candidate.CompanyPhoneNumber == "0901234567",
            "Candidate view receives company contacts without exposing employer-only candidate contact fields.");
        Check(employer.CandidateEmail == "candidate@example.test" && employer.CandidatePhoneNumber == "0912345678",
            "Authorized employer application summary contains the applicant contact details.");
        Check(candidate.EmployerLabels is null && employer.EmployerLabels is ["Screening"],
            "Internal labels are returned only to the employer application view.");
        application.Job.ApplicationDeadline = DateTime.UtcNow.AddSeconds(-1);
        var expired = (ApplicationSummaryDto)map.Invoke(null, new object?[] { application, null, false })!;
        Check(expired.JobStatus == "EXPIRED", "Previously submitted application stays visible with the expired job state.");

        var noMutations = DispatchProxy.Create<IApplicationService, NoRecruitmentMutationProxy>();
        var controller = new ApplicationsController(noMutations)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim("account_type", "Candidate"), new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())
                }, "offline-test"))
            } }
        };
        var result = await controller.ChangeStatus(1, new ChangeApplicationStatusRequestDto { NewStatus = "HIRED" }, default);
        Check(result is ObjectResult { StatusCode: 403 }, "Candidates cannot update employer recruitment statuses.");
        CheckEmployerMembershipAccess();
        await CheckJoinCompanyDirectoryAsync();
        await CheckEmployerVerificationPolicyAsync();
    }

    private static async Task CheckEmployerVerificationPolicyAsync()
    {
        var query = new EmployerVerificationQuery();
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(new ApplicationResumeSnapshotChecks.OfflineConnection(), provider => provider.UseVector())
            .AddInterceptors(query).Options);
        var handler = new EmployerVerificationHandler(context);
        var requirement = new EmployerVerificationPolicy();
        AuthorizationHandlerContext ForRole(string role) => new([requirement], new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("account_type", role), new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "offline-test")), null);

        var unverified = ForRole("Employer");
        await handler.HandleAsync(unverified);
        Check(!unverified.HasSucceeded && query.LastQuery.Contains("LicensePdfUrl", StringComparison.Ordinal)
            && query.LastQuery.Contains("company_members", StringComparison.Ordinal),
            "Employer endpoints require a live membership, verified email and a stored business license.");

        query.Verified = true;
        var verified = ForRole("Employer");
        await handler.HandleAsync(verified);
        Check(verified.HasSucceeded, "A verified employer can proceed to the existing endpoint permission checks.");

        var reads = query.Reads;
        var candidate = ForRole("Candidate");
        await handler.HandleAsync(candidate);
        Check(candidate.HasSucceeded && reads == query.Reads, "Company verification does not apply to candidates on shared endpoints.");
    }

    private sealed class EmployerVerificationQuery : DbCommandInterceptor
    {
        public bool Verified { get; set; }
        public string LastQuery { get; private set; } = string.Empty;
        public int Reads { get; private set; }

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result) =>
            InterceptionResult<DbCommand>.SuppressWithResult(new ApplicationResumeSnapshotChecks.OfflineCommand());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Reads++;
            LastQuery = command.CommandText;
            var rows = new DataTable();
            rows.Columns.Add("exists", typeof(bool));
            rows.Rows.Add(Verified);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(rows.CreateDataReader()));
        }
    }

    private static async Task CheckJoinCompanyDirectoryAsync()
    {
        var directory = new JoinCompanyDirectoryQuery();
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(new ApplicationResumeSnapshotChecks.OfflineConnection(), provider => provider.UseVector())
            .AddInterceptors(directory).Options);
        var controller = new EmployerWorkspaceController(context);
        var result = (OkObjectResult)await controller.SearchJoinCompanies(null, default, 1);
        var json = JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var companies = json.GetProperty("items");
        Check(companies.GetArrayLength() == 8 && json.GetProperty("hasNextPage").GetBoolean()
            && companies[0].GetProperty("logoUrl").GetString() == "https://res.cloudinary.com/example/company.png"
            && !companies[0].TryGetProperty("contactEmail", out _),
            "The initial company directory displays logos and limits each page to public company information.");
        Check(directory.Sql.Contains("company_members", StringComparison.Ordinal)
            && directory.Sql.Contains("'OWNER'", StringComparison.Ordinal)
            && directory.Sql.Contains("'ACTIVE'", StringComparison.Ordinal)
            && !directory.Sql.Contains("ILIKE", StringComparison.Ordinal), "Browsing works without a query and still uses the verified-company filter.");

        await controller.SearchJoinCompanies("012-345-6789", default, 1);
        Check(directory.Sql.Contains("ILIKE", StringComparison.Ordinal)
            && directory.Values.Contains("0123456789"), "The company directory searches by name and normalizes tax codes.");
    }

    private sealed class JoinCompanyDirectoryQuery : DbCommandInterceptor
    {
        public string Sql { get; private set; } = string.Empty;
        public object?[] Values { get; private set; } = [];

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result) =>
            InterceptionResult<DbCommand>.SuppressWithResult(new ApplicationResumeSnapshotChecks.OfflineCommand());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sql = command.CommandText;
            Values = command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).ToArray();
            var rows = new DataTable();
            rows.Columns.Add("Id", typeof(long));
            foreach (var column in new[] { "CompanyName", "TaxCode", "LogoUrl", "Industry" }) rows.Columns.Add(column);
            for (var i = 1L; i <= 9; i++)
                rows.Rows.Add(i, $"Company {i}", "0123456789", "https://res.cloudinary.com/example/company.png", "Software");
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(rows.CreateDataReader()));
        }
    }

    private static void CheckEmployerMembershipAccess()
    {
        var policy = typeof(CompanyMembershipSelection)
            .GetMethod("EmployerPortalDenial", BindingFlags.NonPublic | BindingFlags.Static)!;

        string? Denial(string role, string memberStatus, string companyStatus) => (string?)policy.Invoke(null,
            [new CompanyMember
            {
                MemberRole = role, Status = memberStatus,
                CompanyProfile = new CompanyProfile { Status = companyStatus }
            }]);

        Check(Denial("RECRUITER", "PENDING", "ACTIVE") is not null
            && Denial("RECRUITER", "REJECTED", "ACTIVE") is not null,
            "Email verification alone does not grant pending or rejected recruiters an employer session.");
        Check(Denial("RECRUITER", "ACTIVE", "ACTIVE") is null
            && Denial("RECRUITER", "ACTIVE", "SUSPENDED") is not null,
            "An approved recruiter has access only while the company is active.");
        Check(Denial("OWNER", "PENDING", "PENDING") is null,
            "A new company owner can sign in to complete business license verification.");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"FAIL: {description}");
        Console.WriteLine($"PASS: {description}");
    }
}

public class NoRecruitmentMutationProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        throw new InvalidOperationException("A denied recruitment request must not reach the mutation service.");
}
