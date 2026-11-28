namespace CareerConnect.Application.Interviews.Exceptions;

public enum InterviewResponseError
{
    NotFound,
    InvalidRequest,
    Conflict
}

public sealed class InterviewResponseException(InterviewResponseError error, string message) : Exception(message)
{
    public InterviewResponseError Error { get; } = error;
}
