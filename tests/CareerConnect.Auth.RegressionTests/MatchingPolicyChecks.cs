using System.Text.Json;
using CareerConnect.Infrastructure.Ai;

internal static partial class DefenseDemoChecks
{
    private static async Task CheckMatchingPolicyAsync()
    {
        const string requirements = "C# và ASP.NET Core\nREST API, EF Core\nGit và PostgreSQL";
        const string projects = """{"projects":[{"title":"Xây dựng ứng dụng C#"},{"description":"Kết nối RESTful API."}]}""";
        Check(SkillMatcher.Requirements(["Docker", "C#", "SQL Server"], "C#, SQL Server, Docker").Length == 3
            && SkillMatcher.Requirements(["R"], null).SequenceEqual(["R"])
            && SkillMatcher.Requirements([], "Không yêu cầu Docker").Length == 0,
            "Catalog skills survive duplicate lists and single-character names. Negated skills stay out.");
        var candidate = SkillMatcher.Profile([], null, projects, "GitHub, ASP.NET, PostgreSQLish");
        var backend = SkillMatcher.Compare(SkillMatcher.Requirements(["C#", "REST API"], requirements), candidate);
        var explanation = backend.Explain(91);
        Check(backend.Matched.SequenceEqual(["C#", "REST API"]) && backend.Count == 6
            && explanation.SkillScore == 33 && explanation.SemanticScore == 91,
            "The backend listing records 2/6 distinct skills despite 91% text similarity. Tags and aliases count once.");
        var qa = SkillMatcher.Compare(SkillMatcher.Requirements([], "Kiểm thử phần mềm, Postman, Selenium, Playwright"), candidate);
        Check(qa.IsRelatedOnly(80, 27) && qa.Include(80, 27) && qa.Matched.Length == 0 &&
            SkillMatcher.Compare(["Postman", "Giao tiếp"], ["Giao tiếp"]).IsRelatedOnly(80, 27),
            "High cosine or communication alone cannot give a programming CV a supported QA recommendation.");
        var mobile = SkillMatcher.Compare(SkillMatcher.Requirements([], "Flutter, Dart, REST API"),
            SkillMatcher.Profile([], null, """{"extractedSkills":[{"name":"Dart"}]}""", null).Concat(["Flutter", "REST API"]));
        Check(!mobile.IsRelatedOnly(null, 27) && mobile.Coverage > backend.Coverage && mobile.Include(null, 27)
            && SkillMatcher.Similarity(0.7339) == 27 && !qa.Include(26, 27),
            "Direct mobile evidence survives a missing vector. Both directions use the same rounded cutoff.");
        var negative = SkillMatcher.Profile([], "Chưa có kinh nghiệm với Docker. Biết JavaScript.", null,
            "No experience with Python. C++ and Postgres. contact: java@example.com");
        Check(negative.ToHashSet().SetEquals(["JavaScript", "C++", "PostgreSQL"]),
            "Negations, emails, and longer words are not evidence. Technical punctuation is preserved.");
        Check(CandidateAiContext.SameArea("Quận 1, TP.HCM, Việt Nam", "Hồ Chí Minh") &&
            !CandidateAiContext.SameArea(null, null), "Only known, normalized locations compare equal.");

        var review = await new CandidateAiGenerator().GenerateAsync("Backend", [
            new("JOB1", "job", "Yêu cầu", "C# và ASP.NET Core"),
            new("JOB2", "job", "Yêu cầu", "REST API, EF Core"),
            new("JOB3", "job", "Yêu cầu", "Git và PostgreSQL"),
            new("CV1", "cv", "Dự án", "Xây dựng ứng dụng C#"),
            new("CV2", "cv", "Dự án", "Kết nối RESTful API.")
        ], "Vietnamese", default);
        Check(review.Skills!.Matched.SequenceEqual(backend.Matched) && review.Skills.Missing.SequenceEqual(backend.Missing)
            && review.Findings.Select(row => row.Status).SequenceEqual(["partial", "partial", "not_recorded"]),
            "The listing and analysis use identical skill sets. Composite requirements remain partial.");
        var simple = await new CandidateAiGenerator().GenerateAsync("QA", [
            new("JOB1", "job", "Yêu cầu", "Selenium hoặc Playwright"),
            new("JOB2", "job", "Yêu cầu", "Có thể làm việc ca tối"),
            new("JOB3", "job", "Yêu cầu", "Biết sử dụng Git."),
            new("CV1", "cv", "Dự án", "Playwright, Git")
        ], "Vietnamese", default);
        Check(simple.Findings.Select(row => row.Status).SequenceEqual(["matched", "needs_review", "matched"])
            && simple.Findings[0].ToReview!.Length == 0,
            "An accepted alternative is sufficient. Unrecognized conditions require human review.");
        var mobileReview = await new CandidateAiGenerator().GenerateAsync("Mobile", [
            new("JOB1", "job", "Yêu cầu", "Có dự án Flutter/Dart. Android, Java, XML và REST API. Có thể trình bày sản phẩm."),
            new("CV1", "cv", "Kỹ năng hồ sơ", "Flutter, Dart, Android, Java, XML, REST API"),
            new("CV2", "cv", "Dự án", "Phát triển ứng dụng Flutter."),
            new("CV3", "cv", "Nội dung trích từ CV", "Kết nối REST API. Kỹ năng: Java, XML.")
        ], "Vietnamese", default);
        Check(mobileReview.Skills!.Count == 6 && mobileReview.Skills.Matched.SequenceEqual(["Flutter", "REST API"])
            && mobileReview.SkillSources!.Count(x => !x.Supported) == 4
            && mobileReview.Findings.Length == 3 && mobileReview.Findings[2].Status == "needs_review"
            && mobileReview.SkillSources!.All(x => mobileReview.Sources.Any(src => src.Id == x.SourceId)),
            "Mobile review separates listed skills from evidence and splits requirements in a paragraph.");
        var mobileFull = await new CandidateAiGenerator().GenerateAsync("Mobile", [
            new("JOB1", "job", "Yêu cầu", "Sinh viên ngành Công nghệ thông tin, có dự án ứng dụng di động Flutter/Dart. Biết phát triển Android bằng Java/XML và tích hợp REST API. Có thể trình bày mã nguồn hoặc sản phẩm đã thực hiện."),
            new("CV11", "cv", "Kinh nghiệm", "Java/XML"),
            new("CV15", "cv", "Dự án", "Flutter/Dart"),
            new("CV16", "cv", "Dự án", "Kết nối REST API"),
            new("CV47", "cv", "Kinh nghiệm", "Android")
        ], "Vietnamese", default);
        Check(mobileFull.Skills!.Matched.Length == 6 &&
            mobileFull.Findings.Select(x => x.Status).SequenceEqual(["partial", "matched", "needs_review"]) &&
            mobileFull.Findings[0].ToReview!.Single().Contains("ngành học") &&
            mobileFull.Findings[1].Recorded!.Length == 4 && mobileFull.Findings[1].ToReview!.Length == 0,
            "Six technical skills in three requirements do not prove student status or a live presentation.");
        CheckLabeledPairs();
    }

