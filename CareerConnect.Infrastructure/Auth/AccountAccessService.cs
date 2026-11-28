using CareerConnect.Application.Auth.Services;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Infrastructure.Auth;

public sealed class AccountAccessService : IAccountAccessService
{
    private readonly AppDbContext _context;

    public AccountAccessService(AppDbContext context)
    {
        _context = context;
    }

    public Task<bool> IsActiveAsync(Guid userId, CancellationToken cancellationToken = default) =>
        _context.Users.AsNoTracking().AnyAsync(
            user => user.Id == userId && user.Status == UserStatus.Active,
            cancellationToken);
}
