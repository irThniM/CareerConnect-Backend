using System.Data;
using System.Data.Common;
using System.Security.Claims;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.Auth.Requests;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Auth;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

internal static class AccountSettingsChecks
{
    private const string CurrentPassword = "current-password";
    private static readonly string CurrentHash = BCrypt.Net.BCrypt.HashPassword(CurrentPassword, 4);

    public static async Task RunAsync()
    {
        foreach (var request in new ChangePasswordRequestDto?[]
        {
            null,
            Request(current: ""),
            Request(current: new string('a', 1025)),
            Request(next: "short"),
            Request(next: new string(' ', 8)),
            Request(next: new string('a', 73)),
            Request(next: new string('ạ', 25))
        })
        {
            var fixture = new PasswordFixture();
            Check(await Invoke(fixture, request) is BadRequestObjectResult && fixture.Reads == 0 && fixture.Writes.Count == 0,
                "Invalid password inputs, including Unicode above BCrypt's byte limit, are rejected before database access.");
        }

        var invalidIdentity = new PasswordFixture();
        Check(await Invoke(invalidIdentity, Request(), authenticated: false) is UnauthorizedObjectResult
            && invalidIdentity.Reads == 0, "Password changes require a valid account identity.");

        foreach (var status in new[] { UserStatus.Unverified, UserStatus.Banned, UserStatus.Deleted })
        {
            var fixture = new PasswordFixture { Status = status };
            Check(await Invoke(fixture, Request()) is UnauthorizedObjectResult && fixture.Writes.Count == 0,
                $"An account with status {status} cannot change its password.");
        }
        var missingAccount = new PasswordFixture { AccountExists = false };
        Check(await Invoke(missingAccount, Request()) is UnauthorizedObjectResult && missingAccount.Writes.Count == 0,
            "A removed account cannot change its password.");

        foreach (var hash in new string?[] { null, "", "not-a-bcrypt-hash", "$2a$11$invalid" })
        {
            var fixture = new PasswordFixture { StoredHash = hash };
            Check(await Invoke(fixture, Request()) is BadRequestObjectResult && fixture.Writes.Count == 0,
                "Missing or malformed stored passwords produce a controlled response without writes.");
        }
        foreach (var request in new[] { Request(current: "wrong-password"), Request(next: CurrentPassword) })
        {
            var fixture = new PasswordFixture();
            Check(await Invoke(fixture, request) is BadRequestObjectResult && fixture.Writes.Count == 0,
                "The current password must match, and the new password must differ.");
        }

        var success = new PasswordFixture();
        var unicodePassword = new string('ạ', 24); // Exactly 72 UTF-8 bytes; 24 characters.
        Check(await Invoke(success, Request(next: unicodePassword)) is OkObjectResult
            && success.Commits == 1 && success.Rollbacks == 0
            && success.Writes.Count == 2 && success.SessionsRevoked
            && success.StoredHash != CurrentHash && BCrypt.Net.BCrypt.Verify(unicodePassword, success.StoredHash!),
            "A password at the UTF-8 boundary commits its new hash and refresh-session revocation together.");
        var userWrite = success.Writes[0];
        var sessionsWrite = success.Writes[1];
        Check(userWrite.Sql.StartsWith("UPDATE users", StringComparison.Ordinal)
            && userWrite.Sql.Contains("\"UpdatedAt\"", StringComparison.Ordinal)
            && userWrite.Sql.Contains("'Active'", StringComparison.Ordinal)
            && userWrite.Sql[userWrite.Sql.IndexOf("WHERE", StringComparison.Ordinal)..].Contains("\"PasswordHash\"", StringComparison.Ordinal)
            && userWrite.Parameters.Contains(CurrentHash) && userWrite.Parameters.Contains(success.UserId)
            && sessionsWrite.Sql.StartsWith("UPDATE user_sessions", StringComparison.Ordinal)
            && sessionsWrite.Sql.Contains("\"RevokedAt\" IS NULL", StringComparison.Ordinal)
            && sessionsWrite.Parameters.Contains(success.UserId)
            && userWrite.Transaction is OfflineTransaction && ReferenceEquals(userWrite.Transaction, sessionsWrite.Transaction),
            "Password replacement checks the active owner and original hash; only that account's live refresh sessions are revoked in the same transaction.");

        foreach (var failure in new[] { "conflict", "revoke", "commit" })
        {
            var fixture = new PasswordFixture { Failure = failure };
            var result = await Invoke(fixture, Request());
            Check((failure == "conflict" ? result is ConflictObjectResult : result is ObjectResult { StatusCode: 500 })
                && fixture.Commits == 0 && fixture.Rollbacks == 1
                && fixture.StoredHash == CurrentHash && !fixture.SessionsRevoked
                && fixture.Writes.Count == (failure == "conflict" ? 1 : 2),
                $"Password {failure} failure rolls back; concurrent changes cannot overwrite another password or revoke sessions independently.");
        }

        var cancelled = new PasswordFixture { Failure = "cancel" };
        try { await Invoke(cancelled, Request()); }
        catch (OperationCanceledException)
        {
            Check(cancelled.Commits == 0 && cancelled.Rollbacks == 1
                && cancelled.StoredHash == CurrentHash && !cancelled.SessionsRevoked,
                "Cancellation propagates and rolls back a partially executed password change.");
            return;
        }
        throw new InvalidOperationException("FAIL: Password cancellation must propagate.");
    }

