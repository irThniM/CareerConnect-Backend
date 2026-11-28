using CareerConnect.Domain.Entities;

namespace CareerConnect.Domain.Common;

public static class JobPublicationPolicy
{
    public const int PublicationDays = 30;

    public static DateTime ExpiresAt(Job job) =>
        job.ApplicationDeadline ?? job.CreatedAt.AddDays(PublicationDays);

    public static string EffectiveStatus(Job job, DateTime now) =>
        job.Status == "OPEN" && ExpiresAt(job) <= now ? "EXPIRED" : job.Status;

    public static bool IsAccepting(Job job, DateTime now) => EffectiveStatus(job, now) == "OPEN";
}
