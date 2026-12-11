using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using CareerConnect.Application.Auth;
using CareerConnect.Application.Auth.Exceptions;
using CareerConnect.Application.Auth.Requests;
using CareerConnect.Application.Auth.Responses;
using CareerConnect.Infrastructure.Email;
using Microsoft.Extensions.Caching.Memory;

namespace CareerConnect.Infrastructure.Auth;

// Pending registrations are identified by an unguessable capability, never just an email address.
public sealed class CandidateRegistrationOtpService(
    IMemoryCache cache, IEmailService emailService, TimeProvider? timeProvider = null)
{
    private const int CooldownSeconds = 45;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private sealed class PendingRegistration
    {
        public required RegisterCandidateRequestDto Registration { get; set; }
        public required string OtpHash { get; set; }
        public required DateTimeOffset ExpiresAt { get; set; }
        public required DateTimeOffset NextResendAt { get; set; }
        public required DateTimeOffset NextEmailChangeAt { get; set; }
        public int FailedAttempts { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    public async Task<CandidateOtpResponseDto> StartAsync(RegisterCandidateRequestDto request)
    {
        var email = ValidateEmail(request.Email);
        if (string.IsNullOrWhiteSpace(request.FullName))
            throw new CandidateOtpException("Vui lòng nhập họ tên.");
        if (!NewPasswordPolicy.IsValid(request.Password))
            throw new CandidateOtpException(NewPasswordPolicy.ErrorMessage);

        var registration = new RegisterCandidateRequestDto
        {
            Email = email, FullName = request.FullName.Trim(), Password = request.Password
        };
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var otp = GenerateOtp();
        await SendAsync(registration, otp);
        var now = _clock.GetUtcNow();
        cache.Set(Key(token), new PendingRegistration
        {
            Registration = registration, OtpHash = Hash(otp), ExpiresAt = now.AddMinutes(15),
            NextResendAt = now.AddSeconds(CooldownSeconds), NextEmailChangeAt = now
        }, TimeSpan.FromMinutes(15));
        return Response(token, email);
    }

    public async Task<CandidateOtpResponseDto> ResendAsync(string token, string? newEmail = null,
        Func<string, Task<bool>>? emailAlreadyUsed = null)
    {
        var pending = Get(token);
        await pending.Gate.WaitAsync();
        try
        {
            EnsureCurrent(token, pending);
            var changingEmail = newEmail is not null;
            var email = changingEmail ? ValidateEmail(newEmail!) : pending.Registration.Email;
            if (changingEmail && email.Equals(pending.Registration.Email, StringComparison.OrdinalIgnoreCase))
                throw new CandidateOtpException("Vui lòng nhập địa chỉ email mới khác email hiện tại.");
            var waitUntil = changingEmail ? pending.NextEmailChangeAt : pending.NextResendAt;
            var remaining = (int)Math.Ceiling((waitUntil - _clock.GetUtcNow()).TotalSeconds);
            if (remaining > 0)
                throw new CandidateOtpException($"Vui lòng chờ {remaining} giây trước khi gửi mã tiếp.", remaining);
            if (changingEmail && emailAlreadyUsed is not null && await emailAlreadyUsed(email))
                throw new CandidateOtpException("Email này đã được sử dụng.");

            var registration = new RegisterCandidateRequestDto
            {
                Email = email, FullName = pending.Registration.FullName, Password = pending.Registration.Password
            };
            string otp;
            do { otp = GenerateOtp(); } while (Hash(otp) == pending.OtpHash);
            // Commit the new address/code only after the email provider accepts the message.
            await SendAsync(registration, otp);
            var now = _clock.GetUtcNow();
            pending.Registration = registration;
            pending.OtpHash = Hash(otp);
            pending.ExpiresAt = now.AddMinutes(15);
            pending.NextResendAt = now.AddSeconds(CooldownSeconds);
            pending.NextEmailChangeAt = now.AddSeconds(CooldownSeconds);
            pending.FailedAttempts = 0;
            cache.Set(Key(token), pending, TimeSpan.FromMinutes(15));
            return Response(token, email);
        }
        finally { pending.Gate.Release(); }
    }

    public async Task<bool> VerifyAsync(VerifyEmailRequestDto request,
        Func<RegisterCandidateRequestDto, Task<bool>> createAccount)
    {
        var pending = Get(request.RegistrationToken);
        await pending.Gate.WaitAsync();
        try
        {
            EnsureCurrent(request.RegistrationToken, pending);
            if (!pending.Registration.Email.Equals(request.Email?.Trim(), StringComparison.OrdinalIgnoreCase)
                || !CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(pending.OtpHash), Convert.FromHexString(Hash(request.Otp ?? string.Empty))))
            {
                if (++pending.FailedAttempts >= 5)
                {
                    cache.Remove(Key(request.RegistrationToken));
                    throw new CandidateOtpException("Bạn đã nhập sai mã 5 lần. Vui lòng đăng ký lại.");
                }
                throw new CandidateOtpException("Mã OTP không chính xác hoặc không thuộc email hiện tại.");
            }
            var result = await createAccount(pending.Registration);
            if (result) cache.Remove(Key(request.RegistrationToken));
            return result;
        }
        finally { pending.Gate.Release(); }
    }

    private PendingRegistration Get(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 128
            || !cache.TryGetValue(Key(token), out PendingRegistration? pending) || pending is null
            || pending.ExpiresAt <= _clock.GetUtcNow())
            throw new CandidateOtpException("Phiên đăng ký đã hết hạn. Vui lòng đăng ký lại.");
        return pending;
    }

    private void EnsureCurrent(string token, PendingRegistration expected)
    {
        if (!ReferenceEquals(Get(token), expected))
            throw new CandidateOtpException("Phiên đăng ký đã hết hạn. Vui lòng đăng ký lại.");
    }

    private Task SendAsync(RegisterCandidateRequestDto registration, string otp) =>
        emailService.SendEmailWithTemplateAsync(registration.Email, 1,
            new { FullName = registration.FullName, OtpCode = otp });

    private static string ValidateEmail(string email)
    {
        var trimmed = email?.Trim() ?? string.Empty;
        if (trimmed.Length > 255 || !new EmailAddressAttribute().IsValid(trimmed))
            throw new CandidateOtpException("Vui lòng nhập địa chỉ email hợp lệ.");
        return trimmed;
    }

    private static string GenerateOtp() => RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Key(string token) => $"CandidateRegistration:{Hash(token)}";
    private static CandidateOtpResponseDto Response(string token, string email) => new()
    {
        Email = email, RegistrationToken = token, RetryAfterSeconds = CooldownSeconds
    };
}
