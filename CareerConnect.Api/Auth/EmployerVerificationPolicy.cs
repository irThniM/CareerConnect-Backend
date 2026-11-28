using System.Security.Claims;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Api.Auth;

public sealed class EmployerVerificationPolicy : IAuthorizationRequirement
{
    public const string Name = "EmployerVerification";
}

public sealed class EmployerVerificationHandler(AppDbContext db) : AuthorizationHandler<EmployerVerificationPolicy>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, EmployerVerificationPolicy requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true) return;
        if (context.User.FindFirstValue("account_type") != nameof(AccountType.Employer))
        {
            // Shared endpoints retain their existing role checks for candidates and administrators.
            context.Succeed(requirement);
            return;
        }

        var identifier = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub");
        if (!Guid.TryParse(identifier, out var userId) || userId == Guid.Empty) return;
        var cancellationToken = (context.Resource as HttpContext)?.RequestAborted ?? CancellationToken.None;
        var verified = await db.CompanyMembers.AsNoTracking().ForEmployerProfile(userId).Take(1)
            .WithVerifiedBusiness().AnyAsync(cancellationToken);
        if (verified) context.Succeed(requirement);
    }
}
