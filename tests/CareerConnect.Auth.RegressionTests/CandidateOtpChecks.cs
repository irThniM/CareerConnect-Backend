using System.Text.Json;
using CareerConnect.Application.Auth.Exceptions;
using CareerConnect.Application.Auth.Requests;
using CareerConnect.Infrastructure.Auth;
using CareerConnect.Infrastructure.Email;
using Microsoft.Extensions.Caching.Memory;

internal static class CandidateOtpChecks
{
    public static async Task RunAsync()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var mail = new FakeMail();
        var clock = new TestClock();
        var service = new CandidateRegistrationOtpService(cache, mail, clock);
        var request = new RegisterCandidateRequestDto { Email = "old@example.test", FullName = "Test Candidate" };
        foreach (var invalidPassword in new[] { "1234567", new string(' ', 8), new string('á', 37) })
        {
            request.Password = invalidPassword;
            await RejectAsync(() => service.StartAsync(request), "Invalid registration password is rejected before sending OTP.");
        }
        Check(mail.SentCount == 0, "No email was sent for an invalid password.");
        request.Password = new string('á', 36); // Exactly 72 UTF-8 bytes.
        var started = await service.StartAsync(request);
        var token = started.RegistrationToken;
        var oldCode = mail.LastCode;
        Check(token.Length == 64 && mail.LastEmail == request.Email && started.RetryAfterSeconds == 45,
            "Initial registration emails a code and returns a private registration capability.");
        await RejectAsync(() => service.ResendAsync("unknown-token"), "Unknown registration cannot resend or inspect another registration.");
        var cooldown = await RejectAsync(() => service.ResendAsync(token), "Resend enforces its server-side cooldown.");
        Check(cooldown.RetryAfterSeconds == 45 && mail.SentCount == 1, "Cooldown returns retry-after without sending email.");

        await RejectAsync(() => service.ResendAsync(token, "not-an-email"), "Invalid new email is rejected.");
        await RejectAsync(() => service.ResendAsync(token, "used@example.test", _ => Task.FromResult(true)),
            "An email already registered is rejected.");
        Check(mail.SentCount == 1, "Rejected email changes send no messages.");

        mail.FailNext = true;
        try { await service.ResendAsync(token, "new@example.test"); throw new Exception("Expected mail failure."); }
        catch (IOException) { }
        await service.VerifyAsync(Verify(token, request.Email, oldCode), _ => Task.FromResult(false));
        Check(mail.LastEmail == request.Email, "Failed email delivery preserves the original address and valid OTP.");

        var changed = await service.ResendAsync(token, "new@example.test", _ => Task.FromResult(false));
        var changedCode = mail.LastCode;
        Check(changed.Email == "new@example.test" && changedCode != oldCode,
            "Email change sends a fresh code to the new address.");
        await RejectAsync(() => service.VerifyAsync(Verify(token, request.Email, oldCode), _ => Task.FromResult(true)),
            "Old address/code is invalid after a successful change.");
        await RejectAsync(() => service.VerifyAsync(Verify("wrong-token", changed.Email, changedCode), _ => Task.FromResult(true)),
            "Correct OTP still requires the matching registration capability.");

        clock.Advance(TimeSpan.FromSeconds(45));
        var resent = await service.ResendAsync(token);
        var resentCode = mail.LastCode;
        Check(resent.Email == changed.Email && resentCode != changedCode,
            "Resend generates a fresh code for the current address.");
        await RejectAsync(() => service.VerifyAsync(Verify(token, changed.Email, changedCode), _ => Task.FromResult(true)),
            "Previous OTP is rejected after resend.");
        await service.VerifyAsync(Verify(token, changed.Email, resentCode), registration =>
        {
            Check(registration.Email == changed.Email && registration.FullName == request.FullName
                && registration.Password == request.Password, "Verification keeps the original name/password and updated address.");
            return Task.FromResult(true);
        });
        await RejectAsync(() => service.VerifyAsync(Verify(token, changed.Email, resentCode), _ => Task.FromResult(true)),
            "A completed registration cannot replay its code.");

        var expired = await service.StartAsync(request);
        clock.Advance(TimeSpan.FromMinutes(16));
        await RejectAsync(() => service.ResendAsync(expired.RegistrationToken), "Expired registrations must start again.");

        var limited = await service.StartAsync(request);
        for (var i = 0; i < 5; i++)
            await RejectAsync(() => service.VerifyAsync(Verify(limited.RegistrationToken, request.Email, "000000"), _ => Task.FromResult(true)),
                $"Wrong OTP attempt {i + 1} is rejected.");
        await RejectAsync(() => service.VerifyAsync(Verify(limited.RegistrationToken, request.Email, mail.LastCode), _ => Task.FromResult(true)),
            "Five wrong guesses invalidate the pending registration.");

        var parallel = await service.StartAsync(request);
        clock.Advance(TimeSpan.FromSeconds(45));
        var before = mail.SentCount;
        var first = service.ResendAsync(parallel.RegistrationToken);
        var second = RejectAsync(() => service.ResendAsync(parallel.RegistrationToken), "Concurrent resend is limited to one delivery.");
        await Task.WhenAll(first, second);
        Check(mail.SentCount == before + 1, "Concurrent requests send exactly one new code.");
    }

    private static VerifyEmailRequestDto Verify(string token, string email, string otp) => new()
    { RegistrationToken = token, Email = email, Otp = otp };

    private static async Task<CandidateOtpException> RejectAsync(Func<Task> operation, string description)
    {
        try { await operation(); }
        catch (CandidateOtpException error) { Console.WriteLine($"PASS: {description}"); return error; }
        throw new InvalidOperationException($"FAIL: {description}");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"FAIL: {description}");
        Console.WriteLine($"PASS: {description}");
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan value) => _now += value;
    }

    private sealed class FakeMail : IEmailService
    {
        public bool FailNext { get; set; }
        public int SentCount { get; private set; }
        public string LastEmail { get; private set; } = string.Empty;
        public string LastCode { get; private set; } = string.Empty;
        public Task SendEmailWithTemplateAsync(string toEmail, int templateId, object parameters)
        {
            if (FailNext) { FailNext = false; throw new IOException("Simulated email outage."); }
            SentCount++;
            LastEmail = toEmail;
            LastCode = JsonSerializer.SerializeToElement(parameters).GetProperty("OtpCode").GetString()!;
            return Task.CompletedTask;
        }
    }
}
