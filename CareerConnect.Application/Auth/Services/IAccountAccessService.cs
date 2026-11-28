namespace CareerConnect.Application.Auth.Services;

public interface IAccountAccessService
{
    Task<bool> IsActiveAsync(Guid userId, CancellationToken cancellationToken = default);
}
