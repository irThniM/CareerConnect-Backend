using System.ComponentModel.DataAnnotations;

namespace CareerConnect.Application.Auth.Requests;

public sealed record CompleteGoogleEmployerRegistrationRequestDto(
    [Required, StringLength(64, MinimumLength = 64)] string OnboardingToken,
    [Required] RegisterEmployerRequestDto Registration);
