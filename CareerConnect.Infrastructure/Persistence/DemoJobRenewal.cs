using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Infrastructure.Persistence;

public static class DemoJobRenewal
{
    public const string GraduationLicense = "demo://careerconnect/graduation";
    public const string EmployerBatchLicense = "demo://careerconnect/employer-0615";

    public static IQueryable<Job> ForDemoCompanies(AppDbContext db) =>
        db.Jobs.Where(job => job.Company.Status == "ACTIVE"
            && (job.Company.LicensePdfUrl == GraduationLicense || job.Company.LicensePdfUrl == EmployerBatchLicense));

    public static Task<int> RenewAsync(AppDbContext db, DateTime now, CancellationToken ct = default)
    {
        var cutoff = now.AddDays(1);
        var deadline = now.AddDays(JobPublicationPolicy.PublicationDays);

        // Demo only. OPEN rows can be effectively expired. Leave deliberately closed, pending,
        // or rejected jobs in their current state, and preserve the posting date and applications.
        // Checking the cutoff in the UPDATE also makes the renewal safe across API instances.
        return ForDemoCompanies(db)
            .Where(job => job.Status == "OPEN"
                && (job.ApplicationDeadline ?? job.CreatedAt.AddDays(JobPublicationPolicy.PublicationDays)) <= cutoff)
            .ExecuteUpdateAsync(update => update
                .SetProperty(job => job.ApplicationDeadline, (DateTime?)deadline)
                .SetProperty(job => job.UpdatedAt, now), ct);
    }
}
