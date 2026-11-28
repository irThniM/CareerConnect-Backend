using System.Reflection;
using System.Security.Claims;
using CareerConnect.Api.Controllers;
using CareerConnect.Application.Employer.Requests;
using CareerConnect.Application.Jobs.Exceptions;
using CareerConnect.Application.Jobs.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

internal static class JobValidationChecks
{
    public static async Task RunAsync()
    {
        var service = DispatchProxy.Create<IJobService, InvalidSkillJobProxy>();
        var controller = new EmployerJobController(service, NullLogger<EmployerJobController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim("account_type", "Employer"),
                        new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())
                    }, "offline-test"))
                }
            }
        };
        var request = new CreateJobRequestDto { RequiredSkillIds = new List<long> { 999 } };
        Check(await controller.CreateJob(request) is BadRequestObjectResult,
            "Creating a job with unavailable skills returns 400 instead of 500.");
        Check(await controller.UpdateJob(1, request, CancellationToken.None) is BadRequestObjectResult,
            "Updating a job reports the same skill validation error as creating one.");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"FAIL: {description}");
        Console.WriteLine($"PASS: {description}");
    }
}

public class InvalidSkillJobProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
    {
        nameof(IJobService.CreateJobAsync) => Task.FromException<string>(new InvalidJobSkillException("Kỹ năng không còn khả dụng.")),
        nameof(IJobService.UpdateJobAsync) => Task.FromException<bool>(new InvalidJobSkillException("Kỹ năng không còn khả dụng.")),
        _ => throw new NotSupportedException()
    };
}
