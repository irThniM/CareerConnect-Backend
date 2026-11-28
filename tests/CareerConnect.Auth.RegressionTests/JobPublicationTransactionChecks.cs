using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using CareerConnect.Application.Employer.Exceptions;
using CareerConnect.Application.Employer.Requests;
using CareerConnect.Application.Jobs.Exceptions;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Ai;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

internal static class JobPublicationTransactionChecks
{
    public static async Task RunAsync()
    {
        var request = new CreateJobRequestDto
        {
            CategoryId = 2, Title = "Updated role", Position = "Engineer", JobDescription = "Description",
            JobRequirements = "Requirements", PublicationStatus = "OPEN", ApplicationDeadline = DateTime.UtcNow.AddYears(2)
        };
        var before = DateTime.UtcNow;
        var fixture = new PublicationTransactionFixture();
        await using (var context = fixture.Context())
        {
            Check(await new JobService(context, fixture).RepostJobAsync(fixture.UserId, 41, request), "Real repost succeeds through offline transaction interception.");
            Check(fixture.Writes.Count == 2 && fixture.Writes[0].Contains("UPDATE jobs", StringComparison.Ordinal)
                && fixture.Writes[0].Contains("'CLOSED'", StringComparison.Ordinal)
                && fixture.Writes[0].Contains("'EXPIRED'", StringComparison.Ordinal)
                && fixture.Writes[0].Contains("COALESCE", StringComparison.Ordinal)
                && fixture.Writes[0].Contains("\"UserId\"", StringComparison.Ordinal)
                && fixture.Writes[0].Contains("'ACTIVE'", StringComparison.Ordinal)
                && fixture.Writes[1].Contains("\"JobPostCreditsRemaining\" - 1", StringComparison.Ordinal)
                && fixture.Writes[1].Contains("\"JobPostCreditsRemaining\" > 0", StringComparison.Ordinal)
                && fixture.WritesUseTransaction.All(value => value),
                "Repost claims eligible owned state before a guarded free-quota debit within the same transaction.");
            Check(fixture.SavedJob is { Id: 41, ApplicationCount: 7, Status: "OPEN" } job
                && job.CreatedAt == fixture.CreatedAt && job.JobProfile.Id == 17
                && job.ApplicationDeadline >= before.AddDays(30) && job.ApplicationDeadline <= DateTime.UtcNow.AddDays(30)
                && fixture.AddedJobCount == 0 && fixture.Commits == 1 && fixture.Rollbacks == 0,
                "Repost keeps the original job/profile, creation timestamp and application count, and grants exactly 30 server-timed days.");
        }

        foreach (var failure in new[] { "claim", "quota", "embedding", "save" })
        {
            fixture = new PublicationTransactionFixture { Failure = failure };
            await using var context = fixture.Context();
            try { await new JobService(context, fixture).RepostJobAsync(fixture.UserId, 41, request); }
            catch (Exception error) when (failure switch
            {
                "claim" => error is JobPublicationConflictException,
                "quota" => error is JobPostCreditsExhaustedException,
                _ => error is InvalidOperationException && error.Message == "offline-" + failure
            })
            {
                Check(fixture.Rollbacks == 1 && fixture.Commits == 0 && !context.ChangeTracker.Entries().Any()
                    && fixture.Writes.Count == (failure == "claim" ? 1 : 2)
                    && fixture.EmbeddingCalls == (failure is "claim" or "quota" ? 0 : 1),
                    $"Real repost {failure} failure rolls back, clears stale tracked state and cannot commit quota or publication changes.");
                continue;
            }
            throw new InvalidOperationException($"FAIL: Repost {failure} must reject the operation.");
        }

        foreach (var storedStatus in new[] { "CLOSED", "OPEN" })
        {
            fixture = new PublicationTransactionFixture { StoredStatus = storedStatus };
            await using var context = fixture.Context();
            Check(await new JobService(context, fixture).UpdateJobAsync(fixture.UserId, 41, request)
                && fixture.SavedJob is { Id: 41, ApplicationCount: 7, Title: "Updated role" } job
                && job.Status == storedStatus && job.ApplicationDeadline == fixture.Deadline
                && !fixture.ModifiedJobProperties.Contains(nameof(Job.ApplicationDeadline))
                && !fixture.ModifiedJobProperties.Contains(nameof(Job.Status))
                && !fixture.ModifiedJobProperties.Contains(nameof(Job.ApplicationCount))
                && fixture.Writes.Count == 0 && fixture.Commits == 1,
                $"Real normal edit of {storedStatus} ignores submitted deadline/status and never reserves publication quota.");
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + description);
        Console.WriteLine("PASS: " + description);
    }

