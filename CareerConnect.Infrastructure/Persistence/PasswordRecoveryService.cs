using System.Security.Cryptography;
using System.Text;
using CareerConnect.Application.Auth.Services;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Auth;
using CareerConnect.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CareerConnect.Infrastructure.Persistence;

public sealed class PasswordRecoveryService(
    AppDbContext db,
    PasswordHasher passwordHasher,
    IPasswordResetEmailSender emailSender,
    IConfiguration config,
    ILogger<PasswordRecoveryService> logger) : IAuthRecoveryService
{
    public bool IsConfigured => emailSender.IsConfigured && FrontendOrigin() != null;

    public async Task RequestPasswordResetAsync(AccountType portal, string email, CancellationToken cancellationToken)
    {
        var origin = FrontendOrigin();
        if (!emailSender.IsConfigured || origin is null) return;
        var normalized = email.ToLowerInvariant();
        var accounts = await db.Users.AsNoTracking()
            .Where(user => user.Email.ToLower() == normalized)
            .OrderBy(user => user.Id)
            .Select(user => new { user.Id, user.Email, user.AccountType, user.Status, user.UpdatedAt, HasPassword = user.PasswordHash != null })
            .Take(2).ToListAsync(cancellationToken);
        if (accounts.Count != 1 || accounts[0].AccountType != portal || accounts[0].Status != UserStatus.Active
            || !accounts[0].HasPassword) return;

        var account = accounts[0];
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hash = HashToken(token);
        var now = DateTimeOffset.UtcNow;
        // The row persists across API restarts. The upsert limits concurrent requests for one account.
        var issued = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO password_reset_grants ("UserId", "TokenHash", "IssuedAt", "ExpiresAt", "AccountUpdatedAt")
            VALUES ({account.Id}, {hash}, {now}, {now.AddMinutes(20)}, {account.UpdatedAt})
            ON CONFLICT ("UserId") DO UPDATE SET "TokenHash" = EXCLUDED."TokenHash", "IssuedAt" = EXCLUDED."IssuedAt",
                "ExpiresAt" = EXCLUDED."ExpiresAt", "AccountUpdatedAt" = EXCLUDED."AccountUpdatedAt"
            WHERE password_reset_grants."IssuedAt" <= {now.AddSeconds(-90)}
            """, cancellationToken);
        if (issued == 0) return;

        var path = portal == AccountType.Employer ? "/employer/reset-password" : "/reset-password";
        // Fragments stay out of HTTP requests and server access logs.
        var link = new UriBuilder(origin) { Path = path, Fragment = "token=" + token }.Uri;
        try
        {
            await emailSender.SendAsync(account.Email, link, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            // The anonymous response stays the same and logs contain neither the address nor the token.
            logger.LogWarning("Password recovery email delivery failed ({ErrorType}).", error.GetType().Name);
        }
    }

    public async Task<bool> ResetPasswordAsync(AccountType portal, string token, string newPassword, CancellationToken cancellationToken)
    {
        var hash = HashToken(token);
        var now = DateTimeOffset.UtcNow;
        var grant = await db.PasswordResetGrants.AsNoTracking()
            .Where(item => item.TokenHash == hash && item.ExpiresAt > now && item.User.AccountType == portal
                && item.User.Status == UserStatus.Active && item.User.UpdatedAt == item.AccountUpdatedAt)
            .Select(item => new { item.UserId, item.AccountUpdatedAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (grant is null) return false;

        var newHash = passwordHasher.HashPassword(newPassword);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        now = DateTimeOffset.UtcNow;
        var changed = await db.Users
            .Where(user => user.Id == grant.UserId && user.AccountType == portal
                && user.Status == UserStatus.Active && user.UpdatedAt == grant.AccountUpdatedAt)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.PasswordHash, newHash)
                .SetProperty(user => user.UpdatedAt, now), cancellationToken);
        if (changed != 1) return false;

        var consumedAt = DateTimeOffset.UtcNow;
        var consumed = await db.PasswordResetGrants
            .Where(item => item.UserId == grant.UserId && item.TokenHash == hash && item.ExpiresAt > consumedAt)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.TokenHash, (string?)null), cancellationToken);
        if (consumed != 1) return false;

        await db.UserSessions.Where(session => session.UserId == grant.UserId && session.RevokedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(session => session.RevokedAt, now.UtcDateTime), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private Uri? FrontendOrigin() =>
        Uri.TryCreate(config["PasswordRecovery:FrontendOrigin"], UriKind.Absolute, out var origin)
        && (origin.Scheme == Uri.UriSchemeHttps || (origin.IsLoopback && origin.Scheme == Uri.UriSchemeHttp))
        && origin.AbsolutePath == "/" && origin.Query.Length == 0 && origin.Fragment.Length == 0 && origin.UserInfo.Length == 0
            ? origin : null;

    private static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
}