    private static void CheckLabeledPairs()
    {
        var fixtures = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../tools/RecruitmentRanking"));
        using var sample = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtures, "demo-judgments-expanded.json")));
        using var original = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtures, "demo-judgments.json")));
        static string[] Names(JsonElement row) => row.GetProperty("skills").EnumerateArray().Select(v => v.GetString()!).ToArray();
        var encoder = LocalTextEmbedding.Instance;
        float[] Encode(JsonElement row)
        {
            var title = row.GetProperty("title").GetString();
            var body = row.TryGetProperty("summary", out var summary) ? summary : row.GetProperty("evidence");
            return encoder.Encode($"{title} {title} {string.Join(", ", Names(row))} {body.GetString()}");
        }
        var test = sample.RootElement.GetProperty("testJobIds").EnumerateArray().Select(v => v.GetString())
            .Except(original.RootElement.GetProperty("jobs").EnumerateArray().Select(v => v.GetProperty("id").GetString())).ToHashSet();
        var profiles = sample.RootElement.GetProperty("profiles").EnumerateArray().ToDictionary(p => p.GetProperty("id").GetString()!,
            p => (Vector: Encode(p), Skills: SkillMatcher.Profile(Names(p), p.GetProperty("evidence").GetString(), null, null)));
        var outcomes = new List<(bool Relevant, bool Cosine, bool Primary, bool Related)>();
        foreach (var job in sample.RootElement.GetProperty("jobs").EnumerateArray().Where(j => test.Contains(j.GetProperty("id").GetString())))
        {
            var vector = Encode(job);
            var required = SkillMatcher.Requirements(Names(job), null);
            foreach (var pair in job.GetProperty("judgments").EnumerateObject())
            {
                var profile = profiles[pair.Name];
                var similarity = SkillMatcher.Similarity(1 - vector.Zip(profile.Vector, (a, b) => (double)a * b).Sum());
                var skills = SkillMatcher.Compare(required, profile.Skills);
                var passes = similarity >= encoder.MinimumSimilarity;
                var related = skills.IsRelatedOnly(similarity, encoder.MinimumSimilarity);
                outcomes.Add((pair.Value.GetInt32() > 0, passes, !related, related && skills.Include(similarity, encoder.MinimumSimilarity)));
            }
        }
        foreach (var group in new[] { "cosine", "primary", "related" })
        {
            var rows = outcomes.Where(row => group == "primary" ? row.Primary : group == "related" ? row.Related : row.Cosine).ToArray();
            Console.WriteLine($"{group} / {outcomes.Count}: {rows.Count(row => row.Relevant)} relevant, {rows.Count(row => !row.Relevant)} irrelevant");
        }
        Check(outcomes.Count == 100 && outcomes.Count(row => row.Primary && row.Relevant) >= 34 &&
            outcomes.All(row => !row.Relevant || row.Primary || row.Related) && outcomes.Count(row => row.Primary && !row.Relevant) < outcomes.Count(row => row.Cosine && !row.Relevant)
            && outcomes.All(row => !row.Cosine || row.Primary || row.Related),
            "Skill-backed results reduce irrelevant hits on the labeled fixture while keeping cosine hits discoverable.");
    }
}
