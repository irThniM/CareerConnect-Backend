using CareerConnect.Api.Controllers;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Infrastructure.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using System.Security.Claims;
using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Text.RegularExpressions;
using CareerConnect.Application.Candidates.Models;
using CareerConnect.Domain.Entities;
using CareerConnect.Infrastructure.Ai;
using System.Text.Json;
using System.Reflection;

internal static class AvatarChecks
{
    public static async Task RunAsync()
    {
        using var source = new SKBitmap(900, 600);
        using (var canvas = new SKCanvas(source)) canvas.Clear(SKColors.CornflowerBlue);
        using var png = source.Encode(SKEncodedImageFormat.Png, 100);
        var normalized = AvatarImageNormalizer.Normalize(png.ToArray());
        using var decoded = SKBitmap.Decode(normalized);
        Check(decoded.Width == 512 && decoded.Height == 512 && normalized.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            "Avatar input is decoded and normalized into bounded square PNG rather than retaining original metadata/content.");
        Reject(System.Text.Encoding.UTF8.GetBytes("<svg><script>alert(1)</script></svg>"), "SVG disguised as an avatar is rejected before storage.");
        Reject(new byte[] { 0xff, 0xd8, 0xff, 0x00 }, "Truncated JPEG data is rejected.");
        Reject(new byte[AvatarImageNormalizer.MaxBytes + 1], "Avatar larger than 5 MB is rejected before decoding.");
        using var tiny = new SKBitmap(31, 100);
        using var tinyPng = tiny.Encode(SKEncodedImageFormat.Png, 100);
        Reject(tinyPng.ToArray(), "An avatar smaller than the minimum dimension is rejected.");
        using var wide = new SKBitmap(8193, 32);
        using var widePng = wide.Encode(SKEncodedImageFormat.Png, 100);
        Reject(widePng.ToArray(), "Unbounded image dimensions are rejected before bitmap decoding.");

        const string imageId = "abcdef0123456789abcdef0123456789";
        const string url = "https://res.cloudinary.com/test-cloud/image/upload/v123/candidate-avatars/12/" + imageId + ".png";
        Check(CloudinaryAvatarStorageService.GetOwnedPublicId("test-cloud", 12, url) == "candidate-avatars/12/" + imageId,
            "Avatar cleanup extracts only the immutable public ID in the profile-owned namespace.");
        foreach (var foreign in new[]
        {
            url.Replace("test-cloud", "other-cloud"), url.Replace("/12/", "/13/"), url.Replace("/image/", "/raw/"),
            url.Replace("https:", "http:"), url.Replace("res.cloudinary.com", "res.cloudinary.com.attacker.test"),
            url + "?other=image", url.Replace("/v123/", "/w_10/v123/"), url.Replace(imageId, "../asset"),
            "https://attacker.test/any.png"
        }) Check(CloudinaryAvatarStorageService.GetOwnedPublicId("test-cloud", 12, foreign) is null,
            "Avatar cleanup refuses a foreign, transformed or malformed asset URL.");

        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Database=unused;Username=unused;Password=unused", provider => provider.UseVector()).Options;
        await using var context = new AppDbContext(options);
        var storage = new ForbiddenStorage();
        foreach (var role in new[] { "Employer", "Admin", "" })
        {
            var controller = Controller(context, storage, role, Guid.NewGuid().ToString());
            Check(await controller.Upload(null, CancellationToken.None) is ObjectResult { StatusCode: 403 }
                && await controller.Delete(CancellationToken.None) is ObjectResult { StatusCode: 403 },
                "Non-candidate identity cannot upload/delete an avatar or reach storage/database.");
        }
        var invalidIdentity = Controller(context, storage, "Candidate", Guid.Empty.ToString());
        Check(await invalidIdentity.Upload(null, CancellationToken.None) is UnauthorizedObjectResult,
            "Empty candidate identity cannot reach avatar storage/database.");
        var validIdentity = Controller(context, storage, "Candidate", Guid.NewGuid().ToString());
        using var invalidFile = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<svg>not an image</svg>"));
        Check(await validIdentity.Upload(new FormFile(invalidFile, 0, invalidFile.Length, "file", "photo.png"), CancellationToken.None) is BadRequestObjectResult,
            "A spoofed filename cannot bypass avatar signature/decode validation.");

        await RunWriteChecksAsync(png.ToArray());
        await RunImportMergeChecksAsync();
    }

