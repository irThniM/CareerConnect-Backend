using System.Data;
using System.Data.Common;
using System.Security.Claims;
using CareerConnect.Api.Controllers;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

internal static class FeedChecks
{
    public static async Task RunAsync()
    {
        var commands = new FeedCommands();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=offline.invalid;Database=unused;Username=unused;Password=unused", builder => builder.UseVector())
            .AddInterceptors(commands, new OfflineConnection()).Options;
        await using var db = new AppDbContext(options);
        var api = new FeedController(db) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        Check(await api.List(null, null, saved: true) is UnauthorizedResult && commands.Sql.Length == 0,
            "Anonymous users cannot read saved feed posts.");

        var user = Guid.NewGuid();
        api.HttpContext.User = Principal(user, "Candidate");
        Check(await api.List("50% discount_", "#Frontend", saved: true, before: 25) is OkObjectResult
            && commands.Sql.Contains("ILIKE", StringComparison.Ordinal)
            && commands.Sql.Contains("feed_post_interactions", StringComparison.Ordinal)
            && commands.Sql.Contains("Tags", StringComparison.Ordinal)
            && commands.Arguments.Any(value => Equals(value, "frontend") || value is string[] tags && tags.SequenceEqual(new[] { "frontend" }))
            && commands.Arguments.Contains(user)
            && commands.Arguments.Contains("%50\\% discount\\_%"),
            "PostgreSQL query translates keyword, tag, cursor and private bookmark filters together.");

        Check(await api.Edit(1, new FeedController.PostInput("Test", "Body", ["cv"]), CancellationToken.None) is NotFoundResult
            && commands.Sql.Contains("AuthorUserId", StringComparison.Ordinal) && commands.Arguments.Contains(user),
            "Editing another author's post is blocked by the update predicate.");

        api.HttpContext.User = Principal(user, "Admin");
        Check(await api.Create(new FeedController.PostInput("Test", "Body", []), CancellationToken.None) is ForbidResult,
            "Administrator moderation credentials cannot create member posts.");
        Check(await api.Remove(1, CancellationToken.None) is NotFoundResult
            && commands.Sql.Contains("UPDATE feed_posts", StringComparison.Ordinal)
            && (commands.Sql.Contains("HIDDEN", StringComparison.Ordinal) || commands.Arguments.Contains("HIDDEN")),
            "Moderation hides a post instead of deleting its database row.");
    }

    private static ClaimsPrincipal Principal(Guid id, string role) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, id.ToString()), new Claim("account_type", role)], "offline"));

    private static void Check(bool condition, string title)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + title);
        Console.WriteLine("PASS: " + title);
    }

    private sealed class OfflineConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class FeedCommands : DbCommandInterceptor
    {
        public string Sql { get; private set; } = "";
        public object?[] Arguments { get; private set; } = [];

        private void Record(DbCommand command)
        {
            Sql = command.CommandText;
            Arguments = command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).ToArray();
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(new DataTable().CreateDataReader()));
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
        }
    }
}
