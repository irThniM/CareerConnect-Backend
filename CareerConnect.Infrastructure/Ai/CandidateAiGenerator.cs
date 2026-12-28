using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CareerConnect.Infrastructure.Ai;

public interface ICandidateAiGenerator
{
    string Model { get; }
    Task<AiReview> GenerateAsync(string jobTitle, AiEvidence[] sources, string language, CancellationToken ct);
}

/// <summary>Creates a reproducible CV review from explicit job requirements and stored evidence.</summary>
public sealed class CandidateAiGenerator : ICandidateAiGenerator
{
    public string Model => "careerconnect-evidence-rules-v6";

    public Task<AiReview> GenerateAsync(string jobTitle, AiEvidence[] sources, string language, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var english = language == "English";
        // Split for review only, preserving original citations and billing inputs.
        static IEnumerable<AiEvidence> Split(AiEvidence item) =>
            Regex.Split(item.Text, @"(?<=[.!?])\s+(?=[\p{Lu}\d])").Select(text => item with { Text = text });
        static bool Supports(AiEvidence item)
        {
            if (item.Section is "Dự án" or "Kinh nghiệm" or "Chứng chỉ") return true;
            if (item.Section is not ("Nội dung trích từ CV" or "Tóm tắt hồ sơ")) return false;
            var text = Normalize(item.Text);
            return !Regex.IsMatch(text, @"^(ky nang|skills?|muc tieu|yeu cau|mong muon)\b") &&
                Regex.IsMatch(text, @"\b(xay dung|trien khai|tich hop|ket noi|phat trien|lap trinh|kiem thu|bao tri|built|implemented|developed|integrated|tested)\b");
        }
        var requirements = sources.Where(item => item.Source == "job" && item.Section is "Yêu cầu" or "Kỹ năng yêu cầu").ToArray();
        var required = SkillMatcher.Skills(requirements);
        var described = requirements.Where(item => item.Section == "Yêu cầu").SelectMany(Split).ToArray();
        var links = sources.Where(SkillMatcher.IsCvEvidence).SelectMany(Split)
            .SelectMany(item => SkillMatcher.Names(item).Select(name => new SkillSource(name, item.Id, Supports(item))))
            .Where(link => required.Contains(link.Name, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(link => link.Supported)
            .DistinctBy(link => link.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var cv = links.Where(link => link.Supported)
            .ToDictionary(link => link.Name, link => link.SourceId, StringComparer.OrdinalIgnoreCase);
        var comparison = SkillMatcher.Compare(required, cv.Keys);
        var describedSkills = SkillMatcher.Skills(described).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var findings = new List<AiFinding>();
        var tags = requirements.Where(item => item.Section == "Kỹ năng yêu cầu")
            .DistinctBy(item => SkillMatcher.Label(item.Text), StringComparer.OrdinalIgnoreCase)
            .Where(item => !describedSkills.Contains(SkillMatcher.Label(item.Text)));
        foreach (var source in tags.Concat(described))
        {
            ct.ThrowIfCancellationRequested();
            var skills = SkillMatcher.Names(source);
            var recorded = skills.Where(cv.ContainsKey).ToArray();
            var missing = skills.Where(skill => !cv.ContainsKey(skill)).ToList();
            var text = Normalize(source.Text).TrimEnd('.', '!');
            // Only remove linking words. Keep qualifications, durations and other constraints.
            var technicalList = Regex.Replace(text, @"\b(phat trien|tich hop|lap trinh|bang|develop using|integrate|using)\b", " ");
            var simple = source.Section == "Kỹ năng yêu cầu" || SkillMatcher.IsSkillList(technicalList);
            var alternative = skills.Length == 2 && simple && Regex.IsMatch(text, @"\b(hoac|or)\b") &&
                !Regex.IsMatch(text, @"\b(va|and)\b");
            if (alternative && recorded.Length > 0) missing.Clear();
            if (Regex.Match(source.Text, @"\b\d+\+?\s*(năm|tháng|nam|thang|years?|months?)\b", RegexOptions.IgnoreCase) is { Success: true } duration)
            {
                var value = duration.Value;
                missing.Add(english ? $"Document the required duration of {value}" : $"Dẫn chứng về thời gian kinh nghiệm {value}");
            }
            if (text.Contains("thiet ke co so du lieu") || text.Contains("database design"))
                missing.Add(english ? "A database design project" : "Dự án hoặc kinh nghiệm thiết kế cơ sở dữ liệu");
            if (text.Contains("doc hieu") && text.Contains("tieng anh"))
                missing.Add(english ? "Reading technical documentation in English" : "Khả năng đọc hiểu tài liệu kỹ thuật tiếng Anh");
            if (text.Contains("co so du lieu quan he tuong duong") && !cv.ContainsKey("PostgreSQL"))
            {
                missing.Remove("PostgreSQL");
                missing.Add(english ? "Check equivalent relational database experience" : "Đối chiếu kinh nghiệm với hệ quản trị quan hệ tương đương PostgreSQL");
            }
            if (text.Contains("sinh vien"))
                missing.Add(english ? "Confirm student status and field of study." : "Đối chiếu tình trạng sinh viên và ngành học với mục Học vấn.");
            if (text.Contains("du an") && skills.Length > 0 &&
                !sources.Any(item => item.Source == "cv" && item.Section == "Dự án" &&
                    skills.All(name => SkillMatcher.Names(item).Contains(name, StringComparer.OrdinalIgnoreCase))))
                missing.Add(english ? "Check which project used these skills together." : "Kiểm tra dự án nào đã sử dụng các kỹ năng này cùng nhau.");
            if (skills.Length == 0) missing.Add(source.Text);
            else if (!simple && missing.Count == 0)
                missing.Add(english ? "Check the scope of work beyond the listed skills." : "Đối chiếu phạm vi công việc ngoài các kỹ năng đã ghi nhận.");

            var status = skills.Length == 0 ? "needs_review" : recorded.Length == 0 ? "not_recorded"
                : simple && missing.Count == 0 ? "matched" : "partial";
            var comment = status == "needs_review"
                ? english ? "Check this condition manually against your CV." : "Cần đối chiếu trực tiếp điều kiện này với CV."
                : "";
            findings.Add(new(status, source.Text, comment,
                [source.Id, .. recorded.Select(skill => cv[skill]).Distinct()],
                Recorded: recorded, ToReview: missing.ToArray()));
        }
        if (requirements.Length == 0) throw new InvalidDataException("A CV review requires job requirements.");
        findings.AddRange(CandidateAiContext.Compare(sources, english));

        var matched = findings.Count(finding => finding.Kind == "requirement" && finding.Status == "matched");
        var partial = findings.Count(finding => finding.Kind == "requirement" && finding.Status == "partial");
        var summary = english ? $"CV and profile review for {jobTitle}." : $"Đối chiếu CV và hồ sơ với vị trí {jobTitle}.";
        var suggestions = matched + partial == 0
            ? new[] { english ? "Add relevant projects or skills you can substantiate." : "Bổ sung dự án hoặc kỹ năng liên quan mà bạn có thể minh chứng." }
            : new[] { english ? "Link the recorded skills to specific project outcomes in your CV."
                : "Gắn các kỹ năng đã ghi nhận với kết quả cụ thể trong mục dự án của CV." };
        var citations = findings.SelectMany(finding => finding.EvidenceIds).ToHashSet(StringComparer.Ordinal);
        citations.UnionWith(links.Select(link => link.SourceId));
        return Task.FromResult(new AiReview(summary, findings.ToArray(), suggestions,
            sources.Where(source => citations.Contains(source.Id)).ToArray(), comparison, links));
    }

    internal static string Normalize(string value)
    {
        var normalized = value.Trim().ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD);
        return string.Concat(normalized.Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark));
    }
}
