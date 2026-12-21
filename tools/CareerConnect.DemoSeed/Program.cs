using System.Data;
using System.Security.Cryptography;
using System.Text;
using CareerConnect.Api.Extensions;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Auth;
using CareerConnect.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

const string DemoLicense = DemoJobRenewal.GraduationLicense;
var apply = args is ["--apply", _];
var simplifyPasswords = args is ["--simplify-passwords", _];
var setPassword = args is ["--set-password", _];
var refreshLocalEmbeddings = args is ["--refresh-local-embeddings"];
var checkLocalEmbeddings = args is ["--check-local-embeddings"];
var addJobs = args is ["--add-jobs"];
var fillCandidates = args is ["--fill-candidates"];
var checkCandidates = args is ["--check-candidates"];
if (!apply && !simplifyPasswords && !setPassword && !addJobs && !refreshLocalEmbeddings && !checkLocalEmbeddings && !fillCandidates && !checkCandidates && args is not ["--check"])
{
    Console.Error.WriteLine("Use --check, --apply <local credentials file>, --add-jobs, --check-candidates, --fill-candidates, --check-local-embeddings, --refresh-local-embeddings, --simplify-passwords <local credentials file>, or --set-password <local credentials file> (password on stdin).");
    return 1;
}

try
{
    var configuration = new ConfigurationBuilder()
        .AddUserSecrets(typeof(ServiceCollectionExtensions).Assembly, optional: true)
        .AddEnvironmentVariables()
        .Build();
    var connectionString = configuration.GetConnectionString("DefaultConnection");
    if (string.IsNullOrWhiteSpace(connectionString)) throw new SeedException("Database connection is missing.");
    var target = new NpgsqlConnectionStringBuilder(connectionString) { Timeout = 12, CommandTimeout = 35 };
    if (target.Host?.EndsWith(".neon.tech", StringComparison.OrdinalIgnoreCase) != true)
        throw new SeedException("The configured database is not on Neon.");

    await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(target.ConnectionString, provider => provider.UseVector()).Options);

    if (refreshLocalEmbeddings || checkLocalEmbeddings)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToArray();
        Console.WriteLine(pending.Length == 0 ? "No pending migrations." : $"Pending migrations: {string.Join(", ", pending)}");
        if (!refreshLocalEmbeddings && pending.Length != 0) return 0;
        if (pending.Any(migration => !migration.EndsWith("_AddLocalEmbeddings", StringComparison.Ordinal)))
            throw new SeedException("The database has pending migrations outside this change.");
        if (pending.Length == 1) await db.Database.MigrateAsync();
        if (refreshLocalEmbeddings)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            while (true)
            {
                var (batchJobs, batchProfiles) = await LocalEmbeddingRefresh.RunBatchAsync(db, timeout.Token);
                if (batchJobs + batchProfiles == 0) break;
                Console.WriteLine($"Indexed {batchJobs} jobs and {batchProfiles} profiles.");
            }
        }
        var version = CareerConnect.Infrastructure.Ai.LocalTextEmbedding.Instance.Version;
        var jobsWithLocalVectors = await db.JobProfiles.CountAsync(item => item.LocalEmbedding != null && item.LocalEmbeddingVersion == version);
        var profilesWithLocalVectors = await db.CandidateProfiles.CountAsync(item => item.LocalEmbedding != null && item.LocalEmbeddingVersion == version);
        var oldJobVectors = await db.JobProfiles.CountAsync(item => item.Embedding != null);
        var oldProfileVectors = await db.CandidateProfiles.CountAsync(item => item.Embedding != null);
        Console.WriteLine($"Local model {version}: {jobsWithLocalVectors} jobs, {profilesWithLocalVectors} profiles. Previous vectors retained: {oldJobVectors} jobs, {oldProfileVectors} profiles.");
        return 0;
    }

    var demoAccounts = Enumerable.Range(1, 5)
        .Select(number => new DemoAccount(number, $"ungvien{number}@gmail.com", AccountType.Candidate))
        .Concat(Enumerable.Range(1, 5).Select(number => new DemoAccount(number, $"doanhnghiep{number}@gmail.com", AccountType.Employer)))
        .ToArray();
    if (checkCandidates || fillCandidates)
    {
        await DemoCandidateSeeder.RunAsync(db, demoAccounts.Where(account => account.Role == AccountType.Candidate).ToArray(),
            demoAccounts.Where(account => account.Role == AccountType.Employer).Select(account => account.Id).ToArray(),
            configuration, fillCandidates);
        return 0;
    }
    if (simplifyPasswords || setPassword)
    {
        var password = setPassword ? Console.ReadLine() : CreateMemorableDemoPassword();
        if (string.IsNullOrWhiteSpace(password) || Encoding.UTF8.GetByteCount(password) is < 6 or > 72)
            throw new SeedException("The demo password must contain between 6 and 72 UTF-8 bytes.");
        await UpdateDemoPasswordsAsync(db, demoAccounts, args[1], password);
        return 0;
    }

    if (addJobs)
    {
        await AddDemoJobsAsync(db, demoAccounts.Where(account => account.Role == AccountType.Employer).ToArray(), DemoLicense);
        return 0;
    }

    var emails = demoAccounts.Select(account => account.Email).ToArray();
    var prior = await db.Users.AsNoTracking().Where(user => emails.Contains(user.Email.ToLower()))
        .Select(user => new { user.Id, user.Email }).ToListAsync();
    if (prior.Count > 0)
    {
        var owned = prior.All(user => demoAccounts.Any(account => account.Id == user.Id && account.Email == user.Email));
        if (!owned) throw new SeedException("At least one requested email is already in use. Existing records were kept.");
        if (prior.Count != emails.Length) throw new SeedException("A partial set of demo accounts exists. Review it before retrying.");
        Console.WriteLine("The requested demo accounts already exist. No records were changed.");
        return 0;
    }

    var categories = await db.JobCategories.AsNoTracking().Where(category => category.IsActive).OrderBy(category => category.Id).ToListAsync();
    if (categories.Count == 0) throw new SeedException("No active job categories were found.");
    var skills = await db.Skills.AsNoTracking().Where(skill => skill.IsActive).OrderBy(skill => skill.Id).ToListAsync();
    Console.WriteLine("Neon preflight passed. All 10 requested emails are available.");
    if (!apply) return 0;

    var credentialsPath = Path.GetFullPath(args[1]);
    if (File.Exists(credentialsPath)) throw new SeedException("The credentials file exists. Choose a fresh output path.");
    var passwords = demoAccounts.ToDictionary(account => account.Id,
        _ => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)));
    var jobBuilder = new DemoJobBuilder(categories, skills);
    var companies = DemoCompany.All;
    var hasher = new PasswordHasher();
    var jobs = new List<Job>();
    var posts = new List<Post>();


    foreach (var account in demoAccounts)
    {
        var user = new User
        {
            Id = account.Id, Email = account.Email, PasswordHash = hasher.HashPassword(passwords[account.Id]),
            AccountType = account.Role, Status = UserStatus.Active
        };
        if (!hasher.VerifyPassword(passwords[account.Id], user.PasswordHash))
            throw new SeedException("Demo password verification failed.");

        if (account.Role == AccountType.Candidate)
        {
            user.CandidateProfile = new CandidateProfile { FullName = $"Ứng viên {account.Number}" };
            db.Users.Add(user);
            continue;
        }

        var sample = companies[account.Number - 1];
        var company = new CompanyProfile
        {
            CompanyName = sample.Name, Industry = sample.Industry, CompanySize = "10 - 24 nhân viên",
            Address = sample.Location, Description = "Doanh nghiệp giả lập dùng để kiểm thử CareerConnect.",
            Status = "ACTIVE", LicensePdfUrl = DemoLicense, JobPostCreditsRemaining = CompanyProfile.InitialJobPostCredits
        };
        var member = new CompanyMember
        {
            User = user, CompanyProfile = company, FullName = sample.Name,
            MemberRole = "OWNER", Status = "ACTIVE",
            ContactVisibility = "{\"show_email\":false,\"show_zalo\":false,\"show_fb\":false}"
        };
        foreach (var role in sample.Roles)
            jobs.Add(jobBuilder.Create(member, sample, role));

        posts.Add(new Post
        {
            Author = user, Title = $"[DEMO] {sample.Name} giới thiệu đội ngũ",
            Content = sample.Intro + "\nBài viết dùng để kiểm thử bản tin CareerConnect.",
            Tags = ["demo", sample.Tag]
        });
        posts.Add(new Post
        {
            Author = user, Title = $"[DEMO] {sample.Name} chia sẻ cách chuẩn bị phỏng vấn",
            Content = $"Khi ứng tuyển vị trí {sample.Roles[0].Title}, hãy trình bày một dự án em đã thực hiện và giải thích phần em phụ trách. " +
                "Có thể dùng dự án học tập để mô tả quy trình và kết quả. Bài viết dùng để kiểm thử CareerConnect.",
            Tags = ["demo", "phongvan", sample.Tag]
        });
    }

    db.Jobs.AddRange(jobs);
    db.Posts.AddRange(posts);
    await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
    if (await db.Users.AnyAsync(user => emails.Contains(user.Email.ToLower())))
        throw new SeedException("A requested email became unavailable. No records were changed.");
    await db.SaveChangesAsync();

    var credentials = new StringBuilder("CareerConnect · Tài khoản demo Neon\nEmail | Vai trò | Mật khẩu\n");
    foreach (var account in demoAccounts)
        credentials.AppendLine($"{account.Email} | {account.Role} | {passwords[account.Id]}");
    using (var output = new FileStream(credentialsPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    using (var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
        await writer.WriteAsync(credentials.ToString());

    await transaction.CommitAsync();
    db.ChangeTracker.Clear();
    var accountIds = demoAccounts.Select(account => account.Id).ToArray();
    var storedUsers = await db.Users.AsNoTracking().Where(user => accountIds.Contains(user.Id)).ToListAsync();
    var candidateCount = await db.CandidateProfiles.CountAsync(candidate => accountIds.Contains(candidate.UserId));
    var owners = await db.CompanyMembers.AsNoTracking().WithVerifiedBusiness().Where(member => accountIds.Contains(member.UserId))
        .Select(member => new { member.UserId, member.CompanyId }).ToListAsync();
    foreach (var owner in owners)
    {
        var jobCount = await db.Jobs.CountAsync(job => job.CompanyId == owner.CompanyId && job.Status == "OPEN");
        var postCount = await db.Posts.CountAsync(post => post.AuthorUserId == owner.UserId && post.Status == "PUBLISHED");
        if (jobCount != 2 || postCount != 2) throw new SeedException("Unexpected stored count for a demo employer.");
    }
    if (candidateCount != 5 || owners.Count != 5 || storedUsers.Count != 10
        || storedUsers.Any(user => user.Status != UserStatus.Active || !hasher.VerifyPassword(passwords[user.Id], user.PasswordHash!)))
        throw new SeedException("Unexpected stored account verification result.");
    Console.WriteLine($"Verified Neon: {candidateCount} candidates, {owners.Count} employers, {jobs.Count} jobs, {posts.Count} posts, {jobs.Count(job => job.JobProfile.LocalEmbedding != null)} AI vectors.");
    return 0;
}
catch (SeedException error)
{
    Console.Error.WriteLine(error.Message);
}
catch (DbUpdateException error) when (error.InnerException is PostgresException postgres)
{
    Console.Error.WriteLine($"Neon write error (SQLSTATE {postgres.SqlState}).");
}
catch (PostgresException error)
{
    Console.Error.WriteLine($"Neon returned SQLSTATE {error.SqlState}.");
}
catch (NpgsqlException error)
{
    Console.Error.WriteLine($"Could not complete the Neon connection: {(error.InnerException ?? error).GetType().Name}.");
}
catch (Exception error)
{
    Console.Error.WriteLine($"Demo seed did not complete: {error.GetType().Name}.");
}
return 1;

static async Task AddDemoJobsAsync(AppDbContext db, DemoAccount[] accounts, string demoLicense)
{
    var ids = accounts.Select(account => account.Id).ToArray();
    var members = await db.CompanyMembers.WithVerifiedBusiness()
        .Where(member => ids.Contains(member.UserId) && member.MemberRole == "OWNER"
            && member.CompanyProfile.LicensePdfUrl == demoLicense)
        .Include(member => member.CompanyProfile).Include(member => member.User)
        .ToListAsync();
    if (members.Count != accounts.Length || members.Select(member => member.CompanyId).Distinct().Count() != accounts.Length
        || members.Any(member => !accounts.Any(account => account.Id == member.UserId && account.Email == member.User.Email)))
        throw new SeedException("Could not identify all five original demo employers.");

    var companyIds = members.Select(member => member.CompanyId).ToArray();
    var existing = await db.Jobs.AsNoTracking().Where(job => companyIds.Contains(job.CompanyId))
        .Select(job => new { job.CompanyId, job.Title }).ToListAsync();
    var categories = await db.JobCategories.AsNoTracking().Where(category => category.IsActive).OrderBy(category => category.Id).ToListAsync();
    if (categories.Count == 0) throw new SeedException("No active job categories were found.");
    var skills = await db.Skills.AsNoTracking().Where(skill => skill.IsActive).OrderBy(skill => skill.Id).ToListAsync();
    var builder = new DemoJobBuilder(categories, skills);
    var planned = new List<Job>();
    var titles = new Dictionary<long, string[]>();
    foreach (var account in accounts)
    {
        var member = members.Single(item => item.UserId == account.Id);
        var roles = ExtraDemoJobs.ByCompany[account.Number - 1];
        titles[member.CompanyId] = roles.Select(role => role.Title).ToArray();
        foreach (var role in roles)
        {
            if (!existing.Any(job => job.CompanyId == member.CompanyId && DemoJobBuilder.WithoutLegacyTitlePrefix(job.Title) == role.Title))
                planned.Add(builder.Create(member, DemoCompany.All[account.Number - 1], role));
        }
    }

    await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
    var stillActive = await db.CompanyMembers.AsNoTracking().WithVerifiedBusiness()
        .CountAsync(member => ids.Contains(member.UserId) && companyIds.Contains(member.CompanyId)
            && member.MemberRole == "OWNER" && member.CompanyProfile.LicensePdfUrl == demoLicense);
    if (stillActive != accounts.Length) throw new SeedException("Demo company membership changed before writing.");
    var newTitles = planned.SelectMany(job => new[] { job.Title, DemoJobBuilder.LegacyTitlePrefix + job.Title }).ToArray();
    if (newTitles.Length > 0 && await db.Jobs.AnyAsync(job => companyIds.Contains(job.CompanyId) && newTitles.Contains(job.Title)))
        throw new SeedException("A matching job was added during preparation. Retry to check for duplicates.");
    db.Jobs.AddRange(planned);
    await db.SaveChangesAsync();

    var now = DateTime.UtcNow;
    var results = await db.Jobs.AsNoTracking().Where(job => companyIds.Contains(job.CompanyId))
        .Select(job => new { job.CompanyId, job.Title, job.Status, job.ApplicationDeadline, HasEmbedding = job.JobProfile.LocalEmbedding != null })
        .ToListAsync();
    if (titles.Any(item => results.Count(job => job.CompanyId == item.Key
            && item.Value.Contains(DemoJobBuilder.WithoutLegacyTitlePrefix(job.Title))) != item.Value.Length))
        throw new SeedException("The added demo jobs could not be verified.");

    await transaction.CommitAsync();
    var extra = results.Where(job => titles[job.CompanyId].Contains(DemoJobBuilder.WithoutLegacyTitlePrefix(job.Title))).ToList();
    var open = results.Count(job => job.Status == "OPEN" && job.ApplicationDeadline > now);
    Console.WriteLine($"Verified Neon: {planned.Count} jobs added, {extra.Count} new-batch jobs across {accounts.Length} demo companies, "
        + $"{open} open demo jobs in total, {extra.Count(job => job.HasEmbedding)} new AI vectors.");
    foreach (var member in members.OrderBy(member => member.User.Email))
        Console.WriteLine($"{member.CompanyProfile.CompanyName}: {results.Count(job => job.CompanyId == member.CompanyId
            && job.Status == "OPEN" && job.ApplicationDeadline > now)} open demo jobs");
}

static string CreateMemorableDemoPassword()
{
    string[] words = ["May", "Sen", "Tre", "Nang", "Gio", "Bien", "Song", "Cam", "Dao", "Mo", "Lua", "Hat",
        "Sao", "Trang", "Mua", "Rung", "Lan", "Cuc", "Xanh", "Tim", "Vang", "Nui", "Cat", "Go",
        "Sua", "Mat", "Thom", "Bap", "Me", "Dua", "Le", "Long"];
    return string.Concat(Enumerable.Range(0, 4).Select(_ => words[RandomNumberGenerator.GetInt32(words.Length)]))
        + "!" + RandomNumberGenerator.GetInt32(10_000, 100_000);
}

static async Task UpdateDemoPasswordsAsync(AppDbContext db, DemoAccount[] accounts, string filePath, string password)
{
    var credentialsPath = Path.GetFullPath(filePath);
    if (!File.Exists(credentialsPath)) throw new SeedException("The demo credentials file is missing.");
    var accountIds = accounts.Select(account => account.Id).ToArray();
    await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
    var users = await db.Users.Where(user => accountIds.Contains(user.Id)).ToListAsync();
    if (users.Count != accounts.Length || users.Any(user => !accounts.Any(account =>
            account.Id == user.Id && account.Email == user.Email && account.Role == user.AccountType)
            || user.Status != UserStatus.Active))
        throw new SeedException("The 10 original active demo accounts could not be identified.");

    var hasher = new PasswordHasher();
    foreach (var user in users)
    {
        user.PasswordHash = hasher.HashPassword(password);
        user.UpdatedAt = DateTimeOffset.UtcNow;
    }
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    var saved = await db.Users.AsNoTracking().Where(user => accountIds.Contains(user.Id))
        .Select(user => user.PasswordHash).ToListAsync();
    if (saved.Count != accounts.Length || saved.Any(hash => hash is null || !hasher.VerifyPassword(password, hash)))
        throw new SeedException("The demo password change could not be verified.");

    var updatedCredentials = new StringBuilder("CareerConnect · Tài khoản demo Neon\n");
    updatedCredentials.AppendLine($"Mật khẩu chung: {password}");
    updatedCredentials.AppendLine().AppendLine("Email | Vai trò");
    foreach (var account in accounts)
        updatedCredentials.AppendLine($"{account.Email} | {account.Role}");

    var pendingPath = credentialsPath + ".pending";
    using (var pendingFile = new FileStream(pendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    using (var writer = new StreamWriter(pendingFile, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
        await writer.WriteAsync(updatedCredentials.ToString());

    await transaction.CommitAsync();
    File.Move(pendingPath, credentialsPath, overwrite: true);
    Console.WriteLine($"Verified Neon: the shared password matches all {saved.Count} active demo accounts.");
}

sealed class SeedException(string message) : Exception(message);

sealed record DemoAccount(int Number, string Email, AccountType Role)
{
    public Guid Id => new(SHA256.HashData(Encoding.UTF8.GetBytes($"CareerConnect:graduation-demo:{Email}")).AsSpan(0, 16));
}

sealed record DemoRole(string Title, string Description, string WorkMode, decimal SalaryMin, string[] Skills, string EmploymentType = "FULL_TIME");

sealed record DemoCompany(string Name, string Industry, string Location, string Tag, string Intro, string[] CategorySlugs, DemoRole[] Roles)
{
    public static readonly DemoCompany[] All =
    [
        new("Lam Sơn Software", "Công nghệ thông tin", "Quận 1, TP. Hồ Chí Minh", "congnghe",
            "Nhóm phát triển sản phẩm quản lý nội bộ. Thành viên mới làm việc theo cặp và có phiên góp ý mã nguồn mỗi tuần.",
            ["cong-nghe-thong-tin"],
            [new("Backend Developer .NET", "Phát triển API tuyển dụng, tối ưu truy vấn và viết kiểm thử cho các nghiệp vụ đăng tin và nhận hồ sơ", "HYBRID", 15_000_000, ["C#", ".NET", "SQL Server", "Docker"]),
             new("Frontend Developer React", "Xây dựng trang tìm kiếm việc làm và cải thiện trải nghiệm trên thiết bị di động", "REMOTE", 13_000_000, ["React", "TypeScript", "JavaScript", "CSS"])]),
        new("Hải Đăng Dữ Liệu", "Công nghệ thông tin", "Quận Cầu Giấy, Hà Nội", "dulieu",
            "Đội dữ liệu xây báo cáo vận hành, kiểm tra nguồn số liệu và hướng dẫn cách trình bày kết quả phân tích.",
            ["cong-nghe-thong-tin"],
            [new("Data Analyst", "Phân tích số liệu vận hành, xây báo cáo và thiết kế biểu đồ theo yêu cầu các nhóm nghiệp vụ", "HYBRID", 12_000_000, ["SQL", "Python", "Excel", "Power BI"]),
             new("QA Engineer Manual", "Viết kịch bản kiểm thử đăng ký, thanh toán và phân quyền. Ghi lỗi có bước tái hiện rõ ràng", "ONSITE", 10_000_000, ["Postman", "SQL", "Jira", "Manual Testing"])]),
        new("Mây Cam Studio", "Marketing / Truyền thông", "Quận Hải Châu, Đà Nẵng", "marketing",
            "Nhóm sáng tạo xây dựng nội dung cho các dự án cộng đồng và xem lại hiệu quả từng chiến dịch theo tuần.",
            ["marketing", "marketing-truyen-thong"],
            [new("Nhân viên Content Marketing", "Lập lịch nội dung, viết bài cho website và đo hiệu quả theo chỉ số tương tác", "HYBRID", 9_000_000, ["SEO", "Content Marketing", "Google Analytics"]),
             new("Thiết kế đồ họa", "Thiết kế bộ nhận diện cho các chiến dịch và chuẩn hóa tài liệu bàn giao", "REMOTE", 10_000_000, ["Figma", "Adobe Photoshop", "Adobe Illustrator"])]),
        new("Tre Xanh Logistics", "Vận hành / Logistics", "Quận 7, TP. Hồ Chí Minh", "logistics",
            "Đội vận hành theo dõi giao hàng và phối hợp giữa kho, chăm sóc khách hàng và bộ phận báo cáo.",
            ["van-hanh-logistics", "van-hanh"],
            [new("Điều phối vận hành", "Theo dõi lịch giao hàng, xử lý tình huống phát sinh và cập nhật tiến độ đến các bên liên quan", "ONSITE", 10_000_000, ["Excel", "Logistics", "Giao tiếp"]),
             new("Chuyên viên chăm sóc khách hàng", "Tiếp nhận yêu cầu, ghi nhận phản hồi và phối hợp xử lý khiếu nại", "HYBRID", 9_000_000, ["Chăm sóc khách hàng", "CRM", "Giao tiếp"])]),
        new("Bình Minh Học Tập", "Giáo dục / Đào tạo", "Quận Hoàn Kiếm, Hà Nội", "giaoduc",
            "Nhóm phát triển học liệu số và tổ chức các lớp học thử để lấy phản hồi từ người học.",
            ["giao-duc-dao-ta"],
            [new("Chuyên viên học liệu số", "Soạn học liệu, chuẩn bị bài đánh giá và cập nhật các khóa học trực tuyến", "REMOTE", 10_000_000, ["PowerPoint", "E-learning", "Biên soạn nội dung"]),
             new("Điều phối đào tạo", "Lập lịch lớp, quản lý danh sách học viên và tổng hợp phản hồi sau mỗi khóa", "ONSITE", 9_000_000, ["Excel", "Quản lý thời gian", "Giao tiếp"])])
    ];
}
