namespace CareerConnect.Application.Auth.Exceptions;

public sealed class CandidateOtpException(string message, int retryAfterSeconds = 0) : Exception(message)
{
    public int RetryAfterSeconds { get; } = retryAfterSeconds;
}
