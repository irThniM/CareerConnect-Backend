namespace CareerConnect.Application.Jobs.Exceptions;

public sealed class JobPublicationConflictException : Exception
{
    public JobPublicationConflictException(string message) : base(message)
    {
    }
}
