using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using CareerConnect.Api.Auth;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.Auth.Requests;
using CareerConnect.Application.Auth.Responses;
using CareerConnect.Application.Auth.Services;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

if (args is ["--candidate-preview"])
{
    const string cv = """{"workExperiences":[{"description":"Used SQL and Docker. Private alice@example.com"}],"projects":[{"title":"JavaScript and React"}]}""";
    var (skills, work, projects) = CareerConnect.Infrastructure.Ai.SkillMatcher.Preview(
        ["SQL", "React", "Java", "Git"], ["Git"], null, cv, null);
    Assert(work.SequenceEqual(["SQL"]) && projects.SequenceEqual(["React"]) &&
        skills.Missing.SequenceEqual(["Java"]) && skills.Matched.SequenceEqual(["Git", "React", "SQL"]),
        "Preview separates job skills by section, omits unrelated details and keeps the original skill comparison.");
    var empty = CareerConnect.Infrastructure.Ai.SkillMatcher.Preview(["Java"], ["Java"], null, null, null);
    Assert(empty.WorkSkills.Length == 0 && empty.ProjectSkills.Length == 0 && empty.Skills.Matched.Length == 1,
        "A listed skill alone does not imply work or project experience.");
    return;
}

if (args is ["--defense-demo"])
{
    await DefenseDemoChecks.RunAsync();
    return;
}

if (args.Length == 1 && args[0] == "--feed-checks")
{
    await FeedChecks.RunAsync();
    return;
}

if (args.Length == 1 && args[0] == "--payment-history-checks")
{
    await PaymentHistoryChecks.RunAsync();
    await BillingCallbackChecks.RunAsync();
    return;
}

if (args.Length == 1 && args[0] == "--admin-recruiting-checks")
{
    await AdminRecruitingChecks.RunAsync();
    return;
}

if (args.Length == 1 && args[0] == "--job-offer-checks")
{
    await JobOfferChecks.RunAsync();
    return;
}

if (args.Length == 1 && args[0] == "--review-checks")
{
    await ReviewSecurityChecks.RunAsync();
    JobInputValidationChecks.Run();
    await BillingCallbackChecks.RunAsync();
    await CandidateEmbeddingChecks.RunAsync();
    await DefenseDemoChecks.CheckUnstructuredCvReviewAsync();
    await ApplicationResumeSnapshotChecks.RunAsync();
    await KybVerificationChecks.RunAsync();
    Console.WriteLine("Review checks passed without starting the API or connecting to a database.");
    return;
}

if (args.Length > 0 && args[0] == "--resume-face-smoke")
{
    if (args.Length != 3) throw new ArgumentException("Expected --resume-face-smoke <reference image> <output directory>.");
    await FaceLocatorChecks.RunSmokeAsync(args[1], args[2]);
    return;
}

if (args.Length > 0 && args[0] == "--avatar-cloudinary-smoke")
{
    if (args.Length != 3) throw new ArgumentException("Expected --avatar-cloudinary-smoke <API directory> <output directory>.");
    await AvatarCloudinarySmoke.RunAsync(args[1], args[2]);
    return;
}

if (args is ["--resume-skills", var cvPath])
{
    await ResumeLocalSmoke.RunAsync(cvPath, null);
    return;
}

if (args.Length > 0 && args[0] == "--resume-local-smoke")
{
    if (args.Length != 3) throw new ArgumentException("Expected --resume-local-smoke <CV path> <output directory>.");
    await ResumeLocalSmoke.RunAsync(args[1], args[2]);
    return;
}

const string testSigningKey = "careerconnect-offline-regression-signing-key-for-tests-only-2026";
var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["JwtSettings:Key"] = testSigningKey,
    ["JwtSettings:Issuer"] = "CareerConnect.RegressionTests",
    ["JwtSettings:Audience"] = "CareerConnect.RegressionTests"
}).Build();
var tokens = new JwtTokenService(configuration);
var user = new User
{
    Id = Guid.NewGuid(),
    Email = "offline-test@example.test",
    AccountType = AccountType.Candidate,
    Status = UserStatus.Active
};
var token = tokens.GenerateToken(user);
var handler = new JwtSecurityTokenHandler();
var principal = handler.ValidateToken(token, new TokenValidationParameters
{
    ValidateIssuerSigningKey = true,
    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(testSigningKey)),
    ValidateIssuer = true,
    ValidIssuer = "CareerConnect.RegressionTests",
    ValidateAudience = true,
    ValidAudience = "CareerConnect.RegressionTests",
    ValidateLifetime = true
}, out _);
Assert(principal.FindFirstValue(ClaimTypes.NameIdentifier) == user.Id.ToString(),
    "Active account receives a valid signed token with its own ID.");

