using CareerConnect.Application.Auth.Requests;
using CareerConnect.Application.Auth.Responses;
using CareerConnect.Domain.Enums;

namespace CareerConnect.Application.Auth.Services
{
    public interface IAuthService
    {
        Task<AuthResponseDto> LoginAsync(LoginRequestDto request, AccountType expectedAccountType);
        Task<AuthResponseDto> GoogleLoginAsync(VerifiedGoogleAccount google, AccountType portal, string? linkPassword, CancellationToken token);
        Task<AuthResponseDto?> CompleteGoogleEmployerRegistrationAsync(CompleteGoogleEmployerRegistrationRequestDto request, CancellationToken token, Stream? license = null);
        Task<AuthResponseDto> RegisterCandidateAsync(RegisterCandidateRequestDto request);
        Task<CandidateOtpResponseDto> ResendCandidateOtpAsync(ResendCandidateOtpRequestDto request);
        Task<CandidateOtpResponseDto> ChangeCandidateRegistrationEmailAsync(ChangeCandidateRegistrationEmailRequestDto request);
        Task<AuthResponseDto> RegisterEmployerAsync(RegisterEmployerRequestDto request, Stream? license = null, CancellationToken token = default);
        Task<bool> VerifyEmailAsync(VerifyEmailRequestDto request);
        Task<bool> VerifyEmployerOtpAsync(VerifyEmployerOtpRequestDto request);
        Task<AuthResponseDto> RefreshTokenAsync(RefreshTokenRequestDto request);
    }
}
