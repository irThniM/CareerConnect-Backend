using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Ai;

internal sealed class DemoJobBuilder(
    IReadOnlyList<JobCategory> categories, IReadOnlyList<Skill> skills)
{
    public const string LegacyTitlePrefix = "[DEMO] ";

    public static string WithoutLegacyTitlePrefix(string title) =>
        title.StartsWith(LegacyTitlePrefix, StringComparison.OrdinalIgnoreCase) ? title[LegacyTitlePrefix.Length..] : title;

    public Job Create(CompanyMember member, DemoCompany sample, DemoRole role)
    {
        var now = DateTime.UtcNow;
        var title = role.Title;
        var location = string.IsNullOrWhiteSpace(member.CompanyProfile.Address) ? sample.Location : member.CompanyProfile.Address;
        var category = categories.FirstOrDefault(item => sample.CategorySlugs.Contains(item.Slug)) ?? categories[0];
        var requiredSkills = skills.Where(skill => role.Skills.Contains(skill.Name, StringComparer.OrdinalIgnoreCase))
            .DistinctBy(skill => skill.Name.ToLowerInvariant()).ToList();
        var requirements = $"Nắm kiến thức nền tảng về {string.Join(", ", role.Skills)}. Có sản phẩm học tập hoặc dự án minh họa và sẵn sàng làm việc theo nhóm.";
        var normalized = EmbeddingSourceText.Job(title, role.Title, requiredSkills.Select(skill => skill.Name),
            requirements, role.Description, "Dưới 1 năm");
        var profile = new JobProfile
        {
            EmploymentType = role.EmploymentType, WorkMode = role.WorkMode, Quantity = 2,
            SalaryMin = role.SalaryMin, SalaryMax = role.SalaryMin + 6_000_000, Location = location,
            ExperienceRequired = "Dưới 1 năm", JobDescription = role.Description, JobRequirements = requirements,
            JobBenefits = "Có người hướng dẫn và lịch đánh giá năng lực. Tin đăng phục vụ demo.",
            NormalizedText = normalized,
            RequiredSkills = requiredSkills.Select(skill => new JobRequiredSkill { SkillId = skill.Id }).ToList()
        };
        var encoder = LocalTextEmbedding.Instance;
        profile.LocalEmbedding = LocalTextEmbedding.ToVector(encoder.Encode(normalized));
        profile.LocalEmbeddingVersion = encoder.Version;
        return new Job
        {
            Company = member.CompanyProfile, CreatedByMember = member, CategoryId = category.Id, Title = title,
            Position = role.Title, Status = "OPEN", ApplicationDeadline = now.AddDays(JobPublicationPolicy.PublicationDays), JobProfile = profile
        };
    }
}

internal static class ExtraDemoJobs
{
    public static readonly DemoRole[][] ByCompany =
    [
        [
            new("Junior DevOps Engineer", "Viết pipeline CI/CD, đóng gói API và theo dõi lỗi triển khai ở môi trường thử nghiệm", "HYBRID", 14_000_000, ["Docker", "Linux", "Git", "CI/CD"]),
            new("Mobile Developer Flutter", "Phát triển luồng xem việc làm và thông báo trên Android và iOS", "REMOTE", 12_000_000, ["Flutter", "Dart", "REST API"]),
            new("Thực tập Backend Java", "Bổ sung các tính năng API đơn giản và viết kiểm thử dưới sự hướng dẫn của nhóm backend", "ONSITE", 4_000_000, ["Java", "Spring Boot", "SQL"], "INTERN")
        ],
        [
            new("Junior Data Engineer", "Chuẩn hóa dữ liệu từ nhiều nguồn và kiểm tra chất lượng của các bước xử lý định kỳ", "HYBRID", 14_000_000, ["Python", "SQL", "ETL"]),
            new("Chuyên viên báo cáo Power BI", "Xây bảng điều khiển doanh thu, đối chiếu số liệu và hướng dẫn các nhóm sử dụng báo cáo", "ONSITE", 11_000_000, ["Power BI", "Excel", "SQL"]),
            new("Thực tập QA Automation", "Tự động hóa các ca kiểm thử lặp lại và chuẩn bị dữ liệu kiểm thử cho mỗi bản phát hành", "HYBRID", 4_000_000, ["Playwright", "JavaScript", "Git"], "INTERN")
        ],
        [
            new("Chuyên viên SEO", "Rà cấu trúc website, nghiên cứu từ khóa và đo hiệu quả tìm kiếm tự nhiên theo từng nhóm nội dung", "HYBRID", 10_000_000, ["SEO", "Google Analytics", "Excel"]),
            new("Biên tập video ngắn", "Dựng video dọc cho nội dung tuyển dụng và chuẩn hóa phụ đề cho từng nền tảng", "REMOTE", 7_000_000, ["Adobe Premiere", "CapCut", "Biên tập video"], "CONTRACT"),
            new("Thực tập Digital Marketing", "Hỗ trợ lên lịch chiến dịch và tổng hợp kết quả quảng cáo theo mẫu của nhóm", "ONSITE", 4_000_000, ["Google Analytics", "Content Marketing", "Excel"], "INTERN")
        ],
        [
            new("Nhân viên quản lý tồn kho", "Kiểm kê định kỳ, đối chiếu chênh lệch và cập nhật trạng thái nhập xuất trên hệ thống", "ONSITE", 9_000_000, ["Excel", "Quản lý kho", "Logistics"]),
            new("Nhân viên vận hành sàn thương mại điện tử", "Theo dõi đơn hàng, cập nhật tồn kho và phối hợp xử lý các đơn giao chậm", "HYBRID", 10_000_000, ["Thương mại điện tử", "Excel", "Chăm sóc khách hàng"]),
            new("Cộng tác viên hỗ trợ đơn hàng", "Trả lời câu hỏi về đơn giao và ghi nhận tình trạng xử lý theo ca", "REMOTE", 4_000_000, ["CRM", "Chăm sóc khách hàng"], "PART_TIME")
        ],
        [
            new("Trợ giảng lớp lập trình", "Hỗ trợ học viên thực hành, chấm bài theo tiêu chí có sẵn và tổng hợp câu hỏi sau mỗi buổi", "ONSITE", 5_000_000, ["Python", "Giảng dạy", "Giao tiếp"], "PART_TIME"),
            new("Chuyên viên tư vấn khóa học", "Tư vấn lộ trình theo nhu cầu học viên và theo dõi quá trình đăng ký lớp", "HYBRID", 10_000_000, ["Tư vấn", "CRM", "Giao tiếp"]),
            new("Biên tập nội dung học trực tuyến", "Biên tập kịch bản bài giảng, rà câu hỏi và kiểm tra tài liệu trên hệ thống học tập", "REMOTE", 9_000_000, ["E-learning", "PowerPoint", "Biên soạn nội dung"], "CONTRACT")
        ]
    ];
}