    private static async Task RunImportMergeChecksAsync()
    {
        foreach (var (reprocess, replace) in new[] { (false, false), (true, false), (false, true) })
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql("Host=offline.invalid;Database=unused;Username=unused;Password=unused", provider => provider.UseVector())
                .AddInterceptors(new EmptySkills(), new SuppressConnections()).Options);
            var previous = new CandidateResumeStructuredData
            {
                SuggestedFullName = "Nguyễn Văn Cũ", SuggestedSummary = "Tóm tắt từ CV cũ",
                SuggestedPhoneNumber = "0911111111", SuggestedLocation = "Địa chỉ từ CV cũ",
                SuggestedProfessionalTitle = "Chức danh từ CV cũ", SuggestedPortfolioUrl = "https://example.test/old",
                UserEditedSections = reprocess || replace,
                ImportedAvatarUrl = replace ? "https://example.test/existing-avatar.png" : null,
                WorkExperiences = new() { new() { Title = "Kinh nghiệm người dùng đã sửa" } }
            };
            var profile = new CandidateProfile
            {
                Id = 12, UserId = Guid.NewGuid(), User = new User { Email = "login@example.test" },
                FullName = reprocess || replace ? "Trần Văn Đã Sửa" : "", Summary = reprocess || replace ? "Giới thiệu thủ công" : null,
                PhoneNumber = reprocess || replace ? "0922222222" : null, Address = reprocess || replace ? "Địa chỉ thủ công" : null,
                ProfessionalTitle = reprocess || replace ? "Chức danh thủ công" : null, PortfolioUrl = reprocess || replace ? "https://example.test/manual" : null,
                AvatarUrl = "https://example.test/existing-avatar.png"
            };
            var resume = new Resume { CandidateProfileId = profile.Id, StructuredData = reprocess || replace ? JsonSerializer.Serialize(previous, new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null };
            profile.Resume = resume;
            if (replace)
            {
                profile.Skills.Add(new CandidateSkill { Id = 18, CandidateProfileId = profile.Id, SkillId = 25, SourceType = "MANUAL" });
                profile.Skills.Add(new CandidateSkill { Id = 19, CandidateProfileId = profile.Id, SkillId = 26, SourceType = "CV" });
            }
            var result = new ResumeProcessingResult("Nội dung CV: vẽ phối cảnh. portfolio@example.test", "Qwen", new[] { new ResumeSkill("Invented global skill", "Unknown"), new ResumeSkill("Vẽ phối cảnh", "Thiết kế") },
                "Tóm tắt từ CV mới", "Nguyễn Văn Mới", "0933333333", "Địa chỉ từ CV mới",
                new[] { new ResumeSectionItem("Kinh nghiệm đọc từ CV", null, null, null) }, Array.Empty<ResumeSectionItem>(), Array.Empty<ResumeSectionItem>())
            { SuggestedProfessionalTitle = "Lập trình viên", SuggestedPortfolioUrl = "https://example.test/new" };
            if (replace)
                result = result with { SuggestedFullName = null, SuggestedPhoneNumber = null, SuggestedProfessionalTitle = null, SuggestedPortfolioUrl = null };
            var services = new ForbiddenImportServices();
            var controller = new CandidateProfileController(db, services, services, new ForbiddenStorage(), services, NullLogger<CandidateProfileController>.Instance);
            var apply = typeof(CandidateProfileController).GetMethod("ApplyResumeProcessingResultAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Missing actual import method.");
            await (Task)(apply.Invoke(controller, new object[] { profile, resume, result, reprocess || replace, CancellationToken.None })
                ?? throw new InvalidOperationException("Missing import task."));
            var stored = JsonSerializer.Deserialize<CandidateResumeStructuredData>(resume.StructuredData!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            if (reprocess)
                Check(profile.FullName == "Nguyễn Văn Mới" && profile.Summary == "Tóm tắt từ CV mới" && profile.PhoneNumber == "0933333333"
                    && profile.Address == "Địa chỉ từ CV mới" && profile.ProfessionalTitle == "Lập trình viên"
                    && profile.PortfolioUrl == "https://example.test/new" && profile.AvatarUrl is null
                    && stored.WorkExperiences.Single().Title == "Kinh nghiệm đọc từ CV" && !stored.UserEditedSections,
                    "CV reprocessing rebuilds edited fields and sections from the document and clears its previous portrait.");
            else if (replace)
                Check(profile.FullName == "" && profile.PhoneNumber is null && profile.ProfessionalTitle is null && profile.PortfolioUrl is null
                    && profile.Summary == "Tóm tắt từ CV mới" && profile.Address == "Địa chỉ từ CV mới"
                    && stored.WorkExperiences.Single().Title == "Kinh nghiệm đọc từ CV" && !stored.UserEditedSections
                    && stored.ImportedAvatarUrl is null && profile.AvatarUrl is null,
                    "Replacing a CV clears missing fields and its old portrait and applies only the new CV data.");
            else
                Check(profile.FullName == "Nguyễn Văn Mới" && profile.Summary == "Tóm tắt từ CV mới" && profile.PhoneNumber == "0933333333"
                    && profile.Address == "Địa chỉ từ CV mới" && profile.ProfessionalTitle == "Lập trình viên" && profile.PortfolioUrl == "https://example.test/new"
                    && stored.WorkExperiences.Single().Title == "Kinh nghiệm đọc từ CV",
                    "Actual first CV import fills valid blank profile fields and stores structured sections.");
            Check(stored.ExtractedSkills.Select(skill => skill.Name).SequenceEqual(new[] { "Vẽ phối cảnh" })
                && stored.ContactEmail == "portfolio@example.test", "CV draft keeps observed uncatalogued skills and separate contact email.");
            Check(profile.User.Email == "login@example.test" && (replace || reprocess || profile.AvatarUrl == "https://example.test/existing-avatar.png")
                && !db.ChangeTracker.Entries<Skill>().Any(item => item.State == EntityState.Added)
                && profile.Skills.Count == 0 && stored.Warnings.Any(),
                "Unknown model skills cannot create catalog entries, and import data cannot change login email or invent an avatar.");
        }
    }

