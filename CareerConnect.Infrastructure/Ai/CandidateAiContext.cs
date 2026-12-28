using System.Text.RegularExpressions;

namespace CareerConnect.Infrastructure.Ai;

public static class CandidateAiContext
{
    public static bool SameArea(string? address, string? location) =>
        Region(address) is { } home && Region(location) is { } job && AreaKey(home) == AreaKey(job);

    internal static string? Region(string? address, bool legacy = false)
    {
        var area = address?.Split([',', ';', '|'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(part => legacy || CandidateAiGenerator.Normalize(part) is not ("viet nam" or "vietnam"));
        if (area is null) return null;
        return AreaKey(area) switch
        {
            "ho chi minh" or "hcm" or "hcmc" or "sai gon" => "TP. Hồ Chí Minh",
            "ha noi" or "hn" => "Hà Nội",
            "binh duong" or "tinh binh duong" when !legacy => "Bình Dương",
            "hai duong" or "tinh hai duong" when !legacy => "Hải Dương",
            _ when area.Length <= 45 && !area.Any(char.IsDigit) &&
                !Regex.IsMatch(CandidateAiGenerator.Normalize(area), @"\b(duong|hem|ngo|phuong|quan|street)\b") => area,
            _ => null
        };
    }

    internal static IEnumerable<AiFinding> Compare(AiEvidence[] sources, bool english)
    {
        var workMode = sources.FirstOrDefault(item => item.Source == "job" && item.Section == "Hình thức làm việc");
        foreach (var job in sources.Where(item => item.Source == "job" && item.Section is
            "Vị trí công việc" or "Khu vực" or "Hình thức làm việc" or "Loại hình việc làm" or "Kinh nghiệm yêu cầu" or "Trình độ yêu cầu"))
        {
            var candidate = sources.FirstOrDefault(item => item.Source == "cv" && item.Section == job.Section);
            var requirement = Label(job.Section, english);
            var citations = candidate is null ? new[] { job.Id } : new[] { job.Id, candidate.Id };
            var expected = DisplayValue(job.Text, english);
            var expectedLine = english ? $"Job: {expected}." : $"Tin tuyển dụng ghi {expected}.";
            if (job.Section == "Khu vực" && workMode?.Text == "REMOTE")
            {
                yield return new("needs_review", requirement, expectedLine, [.. citations, workMode.Id], "context",
                    [english ? "The job is remote." : "Tin cho phép làm từ xa."],
                    [english ? "Check any location or time-zone restrictions." : "Kiểm tra giới hạn khu vực hoặc múi giờ nếu có."]);
                continue;
            }

            if (candidate is not null)
            {
                var isArea = job.Section == "Khu vực";
                var same = isArea ? AreaKey(job.Text) == AreaKey(candidate.Text) :
                    CandidateAiGenerator.Normalize(job.Text) == CandidateAiGenerator.Normalize(candidate.Text);
                var related = !isArea && !same && IsDeveloperRole(job.Text) && IsDeveloperRole(candidate.Text);
                string[] recorded = same
                    ? [english ? $"Both list {candidate.Text}." : $"Hồ sơ và tin đều ghi {candidate.Text}."]
                    : [english ? $"Your profile lists {candidate.Text}." : $"Hồ sơ ghi {candidate.Text}."];
                string[] toReview = same ? [] : isArea
                    ? [english ? "Check whether travel or relocation is practical." : "Xem lại khả năng di chuyển hoặc làm việc tại khu vực của tin."]
                    : [english ? "Compare the specialization and level for this role." : "Đối chiếu thêm chuyên môn và cấp bậc của vị trí này."];
                var comment = related
                    ? english ? $"Both titles are in software development. {expectedLine}" : $"Hai chức danh cùng thuộc nhóm lập trình. {expectedLine}"
                    : expectedLine;
                yield return new(same ? "matched" : related ? "partial" : "needs_review",
                    requirement, comment, citations, "context", recorded, toReview);
                continue;
            }

            var followUp = job.Section switch
            {
                "Vị trí công việc" => english ? "Add your current or desired role to your profile." : "Bổ sung chức danh hiện tại hoặc vị trí mong muốn vào hồ sơ.",
                "Khu vực" => english ? "Add your city or province to your profile." : "Bổ sung tỉnh hoặc thành phố vào hồ sơ.",
                "Kinh nghiệm yêu cầu" => english ? "Check the required experience against dated roles or projects in your CV." : "Đối chiếu thời gian và lĩnh vực yêu cầu với các công việc hoặc dự án có ghi mốc thời gian trên CV.",
                "Trình độ yêu cầu" => english ? "Check your degree and field against the listing." : "Đối chiếu bằng cấp và chuyên ngành trong CV với yêu cầu của tin.",
                _ => english ? "Check whether this arrangement suits your preferences." : "Xem hình thức này có phù hợp với thời gian và nhu cầu làm việc của bạn không."
            };
            var relatedSection = job.Section switch
            {
                "Kinh nghiệm yêu cầu" => "Kinh nghiệm",
                "Trình độ yêu cầu" => "Học vấn",
                _ => null
            };
            var references = relatedSection is null ? [] : sources
                .Where(item => item.Source == "cv" && item.Section == relatedSection).Take(2).ToArray();
            yield return new("needs_review", requirement, expectedLine, [.. citations, .. references.Select(item => item.Id)],
                "context", references.Select(item => item.Text).ToArray(), [followUp]);
        }
    }

    private static bool IsDeveloperRole(string title) =>
        Regex.IsMatch(CandidateAiGenerator.Normalize(title), @"\b(lap trinh|developer|programmer|software engineer)\b");

    private static string AreaKey(string area)
    {
        var normalized = CandidateAiGenerator.Normalize(area);
        return Regex.Replace(normalized, @"^(tp\.?\s*|thanh pho\s+|tinh\s+)", "").Trim();
    }

    private static string Label(string section, bool english) => !english ? section : section switch
    {
        "Vị trí công việc" => "Job role",
        "Khu vực" => "Location",
        "Hình thức làm việc" => "Work arrangement",
        "Loại hình việc làm" => "Employment type",
        "Kinh nghiệm yêu cầu" => "Experience requirement",
        _ => "Education requirement"
    };

    private static string DisplayValue(string value, bool english) => value switch
    {
        "REMOTE" => english ? "remote work" : "làm việc từ xa",
        "ONSITE" => english ? "on-site work" : "làm việc tại nơi tuyển dụng",
        "HYBRID" => english ? "hybrid work" : "làm việc kết hợp",
        "FULL_TIME" => english ? "full-time work" : "việc làm toàn thời gian",
        "PART_TIME" => english ? "part-time work" : "việc làm bán thời gian",
        "INTERNSHIP" => english ? "internship" : "thực tập",
        "CONTRACT" => english ? "contract work" : "làm việc theo hợp đồng",
        _ => value
    };
}
