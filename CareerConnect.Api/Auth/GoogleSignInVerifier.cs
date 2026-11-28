using System.IdentityModel.Tokens.Jwt;
using System.Net.Mail;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using CareerConnect.Application.Auth.Requests;

namespace CareerConnect.Api.Auth;

public sealed class GoogleSignInVerifier(IConfiguration settings, IConfigurationManager<OpenIdConnectConfiguration> metadata)
{

    public string? ClientId => settings["GoogleAuth:ClientId"]?.Trim() is { Length: > 0 } id ? id : null;

    public async Task<VerifiedGoogleAccount> VerifyAsync(string credential, CancellationToken token)
    {
        var audience = ClientId ?? throw new InvalidOperationException("Google sign-in is not configured.");
        var config = await metadata.GetConfigurationAsync(token);
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var validation = new TokenValidationParameters
        {
            ValidateIssuer = true, ValidIssuers = ["accounts.google.com", "https://accounts.google.com"],
            ValidateAudience = true, ValidAudience = audience, IgnoreTrailingSlashWhenValidatingAudience = false,
            RequireSignedTokens = true, ValidateIssuerSigningKey = true, IssuerSigningKeys = config.SigningKeys,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256], RequireExpirationTime = true,
            ValidateLifetime = true, ClockSkew = TimeSpan.FromMinutes(1)
        };
        try
        {
            var principal = handler.ValidateToken(credential, validation, out _);
            string? Claim(string key) => principal.FindFirst(key)?.Value;
            var email = Claim("email")?.Trim().ToLowerInvariant();
            var subject = Claim("sub");
            if (string.IsNullOrWhiteSpace(subject) || subject.Length > 255 || email is null || email.Length > 254
                || !MailAddress.TryCreate(email, out var address) || address.Address != email
                || !string.Equals(Claim("email_verified"), "true", StringComparison.OrdinalIgnoreCase)
                || (Claim("azp") is { } presenter && presenter != audience))
                throw new SecurityTokenException("Invalid Google account claims.");
            return new VerifiedGoogleAccount(subject, email, Claim("name"),
                email.EndsWith("@gmail.com", StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(Claim("hd")));
        }
        catch (SecurityTokenSignatureKeyNotFoundException) { metadata.RequestRefresh(); throw; }
    }
}
