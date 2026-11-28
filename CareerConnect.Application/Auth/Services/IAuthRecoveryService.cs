using CareerConnect.Domain.Enums;

namespace CareerConnect.Application.Auth.Services;

public interface IAuthRecoveryService
{
    bool IsConfigured { get; }
    Task RequestPasswordResetAsync(AccountType portal, string email, CancellationToken cancellationToken);
    Task<bool> ResetPasswordAsync(AccountType portal, string token, string newPassword, CancellationToken cancellationToken);
}
