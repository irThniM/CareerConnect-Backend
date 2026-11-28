using System.Data;
using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;

internal static class BillingCallbackChecks
{
    private const string TestSecret = "offline-billing-regression-secret";

    public static async Task RunAsync()
    {
        foreach (var completedStatus in new[] { "SUCCESS", "FAILED" })
        {
            var fixture = new CallbackFixture { StatusAfterWaiting = completedStatus };
            await using var context = fixture.Context();
            var response = await Service(context).ProcessSandboxIpnAsync(SignedFields());
            Check(response.RspCode == "02" && fixture.PaymentReadAfterLock && fixture.Saves == 0
                && fixture.QuotaReads == 0 && fixture.Commits == 0,
                $"An IPN waiting behind a {completedStatus} callback rereads final state after the company lock and cannot grant quota again.");
        }

        var success = new CallbackFixture();
        await using (var context = success.Context())
        {
            var response = await Service(context).ProcessSandboxIpnAsync(SignedFields());
            Check(response.RspCode == "00" && success.PaymentReadAfterLock && success.QuotaReads == 1
                && success.Saves == 1 && success.Commits == 1
                && success.SavedPayment is { Status: "SUCCESS", Subscription.Status: "ACTIVE", Subscription.RemainingJobPosts: 13 }
                && success.SavedPrevious?.Status == "UPGRADED",
                "A successful IPN locks current subscription quota, carries over the latest three remaining posts once, and commits payment and activation together.");
        }

        var rejected = new CallbackFixture();
        await using (var context = rejected.Context())
        {
            var response = await Service(context).ProcessSandboxIpnAsync(SignedFields("24"));
            Check(response.RspCode == "00" && rejected.Saves == 1 && rejected.Commits == 1
                && rejected.QuotaReads == 0 && rejected.SavedPayment is { Status: "FAILED", Subscription.Status: "FAILED" },
                "A provider-declined IPN is recorded once without granting or transferring any quota.");
        }

        var invalid = new CallbackFixture();
        await using (var context = invalid.Context())
        {
            var response = await Service(context).ProcessSandboxIpnAsync(SignedFields(amount: "100"));
            Check(response.RspCode == "04" && invalid.Saves == 0 && invalid.QuotaReads == 0 && invalid.Commits == 0,
                "A signed callback with the wrong amount cannot activate a subscription.");
        }
    }