foreach (var status in new[] { UserStatus.Unverified, UserStatus.Banned, UserStatus.Deleted })
{
    user.Status = status;
    AssertThrows<UnauthorizedAccessException>(() => tokens.GenerateToken(user),
        $"Token generation rejects {status} accounts.");
}

var activeUserId = Guid.NewGuid();
var unverifiedUserId = Guid.NewGuid();
var bannedUserId = Guid.NewGuid();
var deletedUserId = Guid.NewGuid();
var accountAccess = new FakeAccountAccessService(new Dictionary<Guid, UserStatus>
{
    [activeUserId] = UserStatus.Active,
    [unverifiedUserId] = UserStatus.Unverified,
    [bannedUserId] = UserStatus.Banned,
    [deletedUserId] = UserStatus.Deleted
});
var events = new AccountAccessJwtBearerEvents(accountAccess);

await CheckTokenAsync("Active mapped identity is accepted.", ClaimTypes.NameIdentifier, activeUserId.ToString(), true);
await CheckTokenAsync("Active sub identity is accepted.", "sub", activeUserId.ToString(), true);
await CheckTokenAsync("An old Active token is rejected after the account becomes Unverified.", ClaimTypes.NameIdentifier, unverifiedUserId.ToString(), false);
await CheckTokenAsync("An old Active token is rejected after the account is Banned.", ClaimTypes.NameIdentifier, bannedUserId.ToString(), false);
await CheckTokenAsync("An old Active token is rejected after the account is Deleted.", ClaimTypes.NameIdentifier, deletedUserId.ToString(), false);
await CheckTokenAsync("A token for a missing account is rejected.", ClaimTypes.NameIdentifier, Guid.NewGuid().ToString(), false);

var callsBeforeInvalidClaims = accountAccess.Calls;
await CheckTokenAsync("A malformed ID is rejected.", ClaimTypes.NameIdentifier, "not-a-guid", false);
await CheckTokenAsync("An empty Guid is rejected.", "sub", Guid.Empty.ToString(), false);
await CheckTokenAsync("A missing ID is rejected.", null, null, false);
Assert(accountAccess.Calls == callsBeforeInvalidClaims,
    "Invalid identity claims are rejected before querying account access.");

var refreshRequest = new RefreshTokenRequestDto { RefreshToken = "offline-refresh-token" };
var refreshedTokens = new AuthResponseDto { AccessToken = "fresh-access-token", RefreshToken = refreshRequest.RefreshToken };
var validRefresh = await new AuthController(new FakeAuthService(_ => Task.FromResult(refreshedTokens)))
    .RefreshToken(refreshRequest);
Assert(validRefresh.Result is OkObjectResult { StatusCode: 200 } ok && ReferenceEquals(ok.Value, refreshedTokens),
    "A valid refresh returns 200 with the refreshed tokens.");
var unauthorizedRefresh = await new AuthController(new FakeAuthService(_ =>
    Task.FromException<AuthResponseDto>(new UnauthorizedAccessException("Session expired."))))
    .RefreshToken(refreshRequest);
Assert(unauthorizedRefresh.Result is UnauthorizedObjectResult { StatusCode: 401 },
    "An invalid, expired, or inactive refresh returns 401.");
const string privateFailureDetails = "private-database-connection-details";
var failedRefresh = await new AuthController(new FakeAuthService(_ =>
    Task.FromException<AuthResponseDto>(new InvalidOperationException(privateFailureDetails))))
    .RefreshToken(refreshRequest);
Assert(failedRefresh.Result is ObjectResult { StatusCode: 500 } failure
        && JsonSerializer.SerializeToElement(failure.Value).GetProperty("message").GetString()
            == "Tạm thời chưa thể làm mới phiên đăng nhập. Vui lòng thử lại sau."
        && !JsonSerializer.Serialize(failure.Value).Contains(privateFailureDetails, StringComparison.Ordinal),
    "An internal refresh failure returns 500 with a generic message and no private error details.");
