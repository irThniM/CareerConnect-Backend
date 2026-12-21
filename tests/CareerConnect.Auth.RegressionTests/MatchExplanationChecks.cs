using System.Security.Claims;
using System.Reflection;
using System.Data;
using System.Data.Common;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.AiMatching.Services;
using CareerConnect.Application.Applications.Exceptions;
using CareerConnect.Application.Applications.Services;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Pgvector.EntityFrameworkCore;

internal static class MatchExplanationChecks
{
    public static async Task RunAsync()
    {
        var required = new[]
        {
            new MatchSkillEvidence(11, "React"),
            new MatchSkillEvidence(12, "TypeScript"),
            new MatchSkillEvidence(13, "SQL"),
            new MatchSkillEvidence(13, "SQL") // Imported duplicate must not change the denominator.
        };
        var result = MatchExplanationBuilder.Build(68, required, new long[] { 11, 12, 99 }, sameArea: true);
        Check(result is { SemanticScore: 68, SkillScore: 67, MatchedSkillCount: 2, RequiredSkillCount: 3, TotalScore: null }
            && result.MatchedSkills.SequenceEqual(new[] { "React", "TypeScript" })
            && result.MissingSkills.SequenceEqual(new[] { "SQL" }),
            "Canonical skill IDs yield two supported skills, one not shown in the current profile and no invented composite score.");
        Check(result!.Explanation?.Contains("hồ sơ hiện tại", StringComparison.OrdinalIgnoreCase) == true
            && result.Explanation.Contains("không phải xác suất được tuyển", StringComparison.OrdinalIgnoreCase)
            && result.ExperienceScore is null && result.EducationScore is null && result.LocationScore is null,
            "Explanation states its evidence and leaves unavailable score components unknown.");

        var noVector = MatchExplanationBuilder.Build(null, required.Take(1), Array.Empty<long>());
        Check(noVector is { SemanticScore: null, SkillScore: 0 }
            && noVector.MissingSkills.SequenceEqual(new[] { "React" }),
            "Absent embedding keeps semantic score unknown while a genuinely missing catalog skill scores zero.");
        Check(MatchExplanationBuilder.Build(92, Array.Empty<MatchSkillEvidence>(), Array.Empty<long>()) is null,
            "Similarity alone cannot fabricate a concrete matching explanation.");
        var sameLabelDifferentId = MatchExplanationBuilder.Build(null,
            new[] { new MatchSkillEvidence(11, "React"), new MatchSkillEvidence(21, "React") },
            new long[] { 11 });
        Check(sameLabelDifferentId is { SkillScore: null, MatchedSkillCount: null, RequiredSkillCount: null }
            && sameLabelDifferentId.MatchedSkills.Count == 0
            && sameLabelDifferentId.MissingSkills.Count == 0
            && sameLabelDifferentId.Explanation?.Contains("trùng tên", StringComparison.OrdinalIgnoreCase) == true,
            "Equal display names with different catalog IDs are omitted instead of making contradictory claims.");
        var longSkillList = Enumerable.Range(1, 30).Select(id => new MatchSkillEvidence(id, $"Skill {id}"));
        var longMatch = MatchExplanationBuilder.Build(75, longSkillList, Enumerable.Range(1, 25).Select(id => (long)id));
        Check(longMatch is { MatchedSkillCount: 25, RequiredSkillCount: 30 }
            && longMatch.MatchedSkills.Count == 20,
            "The summary counts all skills even when visible evidence is capped.");
        var areaOnly = MatchExplanationBuilder.Build(null, Array.Empty<MatchSkillEvidence>(), Array.Empty<long>(), sameArea: true);
        Check(areaOnly is { SkillScore: null, SemanticScore: null }
            && areaOnly.Explanation?.Contains("Khu vực", StringComparison.Ordinal) == true,
            "A known area match can be explained without inventing skill or vector scores.");
        var remoteOnly = MatchExplanationBuilder.Build(null, Array.Empty<MatchSkillEvidence>(),
            Array.Empty<long>(), remote: true);
        Check(remoteOnly is { TotalScore: null, SemanticScore: null, SkillScore: null, WorkModeScore: null }
            && remoteOnly.Explanation?.Contains("làm việc từ xa", StringComparison.OrdinalIgnoreCase) == true,
            "A remote job can state its factual work mode without implying candidate fit or creating a score.");

        var denied = new ApplicationsController(DispatchProxy.Create<IApplicationService, NoRecruitmentMutationProxy>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim("account_type", "Candidate"),
                        new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())
                    }, "offline-test"))
                }
            }
        };
        var deniedResult = await denied.GetEmployerApplications(1, CancellationToken.None);
        Check(deniedResult is ObjectResult { StatusCode: 403 },
            "Candidate role cannot request employer application explanations or reach their data service.");

        var sql = new ForeignJobGate();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=offline.invalid;Database=unused;Username=unused;Password=unused", options => options.UseVector())
            .AddInterceptors(sql, new OfflineConnection()).Options);
        var service = new ApplicationService(db, DispatchProxy.Create<IResumeStorageService, NoRecruitmentMutationProxy>());
        try { await service.GetEmployerApplicationsAsync(Guid.NewGuid(), 51, CancellationToken.None); }
        catch (ApplicationWorkflowException ex) when (ex.Error == ApplicationWorkflowError.EmployerAccessDenied)
        {
            Check(sql.Queries.Count == 2
                && sql.Queries[0].Contains("company_members", StringComparison.Ordinal)
                && sql.Queries[1].Contains("jobs", StringComparison.Ordinal)
                && sql.Queries.All(query => !query.Contains("candidate_skills", StringComparison.Ordinal)
                    && !query.Contains("job_profiles", StringComparison.Ordinal)),
                "A foreign employer job is rejected before any candidate skill or match evidence is queried.");
            return;
        }
        throw new InvalidOperationException("FAIL: Foreign employer must not reach applicant match evidence.");
    }

    private sealed class ForeignJobGate : DbCommandInterceptor
    {
        public List<string> Queries { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Queries.Add(command.CommandText);
            var table = new DataTable();
            if (command.CommandText.Contains("company_members", StringComparison.Ordinal))
            {
                table.Columns.Add("CompanyId", typeof(long));
                table.Rows.Add(42L);
            }
            else if (command.CommandText.Contains("jobs", StringComparison.Ordinal)
                && command.CommandText.Contains("EXISTS", StringComparison.Ordinal))
            {
                table.Columns.Add("exists", typeof(bool));
                table.Rows.Add(false);
            }
            else throw new InvalidOperationException("Unexpected query before employer ownership check.");
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }
    }

    private sealed class OfflineConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + description);
        Console.WriteLine("PASS: " + description);
    }
}