    private static CompanyBillingService Service(AppDbContext context) => new(context,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Vnpay:HashSecret"] = TestSecret }).Build());

    private static Dictionary<string, string> SignedFields(string code = "00", string amount = "5000000")
    {
        var fields = new Dictionary<string, string>
        {
            ["vnp_TxnRef"] = "offline-checkout", ["vnp_Amount"] = amount,
            ["vnp_ResponseCode"] = code, ["vnp_TransactionStatus"] = code,
            ["vnp_TransactionNo"] = "offline-transaction"
        };
        var data = string.Join("&", fields.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{WebUtility.UrlEncode(pair.Key)}={WebUtility.UrlEncode(pair.Value)}"));
        fields["vnp_SecureHash"] = Convert.ToHexString(HMACSHA512.HashData(
            Encoding.UTF8.GetBytes(TestSecret), Encoding.UTF8.GetBytes(data))).ToLowerInvariant();
        return fields;
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + description);
        Console.WriteLine("PASS: " + description);
    }

    private sealed class CallbackFixture : DbCommandInterceptor
    {
        public string? StatusAfterWaiting { get; init; }
        public bool Locked, PaymentReadAfterLock;
        public int Saves, Commits, QuotaReads;
        public PaymentTransaction? SavedPayment;
        public CompanySubscription? SavedPrevious;
        private readonly PaymentTransaction payment = new()
        {
            CompanyId = 7, SubscriptionId = 41, Amount = 50_000m, TransactionRef = "offline-checkout",
            Subscription = new CompanySubscription
            {
                Id = 41, CompanyId = 7, PackageId = 5, RemainingJobPosts = 10,
                Package = new Package { Id = 5, Name = "Offline package", Price = 50_000m, DurationDays = 30, JobPostLimit = 10 }
            }
        };
        private readonly CompanySubscription previous = new()
        {
            Id = 40, CompanyId = 7, PackageId = 4, Status = "ACTIVE", RemainingJobPosts = 4,
            StartAt = DateTimeOffset.UtcNow.AddDays(-2), EndAt = DateTimeOffset.UtcNow.AddDays(20)
        };

        public AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(new OfflineConnection(), options => options.UseVector())
            .AddInterceptors(this, new Transactions(this), new SavesInterceptor(this)).Options);

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData,
            InterceptionResult<DbCommand> result) => InterceptionResult<DbCommand>.SuppressWithResult(new OfflineCommand());

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.Transaction is not OfflineTransaction
                || !command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal)
                || command.Parameters.Cast<DbParameter>().Single().Value is not long companyId || companyId != 7)
                throw new InvalidOperationException("Unexpected offline billing command; no command may escape interception.");
            Locked = true;
            // Models another callback committing while this request waited to acquire the lock.
            if (StatusAfterWaiting is not null) payment.Status = StatusAfterWaiting;
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(-1));
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            DataTable table;
            if (command.CommandText.Contains("pg_advisory", StringComparison.Ordinal))
                throw new InvalidOperationException("Advisory command must use the active transaction.");
            if (command.CommandText.StartsWith("SELECT * FROM company_subscriptions", StringComparison.Ordinal))
            {
                if (!Locked || command.Transaction is not OfflineTransaction
                    || !command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
                    throw new InvalidOperationException("Quota must be read with row locks within the callback transaction.");
                QuotaReads++;
                // Models a publication debit committed before the quota row lock was acquired.
                previous.RemainingJobPosts = 3;
                table = ScalarEntityTable(previous);
            }
            else if (command.CommandText.Contains("FROM payment_transactions", StringComparison.Ordinal))
            {
                var projection = command.CommandText[..command.CommandText.IndexOf("\nFROM", StringComparison.Ordinal)];
                var fields = Regex.Matches(projection, "(?<alias>[a-z][a-z0-9]*)\\.\"(?<column>[^\"]+)\"").ToArray();
                table = new DataTable();
                if (fields.Length == 1 && fields[0].Groups["column"].Value == "CompanyId")
                {
                    table.Columns.Add("CompanyId", typeof(long));
                    table.Rows.Add(7L);
                }
                else
                {
                    if (!Locked || command.Transaction is not OfflineTransaction)
                        throw new InvalidOperationException("Payment state must first be read after the company lock.");
                    PaymentReadAfterLock = true;
                    var aliases = Regex.Matches(command.CommandText, @"(?:FROM|JOIN) (?<table>\w+) AS (?<alias>\w+)")
                        .ToDictionary(match => match.Groups["alias"].Value, match => match.Groups["table"].Value);
                    var values = new object[fields.Length];
                    for (var index = 0; index < fields.Length; index++)
                    {
                        table.Columns.Add("Column" + index, typeof(object));
                        object entity = aliases[fields[index].Groups["alias"].Value] switch
                        {
                            "payment_transactions" => payment,
                            "company_subscriptions" => payment.Subscription!,
                            "packages" => payment.Subscription!.Package,
                            _ => throw new InvalidOperationException("Unexpected joined table.")
                        };
                        values[index] = entity.GetType().GetProperty(fields[index].Groups["column"].Value)!.GetValue(entity) ?? DBNull.Value;
                    }
                    table.Rows.Add(values);
                }
            }
            else throw new InvalidOperationException("Unexpected offline billing query; no query may escape interception.");
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }

        private static DataTable ScalarEntityTable(CompanySubscription entity)
        {
            var table = new DataTable();
            var properties = typeof(CompanySubscription).GetProperties()
                .Where(property => property.PropertyType.IsValueType || property.PropertyType == typeof(string)).ToArray();
            foreach (var property in properties) table.Columns.Add(property.Name, typeof(object));
            table.Rows.Add(properties.Select(property => property.GetValue(entity) ?? DBNull.Value).ToArray());
            return table;
        }
    }

    // All execution is intercepted; this connection cannot open a real socket.
    private sealed class OfflineConnection : DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = "Host=offline.invalid;Database=offline;Username=offline;Password=offline";
        public override string Database => "offline";
        public override string DataSource => "offline.invalid";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void Open() => throw new InvalidOperationException("No real connection is allowed.");
        public override void Close() { }
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new InvalidOperationException("Transaction must be intercepted.");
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
        public override void Prepare() => throw new InvalidOperationException("Command must be intercepted.");
        public override int ExecuteNonQuery() => throw new InvalidOperationException("Command must be intercepted.");
        public override object ExecuteScalar() => throw new InvalidOperationException("Command must be intercepted.");
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new InvalidOperationException("Command must be intercepted.");
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    private sealed class Transactions(CallbackFixture fixture) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult<DbTransaction>.SuppressWithResult(new OfflineTransaction(connection, fixture)));
    }

    private sealed class OfflineTransaction(DbConnection connection, CallbackFixture fixture) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;
        public override void Commit() => fixture.Commits++;
        public override void Rollback() { }
    }

    private sealed class SavesInterceptor(CallbackFixture fixture) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!fixture.Locked || eventData.Context!.Database.CurrentTransaction is null)
                throw new InvalidOperationException("Payment changes must stay in the locked transaction.");
            fixture.Saves++;
            fixture.SavedPayment = eventData.Context.ChangeTracker.Entries<PaymentTransaction>().Single().Entity;
            fixture.SavedPrevious = eventData.Context.ChangeTracker.Entries<CompanySubscription>()
                .SingleOrDefault(entry => entry.Entity.Id == 40)?.Entity;
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
        }
    }
}
