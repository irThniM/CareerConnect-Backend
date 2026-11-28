using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;

namespace CareerConnect.Infrastructure.Persistence;

/// <summary>Uses the same current membership wherever the employer profile is read or changed.</summary>
public static class CompanyMembershipSelection
{
    public static IOrderedQueryable<CompanyMember> ForEmployerProfile(
        this IQueryable<CompanyMember> members, Guid userId) => members
        .Where(member => member.UserId == userId)
        .OrderByDescending(member => member.Status == "ACTIVE")
        .ThenByDescending(member => member.MemberRole == "OWNER")
        .ThenBy(member => member.Id);

    internal static string? EmployerPortalDenial(CompanyMember? member) => member switch
    {
        { MemberRole: "RECRUITER", Status: "PENDING" } => "Email đã xác thực. Yêu cầu gia nhập đang chờ chủ doanh nghiệp duyệt.",
        { MemberRole: "RECRUITER", Status: "REJECTED" } => "Yêu cầu gia nhập đã bị từ chối. Liên hệ chủ doanh nghiệp để được xem xét lại.",
        { Status: "ACTIVE", CompanyProfile.Status: "ACTIVE" } => null,
        { MemberRole: "OWNER", Status: "PENDING", CompanyProfile.Status: "PENDING" or "ACTIVE" } => null,
        _ => "Tài khoản chưa được cấp quyền vào doanh nghiệp."
    };

    public static IQueryable<CompanyMember> WithVerifiedBusiness(this IQueryable<CompanyMember> members) =>
        members.Where(member => member.User.Status == UserStatus.Active && member.User.AccountType == AccountType.Employer
            && member.Status == "ACTIVE" && member.CompanyProfile.Status == "ACTIVE"
            && !string.IsNullOrWhiteSpace(member.CompanyProfile.LicensePdfUrl));

    public static IQueryable<CompanyProfile> OpenForRecruiterRequests(this IQueryable<CompanyProfile> companies) =>
        companies.Where(company => company.Status == "ACTIVE" && !string.IsNullOrWhiteSpace(company.LicensePdfUrl)
            && company.CompanyMembers.Any(member => member.MemberRole == "OWNER" && member.Status == "ACTIVE"
                && member.User.Status == UserStatus.Active && member.User.AccountType == AccountType.Employer));
}
