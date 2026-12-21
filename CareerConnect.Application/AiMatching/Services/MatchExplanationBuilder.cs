using CareerConnect.Application.AiMatching.Responses;

namespace CareerConnect.Application.AiMatching.Services;

public sealed record MatchSkillEvidence(long SkillId, string Name);

/// <summary>Explains facts already present in the job and current candidate profile, without changing rank.</summary>
public static class MatchExplanationBuilder
{
    private const int MaximumVisibleSkillsPerGroup = 20;

    public static MatchExplanationDto? Build(int? semanticPercentage,
        IEnumerable<MatchSkillEvidence> requiredSkills, IEnumerable<long> candidateSkillIds,
        bool? sameArea = null, bool remote = false)
    {
        ArgumentNullException.ThrowIfNull(requiredSkills);
        ArgumentNullException.ThrowIfNull(candidateSkillIds);

        var required = requiredSkills
            .Where(skill => skill is { SkillId: > 0 } && !string.IsNullOrWhiteSpace(skill.Name))
            .DistinctBy(skill => skill.SkillId)
            .OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(skill => skill.SkillId)
            .ToArray();
        // A recommendation can have semantic similarity without a defensible skill or location reason.
        if (required.Length == 0 && sameArea != true && !remote) return null;

        var known = candidateSkillIds.Where(id => id > 0).ToHashSet();
        var repeatedNames = required.GroupBy(skill => skill.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Different catalog IDs with the same public label cannot be explained clearly to a user.
        // Omit those labels and leave the skill score unknown until the catalog is fixed.
        var unambiguous = required.Where(skill => !repeatedNames.Contains(skill.Name.Trim())).ToArray();
        var matched = unambiguous.Where(skill => known.Contains(skill.SkillId)).Select(skill => skill.Name.Trim()).ToArray();
        var missing = unambiguous.Where(skill => !known.Contains(skill.SkillId)).Select(skill => skill.Name.Trim()).ToArray();
        var hasCompleteSkillCounts = required.Length > 0 && repeatedNames.Count == 0;
        var facts = new List<string>();
        if (unambiguous.Length > 0)
            facts.Add($"Danh sách kỹ năng hồ sơ hiện tại ghi nhận {matched.Length}/{unambiguous.Length} kỹ năng yêu cầu có tên rõ ràng.");
        if (repeatedNames.Count > 0)
            facts.Add("Một số kỹ năng yêu cầu trùng tên trong danh mục nên chưa thể tính điểm kỹ năng đầy đủ; cần quản trị viên rà soát danh mục.");
        if (sameArea == true)
            facts.Add("Khu vực trong hồ sơ trùng với địa điểm đăng tin.");
        if (remote)
            facts.Add("Tin cho phép làm việc từ xa.");
        if (semanticPercentage.HasValue)
            facts.Add($"Độ tương đồng nội dung là {Math.Clamp(semanticPercentage.Value, 0, 100)}%; đây không phải xác suất được tuyển.");
        if (matched.Length > MaximumVisibleSkillsPerGroup || missing.Length > MaximumVisibleSkillsPerGroup)
            facts.Add("Danh sách kỹ năng hiển thị một phần; tỷ lệ được tính trên toàn bộ kỹ năng yêu cầu.");

        return new MatchExplanationDto
        {
            // No weighted total or unmeasured education/experience/location/work-mode scores are invented.
            SemanticScore = semanticPercentage.HasValue ? Math.Clamp(semanticPercentage.Value, 0, 100) : null,
            SkillScore = hasCompleteSkillCounts ? Math.Round(100m * matched.Length / required.Length, 0) : null,
            MatchedSkillCount = hasCompleteSkillCounts ? matched.Length : null,
            RequiredSkillCount = hasCompleteSkillCounts ? required.Length : null,
            MatchedSkills = matched.Take(MaximumVisibleSkillsPerGroup).ToArray(),
            MissingSkills = missing.Take(MaximumVisibleSkillsPerGroup).ToArray(),
            Explanation = string.Join(" ", facts)
        };
    }
}