await CandidateOtpChecks.RunAsync();
await InterviewResponseChecks.RunAsync();
await JobOfferChecks.RunAsync();
await JobValidationChecks.RunAsync();
await JobPublicationChecks.RunAsync();
await AdminRecruitingChecks.RunAsync();
await JobPublicationTransactionChecks.RunAsync();
await DirectRecruitmentChecks.RunAsync();
await GoogleSignInChecks.RunAsync();
await ResumeParserChecks.RunAsync();
await AvatarChecks.RunAsync();
await FaceLocatorChecks.RunAsync();
await MatchExplanationChecks.RunAsync();
await DefenseDemoChecks.CheckUnstructuredCvReviewAsync();
CompanyContactVisibilityChecks.Run();
await CompanyMediaChecks.RunAsync();
await AccountSettingsChecks.RunAsync();
await ReviewSecurityChecks.RunAsync();
JobInputValidationChecks.Run();
await BillingCallbackChecks.RunAsync();
await CandidateEmbeddingChecks.RunAsync();
await ApplicationResumeSnapshotChecks.RunAsync();
await KybVerificationChecks.RunAsync();
Console.WriteLine("All offline regression checks passed. No API host or database was started.");

async Task CheckTokenAsync(string description, string? idClaimType, string? idValue, bool expectedAllowed)
{
    var claims = new List<Claim>
    {
        // A stale Active claim must never override the account status returned by the service.
        new("status", UserStatus.Active.ToString())
    };
    if (idClaimType is not null && idValue is not null) claims.Add(new Claim(idClaimType, idValue));
    var context = new TokenValidatedContext(
        new DefaultHttpContext(),
        new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler)),
        new JwtBearerOptions())
    {
        Principal = new ClaimsPrincipal(new ClaimsIdentity(claims, JwtBearerDefaults.AuthenticationScheme))
    };
    await events.TokenValidated(context);
    Assert((context.Result?.Failure is null) == expectedAllowed, description);
}

static void Assert(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException($"FAIL: {description}");
    Console.WriteLine($"PASS: {description}");
}

static void AssertThrows<TException>(Action action, string description) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        Console.WriteLine($"PASS: {description}");
        return;
    }
    throw new InvalidOperationException($"FAIL: {description}");
}

sealed class FakeAccountAccessService(IReadOnlyDictionary<Guid, UserStatus> accounts) : IAccountAccessService
{
    public int Calls { get; private set; }

    public Task<bool> IsActiveAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls++;
        return Task.FromResult(accounts.TryGetValue(userId, out var status) && status == UserStatus.Active);
    }
}

sealed class FakeAuthService(Func<RefreshTokenRequestDto, Task<AuthResponseDto>> refresh) : IAuthService
{
    public Task<CandidateOtpResponseDto> ResendCandidateOtpAsync(ResendCandidateOtpRequestDto request) => throw new NotSupportedException();
    public Task<CandidateOtpResponseDto> ChangeCandidateRegistrationEmailAsync(ChangeCandidateRegistrationEmailRequestDto request) => throw new NotSupportedException();
    public Task<AuthResponseDto> RefreshTokenAsync(RefreshTokenRequestDto request) => refresh(request);
    public Task<AuthResponseDto> LoginAsync(LoginRequestDto request, AccountType expectedAccountType) => throw new NotSupportedException();
    public Task<AuthResponseDto> GoogleLoginAsync(VerifiedGoogleAccount google, AccountType portal, string? linkPassword, CancellationToken token) => throw new NotSupportedException();
    public Task<AuthResponseDto?> CompleteGoogleEmployerRegistrationAsync(CompleteGoogleEmployerRegistrationRequestDto request, CancellationToken token, Stream? license = null) => throw new NotSupportedException();
    public Task<AuthResponseDto> RegisterCandidateAsync(RegisterCandidateRequestDto request) => throw new NotSupportedException();
    public Task<AuthResponseDto> RegisterEmployerAsync(RegisterEmployerRequestDto request, Stream? license = null, CancellationToken token = default) => throw new NotSupportedException();
    public Task<bool> VerifyEmailAsync(VerifyEmailRequestDto request) => throw new NotSupportedException();
    public Task<bool> VerifyEmployerOtpAsync(VerifyEmployerOtpRequestDto request) => throw new NotSupportedException();
}
