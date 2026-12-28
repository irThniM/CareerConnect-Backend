using System.Diagnostics;
using System.Text.Json;
using CareerConnect.Infrastructure.Ai;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

internal static class ResumeLocalSmoke
{
    // Explicitly invoked manual smoke test. Never runs in the offline regression suite.
    public static async Task RunAsync(string sourcePath, string? outputDirectory)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(new ApplicationResumeSnapshotChecks.OfflineConnection(), options => options.UseVector())
            .AddInterceptors(new ResumeParserChecks.SkillCatalog()).Options);
        var service = new ResumeProcessingService(db);
        await using var input = File.OpenRead(sourcePath);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var watch = Stopwatch.StartNew();
        var result = await service.ProcessAsync(input, Path.GetExtension(sourcePath), cancellation.Token);
        watch.Stop();

        if (outputDirectory is null)
        {
            // Exercise the importer and the production matcher without exporting a CV or personal details.
            var skills = SkillMatcher.Profile(result.Skills.Select(item => item.Name), result.SuggestedSummary,
                JsonSerializer.Serialize(new { result.Projects, result.WorkExperiences, result.Education,
                    result.Certifications }), result.ExtractedText);
            Console.WriteLine($"Recognized skills: {string.Join(", ", skills)}");
            return;
        }
        Directory.CreateDirectory(outputDirectory);
        // Recognized document text only; never model reasoning or image bytes.
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "cv-recognized-text.txt"), result.ExtractedText,
            cancellation.Token);

        var report = new
        {
            Source = Path.GetFileName(sourcePath),
            ElapsedSeconds = Math.Round(watch.Elapsed.TotalSeconds, 2),
            result.ExtractionMethod,
            result.SuggestedFullName,
            result.SuggestedPhoneNumber,
            result.SuggestedLocation,
            result.SuggestedProfessionalTitle,
            result.SuggestedPortfolioUrl,
            result.SuggestedSummary,
            result.Skills,
            result.WorkExperiences,
            result.Projects,
            result.Education,
            result.Warnings,
            PortraitBytes = result.PortraitImageBytes?.Length ?? 0,
            result.PortraitContentType
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "cv-result.json"), json, cancellation.Token);
        if (result.PortraitImageBytes is { Length: > 0 })
            await File.WriteAllBytesAsync(Path.Combine(outputDirectory, "cv-portrait.png"), result.PortraitImageBytes,
                cancellation.Token);
        Console.WriteLine(json);
    }

}
