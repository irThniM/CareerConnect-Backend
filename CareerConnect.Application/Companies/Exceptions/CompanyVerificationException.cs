namespace CareerConnect.Application.Companies.Exceptions;

public sealed class CompanyVerificationException(string message, bool isConflict = false, Exception? innerException = null)
    : Exception(message, innerException)
{
    public bool IsConflict { get; } = isConflict;
}
