using System.Data;
using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using CareerConnect.Api.Auth;
using CareerConnect.Application.Auth.Exceptions;
using CareerConnect.Application.Auth.Requests;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

internal static class GoogleSignInChecks
{
    internal static async Task RunAsync()
    {
        const string clientId = "web-client.test";
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "offline-test" };
        var metadata = new OpenIdConnectConfiguration();
        metadata.SigningKeys.Add(key);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["GoogleAuth:ClientId"] = clientId }).Build();
        var verifier = new GoogleSignInVerifier(config, new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata));

        string Signed(string audience, bool verified) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: "https://accounts.google.com", audience: audience, expires: DateTime.UtcNow.AddMinutes(5),
            claims: [new Claim("sub", "offline-account"), new Claim("email", "Candidate@Gmail.com"),
                new Claim("email_verified", verified ? "true" : "false", ClaimValueTypes.Boolean)],
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.RsaSha256)));
        var account = await verifier.VerifyAsync(Signed(clientId, true), default);
        if (account.Subject != "offline-account" || account.Email != "candidate@gmail.com" || !account.GoogleOwnsEmail)
            throw new InvalidOperationException("Verified Google identity mapping failed.");
        foreach (var invalid in new[] { Signed("different-client.test", true), Signed(clientId, false) })
        {
            try { await verifier.VerifyAsync(invalid, default); }
            catch (SecurityTokenException) { continue; }
            throw new InvalidOperationException("Unexpected Google identity accepted.");
        }
        Console.WriteLine("PASS: Google credentials require a verified email and the configured OAuth audience.");
        await CheckEmployerOnboardingAsync(account);
    }

    private static async Task CheckEmployerOnboardingAsync(VerifiedGoogleAccount account)
    {
        var database = new EmptyAccountLookup();
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(new ApplicationResumeSnapshotChecks.OfflineConnection(), provider => provider.UseVector())
            .AddInterceptors(database, new ReadOnlyTransactions()).Options);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        // A setup handoff must not try to sign a JWT, send email or create an account.
        var service = new AuthService(context, null!, null!, null!, cache, null!);
        var result = await service.GoogleLoginAsync(account, AccountType.Employer, null, default);
        if (result.EmployerOnboardingToken is not { Length: 64 } || result.Email != account.Email
            || result.AccountType != "Employer" || result.AccessToken.Length != 0 || result.RefreshToken.Length != 0
            || context.ChangeTracker.HasChanges() || database.Reads != 2)
            throw new InvalidOperationException("New Google employers must receive only a setup credential.");
        Console.WriteLine("PASS: A new verified Google employer receives a setup credential without an account or access tokens.");

        try
        {
            await service.GoogleLoginAsync(account with { GoogleOwnsEmail = false }, AccountType.Employer, null, default);
            throw new InvalidOperationException("A third-party inbox was allowed to skip email verification.");
        }
        catch (AuthRequestException) { }
        Console.WriteLine("PASS: A Google identity with a third-party email still needs CareerConnect email verification.");

        var priorReads = database.Reads;
        try
        {
            await service.CompleteGoogleEmployerRegistrationAsync(
                new(result.EmployerOnboardingToken, new() { ContactName = "Recruiter", JoinCompanyId = 42 }), default);
            throw new InvalidOperationException("A registration payload without a license must not start a join request.");
        }
        catch (AuthRequestException exception) when (exception.Message.Contains("PDF", StringComparison.Ordinal)
            && database.Reads == priorReads) { }
        Console.WriteLine("PASS: A direct Google join request cannot bypass business license validation.");

        try
        {
            await service.CompleteGoogleEmployerRegistrationAsync(new(new string('0', 64), new()), default);
            throw new InvalidOperationException("An invalid setup token was accepted.");
        }
        catch (UnauthorizedAccessException) when (database.Reads == priorReads) { }
        Console.WriteLine("PASS: Employer setup rejects invalid credentials before reading or writing company data.");
    }

    private sealed class EmptyAccountLookup : DbCommandInterceptor
    {
        public int Reads { get; private set; }

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result)
            => InterceptionResult<DbCommand>.SuppressWithResult(new ApplicationResumeSnapshotChecks.OfflineCommand());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("FROM users", StringComparison.Ordinal))
                throw new InvalidOperationException("Setup should only look up existing user accounts.");
            Reads++;
            var table = new DataTable();
            table.Columns.Add("Unused", typeof(string));
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }
    }

    private sealed class ReadOnlyTransactions : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(InterceptionResult<DbTransaction>.SuppressWithResult(new SetupTransaction(connection, eventData.IsolationLevel)));
    }

    private sealed class SetupTransaction(DbConnection connection, IsolationLevel isolationLevel) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => isolationLevel;
        protected override DbConnection DbConnection => connection;
        public override void Commit() { }
        public override void Rollback() { }
    }
}
