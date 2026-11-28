using CareerConnect.Domain.Entities;

namespace CareerConnect.Domain.Common;

public static class JobOfferWorkflow
{
    public static string EffectiveStatus(JobOffer offer, DateTimeOffset now) =>
        offer.Status == "PENDING" && offer.RespondBy <= now ? "EXPIRED" : offer.Status;

    public static bool CanSend(string applicationStatus) => applicationStatus is "REVIEWING" or "INTERVIEW" or "OFFERED";

    public static string? Transition(string status, bool candidate, string action) => (status, candidate, action) switch
    {
        ("PENDING", true, "ACCEPT") => "ACCEPTED",
        ("PENDING", true, "DECLINE") => "DECLINED",
        ("PENDING", false, "WITHDRAW") => "WITHDRAWN",
        ("ACCEPTED", false, "HIRE") => "HIRED",
        _ => null
    };

    public static string ApplicationStatusAfter(string offerStatus) => offerStatus switch
    {
        "HIRED" => "HIRED",
        "DECLINED" or "WITHDRAWN" => "REVIEWING",
        _ => "OFFERED"
    };
}
