using System.Security.Claims;
using CareerConnect.Application.Auth.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace CareerConnect.Api.Auth;

public sealed class AccountAccessJwtBearerEvents : JwtBearerEvents
{
    private readonly IAccountAccessService _accountAccess;

    public AccountAccessJwtBearerEvents(IAccountAccessService accountAccess)
    {
        _accountAccess = accountAccess;
    }

    public override async Task TokenValidated(TokenValidatedContext context)
    {
        var userIdClaim = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? context.Principal?.FindFirstValue("sub");

        if (!Guid.TryParse(userIdClaim, out var userId) || userId == Guid.Empty)
        {
            context.Fail("Không thể xác định tài khoản trong phiên đăng nhập.");
            return;
        }

        if (!await _accountAccess.IsActiveAsync(userId, context.HttpContext.RequestAborted))
        {
            context.Fail("Tài khoản không còn hoạt động hoặc không tồn tại.");
        }
    }
}
