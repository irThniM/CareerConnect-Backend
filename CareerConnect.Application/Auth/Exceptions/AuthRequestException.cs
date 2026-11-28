namespace CareerConnect.Application.Auth.Exceptions;

// A validation failure whose message is intentionally safe to show to the user.
public sealed class AuthRequestException(string message) : Exception(message);
