using CareerConnect.Application.Admin.Responses;
using CareerConnect.Api.Auth;
using CareerConnect.Api.Services;
using CareerConnect.Application.Admin.Services;
using CareerConnect.Application.Auth.Services;
using CareerConnect.Application.Candidates.Services;
using CareerConnect.Application.Companies.Services;
using CareerConnect.Application.Applications.Services;
using CareerConnect.Application.Billing.Services;
using CareerConnect.Application.Jobs.Services;
using CareerConnect.Application.Interviews.Services;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Ai;
using CareerConnect.Infrastructure.Auth;
using CareerConnect.Infrastructure.Email;
using CareerConnect.Infrastructure.Persistence;
using CareerConnect.Infrastructure.Storage;
// 3 DÒNG NÀY LÀ BẮT BUỘC ĐỂ ĐỌC TOKEN
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;

namespace CareerConnect.Api.Extensions
{
    public static class ServiceCollectionExtensions
    {
        public static IServiceCollection AddDatabaseConfiguration(this IServiceCollection services, IConfiguration configuration)
        {
            // 1. Đăng ký Database (Neon / PostgreSQL)
            services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(configuration.GetConnectionString("DefaultConnection"), o => o.UseVector()));

            // 2. Đăng ký các dịch vụ Authentication & Security vào DI Container
            services.AddSingleton(new GoogleSignInVerifier(configuration,
                new Microsoft.IdentityModel.Protocols.ConfigurationManager<Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration>(
                    "https://accounts.google.com/.well-known/openid-configuration",
                    new Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfigurationRetriever())));
            services.AddScoped<IAuthService, AuthService>();
            services.AddScoped<IAuthRecoveryService, PasswordRecoveryService>();
            services.AddScoped<CandidateRegistrationOtpService>();
            services.AddScoped<IAccountAccessService, AccountAccessService>();
            services.AddScoped<AccountAccessJwtBearerEvents>();
            services.AddScoped<IAdminService, AdminService>();
            services.AddScoped<IResumeProcessingService, ResumeProcessingService>();
            services.AddScoped<PasswordHasher>();
            services.AddScoped<JwtTokenService>();

            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.EventsType = typeof(AccountAccessJwtBearerEvents);
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(
                        configuration["JwtSettings:Key"] ?? throw new Exception("Thiếu Key!"))),

                    // SỬA 2 CÁI NÀY THÀNH FALSE, XÓA LUÔN DÒNG ValidIssuer/ValidAudience đi
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = true
                };
            });

            services.AddScoped<IAuthorizationHandler, EmployerVerificationHandler>();
            services.AddAuthorization(options => options.AddPolicy(EmployerVerificationPolicy.Name,
                policy => policy.RequireAuthenticatedUser().AddRequirements(new EmployerVerificationPolicy())));

            // Đăng ký EmailService đi kèm với cấu hình HttpClient chuẩn
            services.AddHttpClient<IEmailService, EmailService>();
            services.AddHttpClient<IPasswordResetEmailSender, PasswordResetEmailSender>(client =>
                client.Timeout = TimeSpan.FromSeconds(12))
                .RedactLoggedHeaders(new[] { "api-key" });

            // Đăng ký Service AI xử lý hình ảnh KYB
            services.AddScoped<IKybPdfService, KybPdfService>();

            services.AddSingleton<ITextEmbedding>(LocalTextEmbedding.Instance);

            services.AddScoped<IJobService, JobService>();
            services.AddScoped<IApplicationService, ApplicationService>();
            services.AddScoped<IInterviewResponseService, InterviewResponseService>();
            services.AddScoped<ICompanyBillingService, CompanyBillingService>();
            services.AddScoped<CandidateAiAnalysisService>();
            services.AddScoped<CandidateAiBilling>();
            services.AddSingleton<RecruitmentChatEvents>();
            services.AddRateLimiter(options => options.AddPolicy("recruitment-chat-send", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub") ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    })));
            services.AddHttpClient<VnpayTransactionQuery>(client => client.Timeout = TimeSpan.FromSeconds(8))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
            services.AddRateLimiter(options => options.AddPolicy("candidate-vnpay-reconcile", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub") ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 5,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    })));
            services.AddSingleton<ICandidateAiGenerator, CandidateAiGenerator>();
            services.AddHttpClient();
            services.AddScoped<CloudinaryResumeStorageService>();
            services.AddScoped<IResumeStorageService>(provider => provider.GetRequiredService<CloudinaryResumeStorageService>());
            services.AddScoped<IResumePreviewLinks>(provider => provider.GetRequiredService<CloudinaryResumeStorageService>());
            services.AddScoped<IAvatarStorageService, CloudinaryAvatarStorageService>();
            services.AddScoped<ICompanyMediaStorageService, CloudinaryCompanyMediaStorageService>();

            services.AddMemoryCache();

            // 3. MỞ CORS CHO FRONTEND (React - Vite cổng 5173)
            var allowedOrigins = new[] { "http://localhost:5173" }
                .Concat(configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>())
                .Where(origin => !string.IsNullOrWhiteSpace(origin))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            services.AddCors(options =>
            {
                options.AddPolicy("AllowReactApp",
                    policy =>
                    {
                        policy.WithOrigins(allowedOrigins)
                              .AllowAnyHeader()
                              .AllowAnyMethod();
                    });
            });

            return services;
        }

        public static async Task SeedDatabaseAsync(this WebApplication app)
        {
            // Tạo một scope độc lập để lấy các Service ra dùng
            using var scope = app.Services.CreateScope();
            var services = scope.ServiceProvider;

            try
            {
                var context = services.GetRequiredService<AppDbContext>();
                var config = services.GetRequiredService<IConfiguration>();
                var passwordHasher = services.GetRequiredService<PasswordHasher>();

                // Đọc từ appsettings.json hoặc User Secrets
                var adminEmail = config["AdminSettings:DefaultEmail"];
                var adminPassword = config["AdminSettings:DefaultPassword"];
                var adminFullName = config["AdminSettings:DefaultFullName"] ?? "System Admin";

                if (!string.IsNullOrEmpty(adminEmail) && !string.IsNullOrEmpty(adminPassword))
                {
                    // Dùng AnyAsync thay vì gọi db sync
                    var adminExists = await context.Users.AnyAsync(u => u.AccountType == AccountType.Admin);

                    if (!adminExists)
                    {
                        var adminUser = new User
                        {
                            Id = Guid.NewGuid(),
                            Email = adminEmail,
                            PasswordHash = passwordHasher.HashPassword(adminPassword),
                            AccountType = AccountType.Admin,
                            Status = UserStatus.Active,
                            CreatedAt = DateTimeOffset.UtcNow,
                            UpdatedAt = DateTimeOffset.UtcNow
                        };
                        context.Users.Add(adminUser);

                        var adminProfile = new AdminProfile
                        {
                            UserId = adminUser.Id,
                            FullName = adminFullName,
                            RoleCode = "SUPER_ADMIN",
                            CreatedAt = DateTimeOffset.UtcNow,
                            UpdatedAt = DateTimeOffset.UtcNow
                        };
                        context.AdminProfiles.Add(adminProfile);

                        await context.SaveChangesAsync();
                        Console.WriteLine("Đã khởi tạo thành công tài khoản Super Admin từ Secret!");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Lỗi khi khởi tạo dữ liệu gốc: {ex.Message}");
            }
        }
    }
}
