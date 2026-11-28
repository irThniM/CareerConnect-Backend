using System.Globalization;
using System.Text;
using CareerConnect.Application.Candidates.Models;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

internal sealed record DemoCandidateFixture(
    string Name, string Title, string Location, string Summary, string[] Skills,
    string Project, string ProjectDescription, string Study, string Work, string Certification,
    int Employer, string[] Applications)
{
    public static readonly DemoCandidateFixture[] All =
    [
        new("Nguyễn Minh An", "Backend Developer .NET", "TP. Hồ Chí Minh",
            "Phát triển API bằng ASP.NET Core, viết kiểm thử và triển khai dịch vụ trong Docker.",
            ["C#", ".NET", "ASP.NET Core", "SQL Server", "Docker", "Git", "Linux", "CI/CD", "Java", "SQL"],
            "Recruitment platform API", "Built application endpoints, wrote SQL migrations, and deployed the service in Docker.",
            "Software Engineering", "Backend development intern", "SQL fundamentals workshop",
            1, ["Junior DevOps Engineer", "Thực tập Backend Java"]),
        new("Trần Minh Quân", "QA Engineer Manual", "Hà Nội",
            "Kiểm thử API và giao diện, thiết kế ca kiểm thử và xác nhận dữ liệu bằng truy vấn SQL.",
            ["Postman", "SQL", "SQL Server", "Jira", "Manual Testing", "Playwright", "JavaScript", "Git", "Excel"],
            "API regression suite", "Designed test cases, checked SQL Server records, and automated regression journeys with Playwright.",
            "Information Systems", "Software testing intern", "API testing workshop",
            2, ["QA Engineer Manual", "Thực tập QA Automation"]),
        new("Lê Khánh Vy", "Nhân viên Content Marketing", "Đà Nẵng",
            "Lập kế hoạch nội dung, nghiên cứu từ khóa SEO và theo dõi hiệu quả chiến dịch.",
            ["SEO", "Content Marketing", "Google Analytics", "Excel", "Figma"],
            "Editorial planning dashboard", "Prepared keyword briefs, tracked campaign traffic, and updated the editorial calendar.",
            "Marketing Communications", "Content marketing intern", "Web analytics workshop",
            3, ["Nhân viên Content Marketing", "Chuyên viên SEO"]),
        new("Phạm Hoàng Nam", "Điều phối vận hành", "TP. Hồ Chí Minh",
            "Theo dõi giao hàng, đối soát tồn kho và phối hợp xử lý đơn hàng và khiếu nại.",
            ["Excel", "Logistics", "Giao tiếp", "Quản lý kho", "Thương mại điện tử", "Chăm sóc khách hàng", "CRM"],
            "Order tracking workbook", "Reconciled parcel status, investigated inventory discrepancies, and routed delivery exceptions.",
            "Logistics and Supply Chain", "Operations assistant", "Inventory control workshop",
            4, ["Điều phối vận hành", "Nhân viên quản lý tồn kho"]),
        new("Vũ Thu Hà", "Chuyên viên học liệu số", "Hà Nội",
            "Thiết kế học liệu, biên soạn bài tập và hỗ trợ tổ chức các khóa học trực tuyến.",
            ["PowerPoint", "E-learning", "Biên soạn nội dung", "Giao tiếp", "Quản lý thời gian", "Excel"],
            "Online learning module", "Prepared lesson materials, wrote assessment rubrics, and coordinated a pilot class.",
            "Education Technology", "Digital learning assistant", "Instructional design workshop",
            5, ["Chuyên viên học liệu số", "Biên tập nội dung học trực tuyến"])
    ];

    public (byte[] Bytes, string Text) BuildResume(CandidateResumeStructuredData data)
    {
        var document = new PdfDocumentBuilder();
        var titleFont = document.AddStandard14Font(Standard14Font.HelveticaBold);
        var bodyFont = document.AddStandard14Font(Standard14Font.Helvetica);
        var page = document.AddPage(595, 842);
        var y = 782;
        var lines = new List<string>();
        void Line(string value, bool heading = false)
        {
            var ascii = ToAscii(value);
            lines.Add(ascii);
            page.AddText(ascii, heading ? 14 : 10, new PdfPoint(52, y), heading ? titleFont : bodyFont);
            y -= heading ? 25 : 17;
        }
        void Paragraph(string value)
        {
            var line = "";
            foreach (var word in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length + word.Length > 90)
                {
                    Line(line);
                    line = "";
                }
                line = line.Length == 0 ? word : $"{line} {word}";
            }
            if (line.Length > 0) Line(line);
        }

        Line(Name, heading: true);
        Line(Title);
        Line(Location);
        Line("CareerConnect - Synthetic candidate CV");
        y -= 12;
        Line("Skills", heading: true);
        Paragraph(string.Join(", ", Skills));
        y -= 12;
        Line("Experience", heading: true);
        Line(Work);
        Paragraph(ProjectDescription);
        y -= 12;
        Line("Project", heading: true);
        Line(Project);
        Paragraph(ProjectDescription);
        y -= 12;
        Line("Education and training", heading: true);
        Line(Study);
        Line(Certification);
        Line(string.Join(", ", data.Languages));
        return (document.Build(), string.Join('\n', lines));
    }

    private static string ToAscii(string value) =>
        string.Concat(value.Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD)
            .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark));
}
