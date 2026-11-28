using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Text.RegularExpressions;
using CareerConnect.Application.Companies.Exceptions;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Ai;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

internal static class KybVerificationChecks
{
    public static async Task RunAsync()
    {
        CheckJoinLicenseComparison();
        foreach (var state in new[] { "ACTIVE", "PENDING", "BANNED", "MEMBER_CHANGED" })
        {
            var fixture = new Fixture(state);
            await using var context = fixture.Context();
            // This is the obsolete snapshot read before a slow upload. The intercepted reload
            // supplies the state committed by another verification/publication request meanwhile.
            var company = new CompanyProfile { Id = 7, Status = "PENDING", CompanyName = "Original", JobPostCreditsRemaining = 0 };
            var member = new CompanyMember { Id = 3, CompanyId = 7, UserId = fixture.UserId, Status = "PENDING", MemberRole = "OWNER", CompanyProfile = company };
            context.Attach(company);
            context.Attach(member);
            var service = new KybPdfService(context, new NoNetwork(), new ConfigurationBuilder().Build());
            var persist = typeof(KybPdfService).GetMethod("SaveVerificationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            CompanyVerificationException? conflict = null;
            try
            {
                await (Task<bool>)persist.Invoke(service, [company, member, fixture.UserId, "0101248141",
                    "Verified company", "Verified address", "Đang hoạt động", "https://example.test/license.pdf"])!;
            }
            catch (CompanyVerificationException exception) { conflict = exception; }

            if (state is "BANNED" or "MEMBER_CHANGED")
                Check(conflict?.IsConflict == true && fixture.Saves == 0 && fixture.Commits == 0,
                    "KYB refuses a company/member that became unusable while its document was uploading.");
            else
                Check(conflict is null && fixture.Saves == 1 && fixture.Commits == 1
                    && fixture.SavedCredits == (state == "ACTIVE" ? 1 : 2)
                    && company.Status == "ACTIVE" && member.Status == "ACTIVE",
                    state == "ACTIVE" ? "A late duplicate first-KYB request preserves the one remaining credit after another request already activated and used a credit."
                        : "Initial credits are granted only when the locked and reloaded company is still pending.");
            Check(fixture.Writes.Count == 2 && fixture.Writes[0].StartsWith("UPDATE companies_profile", StringComparison.Ordinal)
                && fixture.Writes[1].StartsWith("UPDATE company_members", StringComparison.Ordinal)
                && fixture.WritesInTransaction.All(value => value)
                && fixture.Reads == (state == "MEMBER_CHANGED" ? 0 : 2),
                "KYB serializes company then owner membership and reloads current data inside the transaction.");
        }
    }

    private static void CheckJoinLicenseComparison()
    {
        var license = new PdfDocumentBuilder();
        var font = license.AddStandard14Font(Standard14Font.Helvetica);
        license.AddPage(400, 220).AddText("MST: 0101248141-001", 14, new PdfPoint(25, 180), font);
        var file = license.Build();

        var extractor = typeof(KybPdfService).Assembly.GetType("CareerConnect.Infrastructure.Ai.BusinessLicensePdf")!;
        var compare = extractor.GetMethod("ReadMatchingTaxCode", BindingFlags.NonPublic | BindingFlags.Static)!;
        string Match(string companyTaxCode)
        {
            using var stream = new MemoryStream(file);
            return (string)compare.Invoke(null, [stream, companyTaxCode, CancellationToken.None])!;
        }

        Check(Match("0101248141001") == "0101248141001",
            "A join license PDF matches the selected company's full normalized tax code.");
        try
        {
            Match("0101248141");
            throw new InvalidOperationException("A parent company code must not accept its branch's license.");
        }
        catch (TargetInvocationException error) when (error.InnerException is CompanyVerificationException exception)
        {
            Check(exception.Message.Contains("không khớp", StringComparison.Ordinal),
                "A license for a different registration is rejected before the join request.");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    private sealed class Fixture(string state) : DbCommandInterceptor
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public List<string> Writes { get; } = [];
        public List<bool> WritesInTransaction { get; } = [];
        public int Reads, Saves, Commits, SavedCredits;
        public AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(new ApplicationResumeSnapshotChecks.OfflineConnection(), provider => provider.UseVector())
            .AddInterceptors(this, new Transactions(this), new CaptureSave(this)).Options);
        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData,
            InterceptionResult<DbCommand> result) => InterceptionResult<DbCommand>.SuppressWithResult(new ApplicationResumeSnapshotChecks.OfflineCommand());
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Writes.Add(command.CommandText);
            WritesInTransaction.Add(command.Transaction is OfflineTransaction);
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(state == "MEMBER_CHANGED" && Writes.Count == 2 ? 0 : 1));
        }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Writes.Count != 2 || command.Transaction is not OfflineTransaction)
                throw new InvalidOperationException("Reload must happen after locks within the transaction.");
            Reads++;
            var sql = command.CommandText;
            var company = sql.Contains("FROM companies_profile", StringComparison.Ordinal);
            if (!company && !sql.Contains("FROM company_members", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected KYB query.");
            var columns = Regex.Matches(sql[..sql.IndexOf("\nFROM", StringComparison.Ordinal)], "[a-z][a-z0-9]*\\.\"(?<column>[^\"]+)\"").ToArray();
            var table = new DataTable();
            var values = new object[columns.Length];
            for (var i = 0; i < columns.Length; i++)
            {
                table.Columns.Add("Column" + i, typeof(object));
                values[i] = Value(company, columns[i].Groups["column"].Value);
            }
            table.Rows.Add(values);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }
        private object Value(bool company, string column)
        {
            var version = new DateTime(2026, 11, 14, 2, 0, 0, DateTimeKind.Utc);
            if (company) return column switch
            {
                "Id" => 7L, "CompanyName" => "Current company", "TaxCode" => "0101248141",
                "Status" => state, "JobPostCreditsRemaining" => state == "ACTIVE" ? 1 : 0,
                "CreatedAt" or "UpdatedAt" => version, _ => DBNull.Value
            };
            return column switch
            {
                "Id" => 3L, "CompanyId" => 7L, "UserId" => UserId, "Status" => state == "ACTIVE" ? "ACTIVE" : "PENDING",
                "MemberRole" => "OWNER", "FullName" => "Owner", "ContactVisibility" => "{}", "CreatedAt" => version,
                _ => DBNull.Value
            };
        }
    }

    private sealed class CaptureSave(Fixture fixture) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            fixture.Saves++;
            fixture.SavedCredits = eventData.Context!.ChangeTracker.Entries<CompanyProfile>().Single().Entity.JobPostCreditsRemaining;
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
    private sealed class NoNetwork : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No HTTP request is allowed in KYB transaction checks.");
    }
}