    private sealed class EmptySkills : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("FROM skills", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected import query: " + command.CommandText);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(new DataTable().CreateDataReader()));
        }
    }

    private sealed class ForbiddenImportServices : IResumeStorageService, IResumeProcessingService, ITextEmbedding
    {
        public Task<StoredResumeAsset> UploadAsync(long candidateProfileId, string fileName, string extension, Stream content, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No real storage.");
        public Task<byte[]> DownloadAsync(string publicId, string fileName, string extension, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No real storage.");
        public Task DeleteAsync(string publicId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No real storage.");
        public Task<ResumeProcessingResult> ProcessAsync(Stream file, string extension, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No real model.");
        public Task<float[]> GetEmbeddingAsync(string text, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No real embedding.");
    }

    private static async Task RunWriteChecksAsync(byte[] validPng)
    {
        foreach (var header in new[] { "missing", "invalid", "stale" })
        {
            var fixture = new AvatarFixture();
            await using var db = fixture.Context();
            var controller = Controller(db, fixture, "Candidate", fixture.UserId.ToString());
            if (header != "missing") controller.Request.Headers["X-Profile-Updated-At"] = header == "invalid" ? "garbage" : fixture.UpdatedAt.AddSeconds(-1).ToString("O");
            using var image = new MemoryStream(validPng);
            var response = await controller.Upload(new FormFile(image, 0, image.Length, "file", "avatar.png"), CancellationToken.None);
            Check(response is ObjectResult result && result.StatusCode == (header == "stale" ? 409 : 400)
                && fixture.UploadCalls == 0 && fixture.Writes.Count == 0 && fixture.DeletedUrls.Count == 0,
                "Missing/invalid/stale profile version cannot upload an avatar or mutate profile data.");
        }

        foreach (var succeeds in new[] { false, true })
        {
            var fixture = new AvatarFixture { AffectedRows = succeeds ? 1 : 0 };
            await using var db = fixture.Context();
            var controller = Controller(db, fixture, "Candidate", fixture.UserId.ToString());
            controller.Request.Headers["X-Profile-Updated-At"] = fixture.UpdatedAt.ToString("O");
            using var image = new MemoryStream(validPng);
            var response = await controller.Upload(new FormFile(image, 0, image.Length, "file", "avatar.png"), CancellationToken.None);
            Check(response is ObjectResult result && result.StatusCode == (succeeds ? 200 : 409) && fixture.UploadCalls == 1
                && fixture.Writes.Count == 1 && fixture.Writes[0].Contains("\"UserId\"", StringComparison.Ordinal)
                && fixture.Writes[0].Contains("\"UpdatedAt\"", StringComparison.Ordinal) && fixture.Writes[0].Contains("\"AvatarUrl\"", StringComparison.Ordinal),
                "Actual avatar write uses owner/version/old-avatar guards and returns conflict on a lost claim.");
            Check(fixture.DeletedUrls.SequenceEqual(new[] { succeeds ? AvatarFixture.OldUrl : AvatarFixture.NewUrl })
                && fixture.Events.IndexOf("write") < fixture.Events.IndexOf("delete"),
                succeeds ? "Successful avatar swap cleans the previous image only after the guarded database write."
                    : "Conflicting avatar swap cleans only the newly uploaded image and preserves the old avatar.");
        }

        var failedStorage = new AvatarFixture { FailUpload = true };
        await using (var db = failedStorage.Context())
        {
            var controller = Controller(db, failedStorage, "Candidate", failedStorage.UserId.ToString());
            controller.Request.Headers["X-Profile-Updated-At"] = failedStorage.UpdatedAt.ToString("O");
            using var image = new MemoryStream(validPng);
            Check(await controller.Upload(new FormFile(image, 0, image.Length, "file", "avatar.png"), CancellationToken.None) is ObjectResult { StatusCode: 502 }
                && failedStorage.Writes.Count == 0 && failedStorage.DeletedUrls.Count == 0,
                "Storage failure cannot alter or delete the existing avatar.");
        }
    }

    private sealed class AvatarFixture : DbCommandInterceptor, IAvatarStorageService
    {
        public const string OldUrl = "https://res.cloudinary.com/test-cloud/image/upload/v1/candidate-avatars/12/11111111111111111111111111111111.png";
        public const string NewUrl = "https://res.cloudinary.com/test-cloud/image/upload/v2/candidate-avatars/12/22222222222222222222222222222222.png";
        public Guid UserId { get; } = Guid.NewGuid();
        public DateTime UpdatedAt { get; } = new(2026, 11, 8, 0, 0, 0, DateTimeKind.Utc);
        public string? CurrentAvatar { get; set; } = OldUrl;
        public int AffectedRows { get; init; } = 1;
        public bool FailUpload { get; init; }
        public int UploadCalls { get; private set; }
        public List<string> DeletedUrls { get; } = new();
        public List<string> Writes { get; } = new();
        public List<string> Events { get; } = new();
        public AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=offline.invalid;Database=unused;Username=unused;Password=unused", provider => provider.UseVector())
            .AddInterceptors(this, new SuppressConnections()).Options);

        public Task<StoredAvatarAsset> UploadAsync(long candidateProfileId, Stream image, CancellationToken cancellationToken = default)
        {
            if (candidateProfileId != 12) throw new InvalidOperationException("Unexpected owner.");
            UploadCalls++;
            Events.Add("upload");
            return FailUpload ? Task.FromException<StoredAvatarAsset>(new InvalidOperationException("offline-upload"))
                : Task.FromResult(new StoredAvatarAsset(NewUrl, "candidate-avatars/12/22222222222222222222222222222222"));
        }

        public Task DeleteOwnedAsync(long candidateProfileId, string? avatarUrl, CancellationToken cancellationToken = default)
        {
            if (candidateProfileId != 12 || avatarUrl is null) throw new InvalidOperationException("Unexpected cleanup.");
            Events.Add("delete");
            DeletedUrls.Add(avatarUrl);
            return Task.CompletedTask;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var table = new DataTable();
            if (command.CommandText.StartsWith("SELECT EXISTS", StringComparison.Ordinal))
            {
                var wanted = command.Parameters.Cast<DbParameter>().Select(item => item.Value).OfType<string>().Single();
                table.Columns.Add("exists", typeof(bool));
                table.Rows.Add(wanted == CurrentAvatar);
            }
            else if (command.CommandText.Contains("candidate_profiles", StringComparison.Ordinal))
            {
                var projection = command.CommandText[..command.CommandText.IndexOf("\nFROM", StringComparison.Ordinal)];
                var fields = Regex.Matches(projection, "[a-z][a-z0-9]*\\.\"(?<name>[^\"]+)\"").ToArray();
                var row = new object[fields.Length];
                for (var index = 0; index < fields.Length; index++)
                {
                    table.Columns.Add("column" + index, typeof(object));
                    row[index] = fields[index].Groups["name"].Value switch
                    {
                        "Id" => 12L, "UserId" => UserId, "UpdatedAt" => UpdatedAt,
                        "AvatarUrl" => CurrentAvatar is null ? DBNull.Value : CurrentAvatar,
                        _ => throw new InvalidOperationException("Unexpected avatar projection: " + fields[index].Value)
                    };
                }
                table.Rows.Add(row);
            }
            else throw new InvalidOperationException("Unexpected avatar SQL: " + command.CommandText);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.StartsWith("UPDATE candidate_profiles", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected write: " + command.CommandText);
            Writes.Add(command.CommandText);
            Events.Add("write");
            if (AffectedRows == 1) CurrentAvatar = NewUrl;
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(AffectedRows));
        }
    }

    private sealed class SuppressConnections : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) => InterceptionResult.Suppress();
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private static CandidateAvatarController Controller(AppDbContext context, IAvatarStorageService storage, string role, string id)
    {
        var controller = new CandidateAvatarController(context, storage, NullLogger<CandidateAvatarController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("account_type", role), new Claim(ClaimTypes.NameIdentifier, id) }, "offline"))
        }};
        return controller;
    }

    private static void Reject(byte[] bytes, string message)
    {
        try { AvatarImageNormalizer.Normalize(bytes); }
        catch (InvalidDataException) { Check(true, message); return; }
        throw new InvalidOperationException("FAIL: " + message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }

    private sealed class ForbiddenStorage : IAvatarStorageService
    {
        public Task<StoredAvatarAsset> UploadAsync(long candidateProfileId, Stream image, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Storage must not be reached.");
        public Task DeleteOwnedAsync(long candidateProfileId, string? avatarUrl, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Storage must not be reached.");
    }
}
