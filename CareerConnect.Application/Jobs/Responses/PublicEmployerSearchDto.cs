namespace CareerConnect.Application.Jobs.Responses;

public sealed record PublicEmployerDto(long Id, string Name, string? Industry, string? LogoUrl, int OpenJobs, string? Address = null);

public sealed record PublicEmployerSearchDto(
    IReadOnlyList<PublicEmployerDto> Items,
    IReadOnlyList<string> Industries,
    int Page,
    int PageSize,
    int TotalCount);
