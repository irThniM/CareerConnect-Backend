using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Text.RegularExpressions;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.Applications.Exceptions;
using CareerConnect.Application.Applications.Requests;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

internal static class ApplicationResumeSnapshotChecks
{
    public static async Task RunAsync()
    {
        foreach (var (changed, invitation, required) in new[]
        {
            (false, false, false), (true, false, false), (false, true, true), (false, false, true)
        })
        {
            var fixture = new Fixture(changed, invitation);
            await using var context = fixture.Context();
            var service = new ApplicationService(context, fixture);
            ApplicationWorkflowException? conflict = null;
            try { await service.SubmitAsync(fixture.UserId, 41, new SubmitApplicationRequestDto { InvitationId = required ? 55 : null }); }
            catch (ApplicationWorkflowException exception) { conflict = exception; }
            if (changed)
            {
                var controller = new ApplicationsController(service);
                var response = (IActionResult)typeof(ApplicationsController)
                    .GetMethod("ToErrorResponse", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(controller, [conflict!])!;
                Check(conflict?.Error == ApplicationWorkflowError.ResumeChanged
                    && response is ObjectResult { StatusCode: 409 }
                    && fixture.Writes.Count == 1 && fixture.Saves == 0 && fixture.Commits == 0,
                    "A CV replaced/deleted after the initial read returns 409 before application count or snapshot is written.");
            }
            else if (required && !invitation)
            {
                Check(conflict?.Error == ApplicationWorkflowError.JobUnavailable && fixture.Saves == 0 && fixture.Commits == 0,
                    "An unavailable invitation cannot create an application or commit the job count increment.");
            }
            else
            {
                Check(conflict is null && fixture.Writes.Count == (invitation ? 4 : 3) && fixture.Saves == 1 && fixture.Commits == 1
                    && fixture.Snapshot is { ResumeId: 22, ResumeCloudinaryPublicIdSnapshot: "candidate-cvs/12/original.pdf", ResumeFileNameSnapshot: "original.pdf" },
                    "A submission retains the original CV snapshot and commits while the shared profile lock is held.");
                Check(fixture.Notice is { Type: "APPLICATION_SUBMITTED", TargetUrl: "/applications?jobId=41" }
                    && fixture.Notice.UserId == fixture.UserId
                    && fixture.Writes[^1].Contains("INSERT INTO notifications", StringComparison.Ordinal)
                    && fixture.Writes[^1].Contains("m.\"CompanyId\"", StringComparison.Ordinal),
                    "Successful applications notify the candidate and the job's company in the same transaction.");
                if (invitation)
                    Check(fixture.Snapshot is { InvitationId: 55, SourceType: "EMPLOYER_INVITE" }
                        && fixture.Writes[2].StartsWith("UPDATE job_invitations", StringComparison.Ordinal),
                        "Accepting an invitation links it to the submitted CV snapshot in the same transaction.");
            }
            var guard = fixture.Writes[0];
            Check(guard.StartsWith("UPDATE candidate_profiles", StringComparison.Ordinal)
                && guard.Contains("\"UserId\"", StringComparison.Ordinal)
                && guard.Contains("\"UpdatedAt\"", StringComparison.Ordinal)
                && guard.Contains("\"CloudinaryPublicId\"", StringComparison.Ordinal)
                && guard.Contains("\"CandidateProfileId\"", StringComparison.Ordinal)
                && fixture.WritesInTransaction.All(value => value),
                "Submission locks the owner/version/CV snapshot on the profile row before the job write, inside the same transaction.");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    private sealed class Fixture(bool changed, bool invitation) : DbCommandInterceptor, IResumeStorageService
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public DateTime Version { get; } = new(2026, 11, 14, 1, 0, 0, DateTimeKind.Utc);
        public List<string> Writes { get; } = [];
        public List<bool> WritesInTransaction { get; } = [];
        public int Saves, Commits;
        public JobApplication? Snapshot;
        public Notification? Notice;
        public AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(new OfflineConnection(), provider => provider.UseVector())
            .AddInterceptors(this, new Transactions(this), new CaptureSave(this)).Options);

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData,
            InterceptionResult<DbCommand> result) => InterceptionResult<DbCommand>.SuppressWithResult(new OfflineCommand());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var sql = command.CommandText;
            var table = new DataTable();
            if (sql.Contains("FROM job_invitations", StringComparison.Ordinal))
            {
                var projection = sql[..sql.IndexOf("\nFROM", StringComparison.Ordinal)];
                var fields = Regex.Matches(projection, "[a-z][a-z0-9]*\\.\"(?<column>[^\"]+)\"").ToArray();
                foreach (var field in fields) table.Columns.Add(field.Groups["column"].Value, typeof(object));
                if (invitation)
                    table.Rows.Add(fields.Select(field => field.Groups["column"].Value switch
                    {
                        "Id" => (object)55L, "JobId" => 41L, "CandidateProfileId" => 12L, "InvitedByMemberId" => 3L,
                        "Status" => "PENDING", "CreatedAt" => DateTimeOffset.UtcNow, _ => DBNull.Value
                    }).ToArray());
            }
            else if (sql.StartsWith("SELECT EXISTS", StringComparison.Ordinal))
            {
                table.Columns.Add("exists", typeof(bool));
                table.Rows.Add(false);
            }
            else
            {
                var isProfile = sql.Contains("FROM candidate_profiles", StringComparison.Ordinal);
                if (!isProfile && !sql.Contains("FROM jobs", StringComparison.Ordinal))
                    throw new InvalidOperationException("Unexpected snapshot query: " + sql);
                var projection = sql[..sql.IndexOf("\nFROM", StringComparison.Ordinal)];
                var fields = Regex.Matches(projection, "(?<alias>[a-z][a-z0-9]*)\\.\"(?<column>[^\"]+)\"").ToArray();
                var values = new object[fields.Length];
                for (var index = 0; index < fields.Length; index++)
                {
                    table.Columns.Add("Column" + index, typeof(object));
                    values[index] = Value(isProfile, fields[index].Groups["alias"].Value == fields[0].Groups["alias"].Value,
                        fields[index].Groups["column"].Value);
                }
                table.Rows.Add(values);
            }
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }

        private object Value(bool profile, bool primary, string column)
        {
            if (profile && primary) return column switch
            {
                "Id" => 12L, "UserId" => UserId, "FullName" => "Offline Candidate",
                "CreatedAt" or "UpdatedAt" => Version, "IsLookingForJob" => true, "RecruiterSearchEnabled" => false,
                _ => DBNull.Value
            };
            if (profile) return column switch
            {
                "Id" => 22L, "CandidateProfileId" => 12L, "SourceType" => "UPLOADED",
                "CloudinaryPublicId" => "candidate-cvs/12/original.pdf", "OriginalFileName" => "original.pdf",
                "ContentType" => "application/pdf", "FileUrl" => "https://example.test/private-cv",
                "FileSizeBytes" => 500L, "ProcessingStatus" => "COMPLETED", "CreatedAt" or "UpdatedAt" => Version,
                _ => DBNull.Value
            };
            if (primary) return column switch
            {
                "Id" => 41L, "CompanyId" => 7L, "CreatedByMemberId" => 3L, "CategoryId" => 2L,
                "Status" => "OPEN", "Title" => "Offline Job", "Position" => "Developer",
                "CreatedAt" or "UpdatedAt" => DateTime.UtcNow, "ApplicationDeadline" => DateTime.UtcNow.AddDays(1),
                "ApplicationCount" => 0,
                _ => DBNull.Value
            };
            return column switch
            {
                "Id" => 7L, "CompanyName" => "Offline Company", "Status" => "ACTIVE", "TaxCode" => "offline",
                "JobPostCreditsRemaining" => 2,
                "CreatedAt" or "UpdatedAt" => Version,
                _ => DBNull.Value
            };
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Writes.Add(command.CommandText);
            WritesInTransaction.Add(command.Transaction is OfflineTransaction);
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(changed && Writes.Count == 1 ? 0 : 1));
        }

        public Task<StoredResumeAsset> UploadAsync(long candidateProfileId, string fileName, string extension, Stream content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> DownloadAsync(string publicId, string fileName, string extension, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string publicId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class CaptureSave(Fixture fixture) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            fixture.Saves++;
            fixture.Snapshot = eventData.Context!.ChangeTracker.Entries<JobApplication>().Single().Entity;
            fixture.Notice = eventData.Context.ChangeTracker.Entries<Notification>().SingleOrDefault()?.Entity;
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
        }
    }

    private sealed class Transactions(Fixture fixture) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult<DbTransaction>.SuppressWithResult(new OfflineTransaction(connection, fixture)));
    }

    private sealed class OfflineTransaction(DbConnection connection, Fixture fixture) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;
        public override void Commit() => fixture.Commits++;
        public override void Rollback() { }
    }

    internal sealed class OfflineConnection : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = "Host=offline.invalid;Database=unused;Username=unused;Password=unused";
        public override string Database => "unused";
        public override string DataSource => "offline.invalid";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void Open() { }
        public override void Close() { }
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new InvalidOperationException("Offline transactions must be intercepted.");
        protected override DbCommand CreateDbCommand() => new OfflineCommand();
    }

    internal sealed class OfflineCommand : DbCommand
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
        public override void Prepare() => throw new NotSupportedException();
        public override int ExecuteNonQuery() => throw new InvalidOperationException("Offline commands must be intercepted.");
        public override object ExecuteScalar() => throw new InvalidOperationException("Offline commands must be intercepted.");
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new InvalidOperationException("Offline commands must be intercepted.");
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}
