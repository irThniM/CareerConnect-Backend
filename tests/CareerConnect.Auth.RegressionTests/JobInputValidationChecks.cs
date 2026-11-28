using System.ComponentModel.DataAnnotations;
using CareerConnect.Application.Employer.Requests;

internal static class JobInputValidationChecks
{
    public static void Run()
    {
        Check(Errors(Valid()).Count == 0 && Errors(Valid(request =>
            { request.IsSalaryNegotiable = true; request.SalaryMin = null; request.SalaryMax = null; })).Count == 0,
            "Job requests accept a valid VND salary range and negotiable salary with no numeric range.");

        var invalidNumbers = Errors(Valid(request => { request.Quantity = -1; request.SalaryMin = -100m; request.SalaryMax = 300_000_001m; }));
        Check(Has(invalidNumbers, nameof(CreateJobRequestDto.Quantity))
            && Has(invalidNumbers, nameof(CreateJobRequestDto.SalaryMin)) && Has(invalidNumbers, nameof(CreateJobRequestDto.SalaryMax)),
            "Job API validation rejects negative quantity/salary and salary above the form's 300 million VND limit.");

        var inverted = Errors(Valid(request => { request.SalaryMin = 20_000_000m; request.SalaryMax = 10_000_000m; }));
        var absent = Errors(Valid(request => { request.SalaryMin = null; request.SalaryMax = null; }));
        Check(Has(inverted, nameof(CreateJobRequestDto.SalaryMax)) && Has(absent, nameof(CreateJobRequestDto.SalaryMin))
            && Has(absent, nameof(CreateJobRequestDto.SalaryMax)),
            "Non-negotiable salary requires both bounds and an upper bound no smaller than the lower bound.");

        var codes = Errors(Valid(request => { request.EmploymentType = "ANYTHING"; request.WorkMode = "ANYTHING"; }));
        Check(Has(codes, nameof(CreateJobRequestDto.EmploymentType)) && Has(codes, nameof(CreateJobRequestDto.WorkMode)),
            "Create, edit and repost DTO rejects unsupported employment and work-mode codes.");

        var empty = Errors(new CreateJobRequestDto());
        Check(new[] { nameof(CreateJobRequestDto.Title), nameof(CreateJobRequestDto.Position), nameof(CreateJobRequestDto.CategoryId),
                nameof(CreateJobRequestDto.Location), nameof(CreateJobRequestDto.JobDescription), nameof(CreateJobRequestDto.JobRequirements) }
            .All(member => Has(empty, member)),
            "Required job content is validated before a request can spend a credit or call embedding.");
    }

    private static CreateJobRequestDto Valid(Action<CreateJobRequestDto>? change = null)
    {
        var request = new CreateJobRequestDto
        {
            Title = "Frontend developer", Position = "Developer", CategoryId = 1, Quantity = 2,
            EmploymentType = "FULL_TIME", WorkMode = "ONSITE", Location = "Ho Chi Minh City",
            SalaryMin = 10_000_000m, SalaryMax = 20_000_000m,
            JobDescription = new string('D', 50), JobRequirements = new string('R', 50)
        };
        change?.Invoke(request);
        return request;
    }

    private static List<ValidationResult> Errors(CreateJobRequestDto request)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), results, validateAllProperties: true);
        return results;
    }

    private static bool Has(IEnumerable<ValidationResult> results, string member) => results.Any(result => result.MemberNames.Contains(member));

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + description);
        Console.WriteLine("PASS: " + description);
    }
}