    private static ChangePasswordRequestDto Request(string current = CurrentPassword, string next = "new-password")
        => new() { CurrentPassword = current, NewPassword = next };

    private static async Task<IActionResult> Invoke(PasswordFixture fixture, ChangePasswordRequestDto? request, bool authenticated = true)
    {
        await using var context = fixture.Context();
        var controller = new AccountSettingsController(context, new PasswordHasher(), NullLogger<AccountSettingsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(authenticated
                        ? new[] { new Claim(ClaimTypes.NameIdentifier, fixture.UserId.ToString()) } : [], "offline"))
                }
            }
        };
        return await controller.ChangePassword(request, CancellationToken.None);
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + description);
        Console.WriteLine("PASS: " + description);
    }

    private sealed record CapturedWrite(string Sql, object?[] Parameters, DbTransaction? Transaction);

    private sealed class PasswordFixture : DbCommandInterceptor
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public bool AccountExists { get; init; } = true;
        public UserStatus Status { get; init; } = UserStatus.Active;
        public string? StoredHash { get; set; } = CurrentHash;
        public string? Failure { get; init; }
        public int Reads, Commits, Rollbacks;
        public bool SessionsRevoked;
        public List<CapturedWrite> Writes { get; } = [];
        private string? pendingHash;
        private bool pendingRevocation;

        public AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(new OfflineDbConnection(), options => options.UseVector())
            .AddInterceptors(this, new OfflineTransactions(this)).Options);

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result)
            => InterceptionResult<DbCommand>.SuppressWithResult(new OfflineCommand());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (!command.CommandText.Contains("FROM users", StringComparison.Ordinal)
                || !command.CommandText.Contains("WHERE", StringComparison.Ordinal)
                || !command.Parameters.Cast<DbParameter>().Any(parameter => Equals(parameter.Value, UserId)))
                throw new InvalidOperationException("Unexpected offline password lookup.");
            var table = new DataTable();
            table.Columns.Add("PasswordHash", typeof(string));
            table.Columns.Add("Status", typeof(string));
            if (AccountExists) table.Rows.Add((object?)StoredHash ?? DBNull.Value, Status.ToString());
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var parameters = command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).ToArray();
            Writes.Add(new(command.CommandText, parameters, command.Transaction));
            if (command.Transaction is not OfflineTransaction)
                throw new InvalidOperationException("Offline password writes require a transaction.");
            if (command.CommandText.StartsWith("UPDATE users", StringComparison.Ordinal))
            {
                if (Failure == "conflict") return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
                pendingHash = parameters.OfType<string>().Single(value => value.StartsWith("$2", StringComparison.Ordinal) && value != CurrentHash);
            }
            else if (command.CommandText.StartsWith("UPDATE user_sessions", StringComparison.Ordinal))
            {
                if (Failure == "revoke") throw new InvalidOperationException("offline-revoke");
                if (Failure == "cancel") throw new OperationCanceledException("offline-cancel");
                pendingRevocation = true;
            }
            else throw new InvalidOperationException("Unexpected offline password write.");
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
        }

        public void Commit()
        {
            if (Failure == "commit") throw new InvalidOperationException("offline-commit");
            StoredHash = pendingHash;
            SessionsRevoked = pendingRevocation;
            Commits++;
        }

        public void Rollback()
        {
            pendingHash = null;
            pendingRevocation = false;
            Rollbacks++;
        }
    }

    // Every command/transaction uses an offline connection. Unexpected execution fails locally.
    private sealed class OfflineDbConnection : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = "Host=offline.invalid;Database=offline;Username=offline;Password=offline";
        public override string Database => "offline";
        public override string DataSource => "offline.invalid";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void Open() { }
        public override void Close() { }
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new InvalidOperationException("Offline transactions must be intercepted.");
        protected override DbCommand CreateDbCommand() => new OfflineCommand();
    }

    private sealed class OfflineCommand : DbCommand
    {
        private readonly NpgsqlCommand inner = new();
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }
        public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
        public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
        public override bool DesignTimeVisible { get => inner.DesignTimeVisible; set => inner.DesignTimeVisible = value; }
        public override UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbTransaction? DbTransaction { get; set; }
        protected override DbParameterCollection DbParameterCollection => inner.Parameters;
        protected override DbParameter CreateDbParameter() => inner.CreateParameter();
        public override void Cancel() { }
        public override void Prepare() => throw new InvalidOperationException("Offline commands must be intercepted.");
        public override int ExecuteNonQuery() => throw new InvalidOperationException("Offline commands must be intercepted.");
        public override object ExecuteScalar() => throw new InvalidOperationException("Offline commands must be intercepted.");
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new InvalidOperationException("Offline commands must be intercepted.");
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    private sealed class OfflineTransactions(PasswordFixture fixture) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult<DbTransaction>.SuppressWithResult(new OfflineTransaction(connection, fixture)));
    }

    private sealed class OfflineTransaction(DbConnection connection, PasswordFixture fixture) : DbTransaction
    {
        private bool completed;
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;
        public override void Commit() { fixture.Commit(); completed = true; }
        public override void Rollback() { if (!completed) fixture.Rollback(); completed = true; }
        protected override void Dispose(bool disposing) { if (disposing && !completed) Rollback(); base.Dispose(disposing); }
    }
}