    private sealed class PublicationTransactionFixture : DbCommandInterceptor, ITextEmbedding
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public DateTime CreatedAt { get; } = new(2026, 1, 1, 8, 30, 0, DateTimeKind.Utc);
        public DateTime Deadline { get; } = new(2026, 1, 31, 8, 30, 0, DateTimeKind.Utc);
        public string StoredStatus { get; init; } = "CLOSED";
        public string? Failure { get; init; }
        public List<string> Writes { get; } = [];
        public List<bool> WritesUseTransaction { get; } = [];
        public int Commits, Rollbacks, EmbeddingCalls, AddedJobCount;
        public Job? SavedJob;
        public string[] ModifiedJobProperties = [];

        public AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
            // No real connection, transaction, command, save or AI request can escape this fixture.
            .UseNpgsql(new OfflineDbConnection(), options => options.UseVector())
            .AddInterceptors(this, new OfflineConnection(), new OfflineTransactions(this), new OfflineSaves(this)).Options);

        public Task<float[]> GetEmbeddingAsync(string text, CancellationToken cancellationToken = default)
        {
            EmbeddingCalls++;
            return Failure == "embedding" ? Task.FromException<float[]>(new InvalidOperationException("offline-embedding")) : Task.FromResult(LocalTextEmbedding.Instance.Encode("Backend Developer .NET C# SQL Server"));
        }

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result)
            => InterceptionResult<DbCommand>.SuppressWithResult(new OfflineCommand());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var table = new DataTable();
            if (command.CommandText.StartsWith("SELECT EXISTS", StringComparison.Ordinal))
            {
                table.Columns.Add("Exists", typeof(bool));
                table.Rows.Add(true);
            }
            else if (command.CommandText.Contains("FROM jobs", StringComparison.Ordinal))
            {
                // EF's include query projects job/profile columns from t and optional required skills from a second alias.
                // Use its actual projection order, so this also exercises Npgsql query generation without a schema-sized fixture.
                var projection = command.CommandText[..command.CommandText.IndexOf("\nFROM", StringComparison.Ordinal)];
                var fields = Regex.Matches(projection, "(?<alias>[a-z][a-z0-9]*)\\.\"(?<column>[^\"]+)\"").ToArray();
                var values = new object[fields.Length];
                for (var index = 0; index < fields.Length; index++)
                {
                    table.Columns.Add("Column" + index, typeof(object));
                    values[index] = fields[index].Groups["alias"].Value == fields[0].Groups["alias"].Value
                        ? ColumnValue(fields[index].Groups["column"].Value) : DBNull.Value;
                }
                table.Rows.Add(values);
            }
            else if (!command.CommandText.Contains("company_subscriptions", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected offline publication SQL: " + command.CommandText);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }

        private object ColumnValue(string column) => column switch
        {
            "Id" => 41L, "Id0" => 17L, "CompanyId" => 7L, "CreatedByMemberId" => 3L,
            "CategoryId" => 2L, "JobId" => 41L, "ApplicationCount" => 7, "Quantity" => 1,
            "CreatedAt" => CreatedAt, "UpdatedAt" => CreatedAt, "ApplicationDeadline" => Deadline,
            "Status" => StoredStatus, "Title" => "Old role", "Position" => "Engineer",
            "EmploymentType" => "FULL_TIME", "WorkMode" => "REMOTE", "IsSalaryNegotiable" => false,
            "JobDescription" => "Old description", "JobRequirements" => "Old requirements",
            _ => DBNull.Value
        };

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Writes.Add(command.CommandText);
            WritesUseTransaction.Add(command.Transaction is OfflineTransaction);
            var affected = (Failure == "claim" && Writes.Count == 1) || (Failure == "quota" && Writes.Count == 2) ? 0 : 1;
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(affected));
        }
    }

    private sealed class OfflineConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    // Suppressing Open on a real closed connection makes EF clear its current transaction on
    // subsequent commands. An always-open offline connection preserves the real transaction flow.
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

    // Npgsql's command setter accepts only NpgsqlTransaction. Forward provider parameters/SQL
    // through its real command while allowing our fake transaction; never execute the inner command.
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

    private sealed class OfflineTransactions(PublicationTransactionFixture fixture) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult<DbTransaction>.SuppressWithResult(new OfflineTransaction(connection, fixture)));
    }

    private sealed class OfflineTransaction(DbConnection connection, PublicationTransactionFixture fixture) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;
        public override void Commit() => fixture.Commits++;
        public override void Rollback() => fixture.Rollbacks++;
    }

    private sealed class OfflineSaves(PublicationTransactionFixture fixture) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var context = eventData.Context!;
            context.ChangeTracker.DetectChanges();
            var entry = context.ChangeTracker.Entries<Job>().Single();
            fixture.SavedJob = entry.Entity;
            fixture.ModifiedJobProperties = entry.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name).ToArray();
            fixture.AddedJobCount = context.ChangeTracker.Entries<Job>().Count(item => item.State == EntityState.Added);
            if (fixture.Failure == "save") throw new InvalidOperationException("offline-save");
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
        }
    }
}
