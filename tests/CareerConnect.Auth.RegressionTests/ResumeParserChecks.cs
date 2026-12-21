using System.Data;
using System.Data.Common;
using System.IO.Compression;
using System.Xml.Linq;
using CareerConnect.Infrastructure.Ai;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

internal static class ResumeParserChecks
{
    public static async Task RunAsync()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(new ApplicationResumeSnapshotChecks.OfflineConnection(), options => options.UseVector())
            .AddInterceptors(new SkillCatalog()).Options);
        var parser = new ResumeProcessingService(db);
        using var resume = CreateDocx(
            "Nguyễn Minh An", "Backend Developer", "Kỹ năng", "C#, SQL Server", "Dự án",
            "Quản lý kho hàng", "Phát triển API quản lý tồn kho và theo dõi đơn hàng.",
            "Học vấn", "Đại học Công nghệ", "Cử nhân Công nghệ thông tin");
        var result = await parser.ProcessAsync(resume, ".docx");
        if (result.SuggestedProfessionalTitle != "Backend Developer"
            || result.Skills.All(skill => skill.Name != "C#")
            || result.Skills.All(skill => skill.Name != "SQL Server")
            || !result.ExtractedText.Contains("Đại học Công nghệ")
            || result.Projects.Count == 0 || result.Education.Count == 0
            || result.PortraitImageBytes is { Length: > 0 })
            throw new InvalidOperationException("DOCX should recover grounded sections and skills without a model provider.");

        var sidebar = Enumerable.Repeat("Kỹ năng", 18)
            .Concat(["chuyên ngành Công nghệ Thông", "Nguyễn Minh An", "Lập trình viên", "Giới thiệu"])
            .ToArray();
        using var twoColumnResume = CreateDocx(sidebar);
        var twoColumnResult = await parser.ProcessAsync(twoColumnResume, ".docx");
        if (twoColumnResult.SuggestedFullName != "Nguyễn Minh An" || twoColumnResult.SuggestedProfessionalTitle != "Lập trình viên")
            throw new InvalidOperationException("The candidate name and job title should be found together after the CV sidebar.");

        using var mergedHeader = CreateDocx("Bài Tập Thực Hành",
            "GIÁM ĐỐC NGHỆ THUẬT TIẾP THỊ - 123 ĐƯỜNG ABC, THÀNH PHỐ DEF",
            "Nguyễn Minh An", "Kỹ năng", "C#, SQL Server", "Dự án", "Quản lý kho hàng");
        var mergedHeaderResult = await parser.ProcessAsync(mergedHeader, ".docx");
        if (mergedHeaderResult.SuggestedFullName != "Nguyễn Minh An"
            || mergedHeaderResult.SuggestedLocation != "123 ĐƯỜNG ABC, THÀNH PHỐ DEF")
            throw new InvalidOperationException("The parser should separate a merged title and address and skip worksheet headings.");

        using var missingName = CreateDocx("GIÁM ĐỐC NGHỆ THUẬT TIẾP THỊ - 123 ĐƯỜNG ABC, THÀNH PHỐ DEF",
            "LIÊN HỆ", "MỤC TIÊU NGHỀ NGHIỆP",
            "Tôi là một Giám đốc Nghệ thuật Tiếp thị với hơn tám năm kinh nghiệm.",
            "KỸ NĂNG", "C#, SQL Server", "HỌC VẤN", "Đại học Công nghệ");
        var missingNameResult = await parser.ProcessAsync(missingName, ".docx");
        if (missingNameResult.SuggestedFullName is not null)
            throw new InvalidOperationException("A first-person introduction should not be imported as the candidate's name.");

        if (ResumeProcessingService.GroundedSkill("R", "Programmer") is not null
            || ResumeProcessingService.GroundedSkill("R", "R, SQL") != "R"
            || ResumeProcessingService.GroundedSkill("  ", "SQL") is not null
            || ResumeProcessingService.GroundedSkill("C#", "Phát triển tính năng bằng C#.") != "C#")
            throw new InvalidOperationException("Skill grounding must require whole words and preserve technical punctuation.");

        using var empty = CreateDocx("CV");
        try
        {
            await parser.ProcessAsync(empty, ".docx");
            throw new InvalidOperationException("The parser accepted a CV without enough readable text.");
        }
        catch (InvalidDataException) { }

        Console.WriteLine("PASS Local resume parsing reads DOCX sections, grounds skills and rejects insufficient text");
    }

    private static MemoryStream CreateDocx(params string[] lines)
    {
        XNamespace word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var document = new XDocument(new XElement(word + "document",
            new XElement(word + "body", lines.Select(line =>
                new XElement(word + "p", new XElement(word + "r", new XElement(word + "t", line)))))));
        var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        using (var xml = zip.CreateEntry("word/document.xml").Open())
            document.Save(xml);
        file.Position = 0;
        return file;
    }

    internal sealed class SkillCatalog : DbCommandInterceptor
    {
        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData,
            InterceptionResult<DbCommand> result) => InterceptionResult<DbCommand>.SuppressWithResult(
            new ApplicationResumeSnapshotChecks.OfflineCommand());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var skills = new DataTable();
            skills.Columns.Add("Name", typeof(string));
            skills.Columns.Add("Category", typeof(string));
            skills.Columns.Add("IsActive", typeof(bool));
            skills.Rows.Add("C#", "Lập trình", true);
            skills.Rows.Add("SQL Server", "Cơ sở dữ liệu", true);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(skills.CreateDataReader()));
        }
    }
}
