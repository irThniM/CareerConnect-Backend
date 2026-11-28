using System.Reflection;
using System.Text.Json;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.Auth.Exceptions;
using CareerConnect.Application.Auth.Requests;
using CareerConnect.Application.Auth.Services;
using CareerConnect.Infrastructure.Ai;
using Microsoft.AspNetCore.Mvc;

internal static class ReviewSecurityChecks
{
    public static async Task RunAsync()
    {
        var fakeService = DispatchProxy.Create<IAuthService, ReviewAuthFailureProxy>();
        var proxy = (ReviewAuthFailureProxy)(object)fakeService;
        var controller = new AuthController(fakeService);
        foreach (var failure in new Exception[] { new AuthRequestException("Invalid input for user."), new InvalidOperationException("private-connection-details") })
        {
            proxy.Failure = failure;
            var results = new IActionResult?[]
            {
                (await controller.CandidateLogin(new LoginRequestDto())).Result,
                (await controller.EmployerLogin(new LoginRequestDto())).Result,
                (await controller.AdminLogin(new LoginRequestDto())).Result,
                await controller.RegisterEmployer(new RegisterEmployerRequestDto()),
                await controller.VerifyEmployerOtp(new VerifyEmployerOtpRequestDto()),
            };
            Check(results.All(result => result is ObjectResult value
                && value.StatusCode == (failure is AuthRequestException ? 400 : 503)
                && !JsonSerializer.Serialize(value.Value).Contains("private-connection-details")),
                failure is AuthRequestException ? "Auth validation errors remain actionable across login/employer registration." : "Unexpected auth errors return 503 without exposing internal details.");
        }

        ITextEmbedding service = LocalTextEmbedding.Instance;
        var vector = await service.GetEmbeddingAsync("Backend C# SQL Server");
        var repeat = await service.GetEmbeddingAsync("Backend C# SQL Server");
        var related = await service.GetEmbeddingAsync("Backend Developer .NET C# SQL Server");
        var unrelated = await service.GetEmbeddingAsync("Soạn học liệu và giảng dạy trực tuyến");
        Check(vector.Length == LocalTextEmbedding.Dimensions && vector.All(float.IsFinite)
            && vector.SequenceEqual(repeat) && Math.Abs(vector.Sum(value => value * value) - 1) < 0.0001,
            "The embedded local model produces repeatable normalized vectors.");
        Check(vector.Zip(related).Sum(item => item.First * item.Second)
            > vector.Zip(unrelated).Sum(item => item.First * item.Second),
            "A related .NET description scores above the unrelated education description.");
        Check((await service.GetEmbeddingAsync("  ")).Length == 0 &&
            (await service.GetEmbeddingAsync("Đào tạo")).SequenceEqual(await service.GetEmbeddingAsync("Dao tao")),
            "Empty text is skipped and Vietnamese accents are normalized consistently.");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"FAIL: {description}");
        Console.WriteLine($"PASS: {description}");
    }


}

public class ReviewAuthFailureProxy : DispatchProxy
{
    public Exception Failure { get; set; } = new InvalidOperationException();
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw Failure;
}
