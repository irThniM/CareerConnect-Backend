using System.Data;
using System.Data.Common;
using System.Security.Claims;
using CareerConnect.Api.Controllers;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

internal static class JobOfferChecks
{
    public static async Task RunAsync()
    {
        var now = new DateTimeOffset(2026, 11, 24, 5, 0, 0, TimeSpan.Zero);
        var waiting = new JobOffer { Status = "PENDING", RespondBy = now };
        Check(JobOfferWorkflow.EffectiveStatus(waiting, now.AddTicks(-1)) == "PENDING"
            && JobOfferWorkflow.EffectiveStatus(waiting, now) == "EXPIRED",
            "A pending offer expires at the exact deadline.");
        Check(JobOfferWorkflow.Transition("PENDING", true, "ACCEPT") == "ACCEPTED"
            && JobOfferWorkflow.Transition("PENDING", false, "HIRE") is null
            && JobOfferWorkflow.Transition("ACCEPTED", false, "HIRE") == "HIRED"
            && JobOfferWorkflow.ApplicationStatusAfter("HIRED") == "HIRED",
            "A candidate acceptance and an employer hire are distinct steps.");
        Check(JobOfferWorkflow.Transition("PENDING", true, "DECLINE") == "DECLINED"
            && JobOfferWorkflow.Transition("PENDING", false, "WITHDRAW") == "WITHDRAWN"
            && JobOfferWorkflow.Transition("EXPIRED", true, "ACCEPT") is null
            && JobOfferWorkflow.Transition("ACCEPTED", false, "WITHDRAW") is null
            && JobOfferWorkflow.ApplicationStatusAfter("DECLINED") == "REVIEWING"
            && JobOfferWorkflow.ApplicationStatusAfter("WITHDRAWN") == "REVIEWING"
            && JobOfferWorkflow.CanSend("REVIEWING") && !JobOfferWorkflow.CanSend("HIRED"),
            "Declining or withdrawing returns an application to review, and expired offers cannot be accepted.");

        var database = new OfferDatabase();
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=offline.invalid;Database=offline;Username=offline;Password=offline", options => options.UseVector())
            .AddInterceptors(new NoConnection(), database).Options);
        var controller = new JobOffersController(context)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var user = Guid.NewGuid();
        var badOffer = new JobOffersController.SendOfferInput(0, default, default, null);
        var accept = new JobOffersController.OfferAction("ACCEPT");
        var hire = new JobOffersController.OfferAction("HIRE");

        controller.HttpContext.User = Principal(user, "Admin");
        Check(await controller.List(null, null, default) is ForbidResult && database.Sql.Count == 0,
            "Admin cannot list private offer salary terms.");

        controller.HttpContext.User = Principal(user, "Candidate");
        Check(await controller.Send(4, badOffer, default) is ForbidResult
            && await controller.Decide(4, hire, default) is ForbidResult && database.Sql.Count == 0,
            "Candidates cannot create offers or confirm a hire.");
        Check(await controller.List(null, null, default) is OkObjectResult
            && database.Sql.Last().Contains("candidate_profiles") && database.Sql.Last().Contains("\"UserId\"")
            && database.Sql.Last().Contains("job_offers"),
            "The candidate list translates to a query scoped to the owning candidate.");
        Check(await controller.Respond(55, accept, default) is NotFoundObjectResult
            && database.Sql.Last().Contains("candidate_profiles") && database.Sql.Last().Contains("\"LicensePdfUrl\""),
            "A response checks candidate ownership and company verification before starting a write.");

        controller.HttpContext.User = Principal(user, "Employer");
        var reads = database.Sql.Count;
        Check(await controller.Respond(4, accept, default) is ForbidResult
            && await controller.Send(4, badOffer, default) is BadRequestObjectResult && database.Sql.Count == reads,
            "An employer cannot answer for an applicant, and invalid offer terms fail before querying.");
        Check(await controller.List(null, null, default) is OkObjectResult
            && database.Sql.Last().Contains("company_members") && database.Sql.Last().Contains("\"LicensePdfUrl\""),
            "The employer list translates to a query scoped to the verified current company.");
        Check(await controller.List(54, null, default) is NotFoundObjectResult,
            "A missing or out-of-scope application has no offer workspace.");
    }

    private static ClaimsPrincipal Principal(Guid user, string type) =>
        new(new ClaimsIdentity([new Claim("sub", user.ToString()), new Claim("account_type", type)], "offline"));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }

    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result) => throw new InvalidOperationException("Offer requests must use asynchronous SQL.");

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class OfferDatabase : DbCommandInterceptor
    {
        public List<string> Sql { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sql.Add(command.CommandText);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(new DataTable().CreateDataReader()));
        }
    }
}
