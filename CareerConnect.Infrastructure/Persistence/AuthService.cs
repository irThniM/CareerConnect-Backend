using CareerConnect.Application.Auth.Requests;
using CareerConnect.Application.Auth.Responses;
using CareerConnect.Application.Auth.Services;
using CareerConnect.Application.Auth.Exceptions;
using CareerConnect.Application.Companies.Exceptions;
using CareerConnect.Domain.Common;
using CareerConnect.Domain.Entities;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Ai;
using CareerConnect.Infrastructure.Auth;
using CareerConnect.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Cryptography;

namespace CareerConnect.Infrastructure.Persistence
{
    public class AuthService : IAuthService
    {
        private readonly AppDbContext _context;
        private readonly PasswordHasher _passwordHasher;
        private readonly JwtTokenService _jwtTokenService;
        private readonly IEmailService _emailService;
        private readonly IMemoryCache _cache;
        private readonly CandidateRegistrationOtpService _candidateOtp;

        public AuthService(AppDbContext context, PasswordHasher passwordHasher, JwtTokenService jwtTokenService, IEmailService emailService, IMemoryCache cache, CandidateRegistrationOtpService candidateOtp)
        {
            _context = context;
            _passwordHasher = passwordHasher;
            _jwtTokenService = jwtTokenService;
            _emailService = emailService;
            _cache = cache;
            _candidateOtp = candidateOtp;
        }

        public async Task<AuthResponseDto> RegisterCandidateAsync(RegisterCandidateRequestDto request)
        {
            if (await IsEmailUsedAsync(request.Email)) throw new CandidateOtpException("Email này đã được sử dụng.");
            var pending = await _candidateOtp.StartAsync(request);
            return new AuthResponseDto
            {
                UserId = Guid.Empty, Email = pending.Email,
                RegistrationToken = pending.RegistrationToken, RetryAfterSeconds = pending.RetryAfterSeconds
            };
        }

        public Task<CandidateOtpResponseDto> ResendCandidateOtpAsync(ResendCandidateOtpRequestDto request) =>
            _candidateOtp.ResendAsync(request.RegistrationToken);

        public Task<CandidateOtpResponseDto> ChangeCandidateRegistrationEmailAsync(ChangeCandidateRegistrationEmailRequestDto request) =>
            _candidateOtp.ResendAsync(request.RegistrationToken, request.Email, IsEmailUsedAsync);

        private Task<bool> IsEmailUsedAsync(string email)
        {
            var normalized = (email ?? string.Empty).Trim().ToLowerInvariant();
            return _context.Users.AnyAsync(user => user.Email.ToLower() == normalized);
        }

        public async Task<AuthResponseDto> RegisterEmployerAsync(RegisterEmployerRequestDto request, Stream? license = null, CancellationToken token = default)
        {
            request.Email = (request.Email ?? string.Empty).Trim().ToLowerInvariant();
            if (request.Email.Length > 254 || !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(request.Email)
                || request.Password is not { Length: >= 8 } || System.Text.Encoding.UTF8.GetByteCount(request.Password) > 72)
                throw new AuthRequestException("Kiểm tra email, họ tên, số điện thoại và mật khẩu (ít nhất 8 ký tự, tối đa 72 byte).");
            if (await IsEmailUsedAsync(request.Email)) throw new AuthRequestException("Email này đã được sử dụng.");

            var key = $"EmployerRegistration_{request.Email}";
            if (_cache.TryGetValue(key, out EmployerRegistration? previous)
                && previous is not null && DateTimeOffset.UtcNow < previous.ResendAfter)
                throw new AuthRequestException("Vui lòng đợi 60 giây trước khi yêu cầu gửi lại mã OTP.");

            await PrepareEmployerRegistrationAsync(request, license, token);
            var otp = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            var pending = new EmployerRegistration(request, _passwordHasher.HashPassword(request.Password), otp);
            request.Password = string.Empty;
            _cache.Set(key, pending, TimeSpan.FromMinutes(15));
            try
            {
                await _emailService.SendEmailWithTemplateAsync(request.Email, 1,
                    new { request.ContactName, request.CompanyName, OtpCode = otp });
            }
            catch
            {
                if (_cache.TryGetValue(key, out EmployerRegistration? current) && ReferenceEquals(current, pending))
                    _cache.Remove(key);
                throw;
            }
            return new AuthResponseDto { UserId = Guid.Empty, Email = request.Email };
        }

        private async Task PrepareEmployerRegistrationAsync(RegisterEmployerRequestDto request, Stream? license, CancellationToken token)
        {
            request.ContactName = request.ContactName?.Trim() ?? string.Empty;
            request.PhoneNumber = request.PhoneNumber?.Trim() ?? string.Empty;
            if (request.ContactName.Length is < 1 or > 120 || request.PhoneNumber.Length > 30)
                throw new AuthRequestException("Kiểm tra lại họ tên và số điện thoại của nhà tuyển dụng.");

            string companyName;
            if (request.JoinCompanyId is long existingId)
            {
                if (license is null) throw new AuthRequestException("Hãy tải giấy phép kinh doanh dạng PDF của doanh nghiệp đã chọn.");
                var company = await _context.CompanyProfiles.AsNoTracking().OpenForRecruiterRequests()
                    .Where(company => company.Id == existingId)
                    .Select(company => new { company.CompanyName, company.TaxCode }).SingleOrDefaultAsync(token)
                    ?? throw new AuthRequestException("Doanh nghiệp này chưa mở nhận yêu cầu gia nhập.");
                try { request.TaxCode = BusinessLicensePdf.ReadMatchingTaxCode(license, company.TaxCode, token); }
                catch (CompanyVerificationException exception) { throw new AuthRequestException(exception.Message); }
                companyName = company.CompanyName;
            }
            else
            {
                companyName = request.CompanyName?.Trim() ?? string.Empty;
                if (companyName.Length == 0) throw new AuthRequestException("Hãy nhập tên doanh nghiệp.");
                var taxCode = TaxCodeNormalizer.Normalize(request.TaxCode);
                if (taxCode is not null && !TaxCodeNormalizer.IsValid(taxCode))
                    throw new AuthRequestException("Mã số thuế phải gồm 10 hoặc 13 chữ số.");
                if (taxCode is not null && await _context.CompanyProfiles.AnyAsync(company => company.TaxCode == taxCode, token))
                    throw new AuthRequestException("Mã số thuế đã được đăng ký. Chọn Gia nhập doanh nghiệp nếu em là nhân viên.");
                request.TaxCode = taxCode ?? string.Empty;
            }

            request.CompanyName = companyName;
            request.TaxStatus = null;
        }

        public async Task<bool> VerifyEmployerOtpAsync(VerifyEmployerOtpRequestDto request)
        {
            var email = (request.Email ?? string.Empty).Trim().ToLowerInvariant();
            var key = $"EmployerRegistration_{email}";
            if (!_cache.TryGetValue(key, out EmployerRegistration? pending) || pending is null)
                throw new AuthRequestException("Mã OTP không chính xác hoặc đã hết hạn.");

            lock (pending)
            {
                if (pending.AttemptsRemaining <= 0 || pending.Verifying)
                    throw new AuthRequestException("Mã OTP không còn sử dụng được. Hãy yêu cầu mã mới.");
                if (pending.Otp != request.Otp)
                {
                    pending.AttemptsRemaining--;
                    throw new AuthRequestException("Mã OTP không chính xác. Bạn có tối đa 5 lần thử cho mỗi mã.");
                }
                pending.Verifying = true;
            }

            try
            {
                await CreateEmployerRegistrationAsync(pending.Request, new User
                {
                    Email = email, PasswordHash = pending.PasswordHash,
                    AccountType = AccountType.Employer, Status = UserStatus.Active
                }, issueOwnerSession: false, CancellationToken.None);
                _cache.Remove(key);
                return true;
            }
            finally
            {
                lock (pending) pending.Verifying = false;
            }
        }

        private async Task<AuthResponseDto?> CreateEmployerRegistrationAsync(RegisterEmployerRequestDto registration,
            User newUser, bool issueOwnerSession, CancellationToken token)
        {
            try
            {
                var isolation = issueOwnerSession ? System.Data.IsolationLevel.Serializable : System.Data.IsolationLevel.ReadCommitted;
                await using var transaction = await _context.Database.BeginTransactionAsync(isolation, token);
                if (await _context.Users.AnyAsync(user => user.Email.ToLower() == newUser.Email
                    || (newUser.GoogleId != null && user.GoogleId == newUser.GoogleId), token))
                    throw new AuthRequestException("Tài khoản đã được tạo. Hãy đăng nhập lại.");

                var joining = registration.JoinCompanyId.HasValue;
                CompanyProfile company;
                if (joining)
                {
                    company = await _context.CompanyProfiles.OpenForRecruiterRequests()
                        .SingleOrDefaultAsync(item => item.Id == registration.JoinCompanyId!.Value, token)
                        ?? throw new AuthRequestException("Doanh nghiệp này không còn nhận yêu cầu gia nhập.");
                    if (!TaxCodeNormalizer.IsValid(registration.TaxCode)
                        || registration.TaxCode != TaxCodeNormalizer.Normalize(company.TaxCode))
                        throw new AuthRequestException("Giấy phép cần được đối chiếu lại. Hãy tải lại tệp và gửi yêu cầu mới.");
                }
                else
                {
                    company = new CompanyProfile
                    {
                        CompanyName = registration.CompanyName, TaxCode = TaxCodeNormalizer.Normalize(registration.TaxCode),
                        Industry = registration.Industry, CompanySize = registration.CompanySize,
                        Address = $"{registration.DetailedAddress}, {registration.District}, {registration.City}",
                        Website = registration.Website, ContactEmail = newUser.Email,
                        PhoneNumber = registration.PhoneNumber, Status = "PENDING"
                    };
                }

                _context.CompanyMembers.Add(new CompanyMember
                {
                    CompanyProfile = company, User = newUser,
                    MemberRole = joining ? "RECRUITER" : "OWNER", Status = "PENDING",
                    FullName = registration.ContactName, ContactEmail = newUser.Email, ZaloNumber = registration.PhoneNumber
                });
                await _context.SaveChangesAsync(token);

                var now = DateTimeOffset.UtcNow;
                if (joining)
                {
                    var message = $"{Notification.Label(registration.ContactName)} đã gửi yêu cầu gia nhập doanh nghiệp.";
                    var delivered = await _context.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO notifications ("UserId", "Type", "Title", "Content", "TargetUrl", "IsRead", "CreatedAt")
                        SELECT DISTINCT u."Id", 'COMPANY_JOIN_REQUEST', 'Có yêu cầu gia nhập doanh nghiệp', {message},
                            '/employer/dashboard/team', FALSE, {now}
                        FROM company_members m JOIN users u ON u."Id" = m."UserId"
                        WHERE m."CompanyId" = {company.Id} AND m."MemberRole" = 'OWNER' AND m."Status" = 'ACTIVE'
                            AND u."AccountType" = 'Employer' AND u."Status" = 'Active'
                        """, token);
                    if (delivered == 0)
                        throw new AuthRequestException("Doanh nghiệp này không còn nhận yêu cầu gia nhập.");
                }
                else
                {
                    var message = $"Doanh nghiệp “{Notification.Label(company.CompanyName)}” vừa đăng ký và đang chờ xác minh.";
                    await _context.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO notifications ("UserId", "Type", "Title", "Content", "TargetUrl", "IsRead", "CreatedAt")
                        SELECT u."Id", 'COMPANY_REGISTERED', 'Có doanh nghiệp mới', {message},
                            '/admin/companies?status=PENDING', FALSE, {now}
                        FROM users u WHERE u."AccountType" = 'Admin' AND u."Status" = 'Active'
                        """, token);
                }

                var session = issueOwnerSession && !joining ? await IssueSessionAsync(newUser) : null;
                await transaction.CommitAsync(token);
                return session;
            }
            catch (DbUpdateException ex) when (DatabaseConstraintErrors.IsTaxCodeUniqueViolation(ex))
            {
                throw new AuthRequestException("Mã số thuế vừa được đăng ký. Hãy kiểm tra lại doanh nghiệp.");
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
                { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_users_Email" })
            {
                throw new AuthRequestException("Tài khoản đã được tạo. Hãy đăng nhập lại.");
            }
        }

        private sealed class EmployerRegistration(RegisterEmployerRequestDto request, string passwordHash, string otp)
        {
            public RegisterEmployerRequestDto Request { get; } = request;
            public string PasswordHash { get; } = passwordHash;
            public string Otp { get; } = otp;
            public DateTimeOffset ResendAfter { get; } = DateTimeOffset.UtcNow.AddMinutes(1);
            public int AttemptsRemaining { get; set; } = 5;
            public bool Verifying { get; set; }
        }

        public async Task<AuthResponseDto> LoginAsync(LoginRequestDto request, AccountType expectedAccountType)
        {
            var email = (request.Email ?? string.Empty).Trim();
            var user = await _context.Users
                .Include(u => u.CandidateProfile)
                .Include(u => u.AdminProfile) // Nạp sẵn AdminProfile
                .FirstOrDefaultAsync(u => u.Email == email);

            if (user is null)
            {
                var normalized = email.ToLowerInvariant();
                var matches = await _context.Users.Include(u => u.CandidateProfile).Include(u => u.AdminProfile)
                    .Where(u => u.Email.ToLower() == normalized).Take(2).ToListAsync();
                // Preserve exact lookup for any legacy case-duplicate accounts; never select one arbitrarily.
                if (matches.Count == 1) user = matches[0];
            }

            if (user == null || string.IsNullOrEmpty(user.PasswordHash))
            {
                throw new AuthRequestException("Email hoặc mật khẩu không chính xác.");
            }

            if (user.Status != UserStatus.Active)
            {
                throw new AuthRequestException("Tài khoản chưa được kích hoạt hoặc không còn hoạt động.");
            }

            bool isPasswordValid = _passwordHasher.VerifyPassword(request.Password, user.PasswordHash);
            if (!isPasswordValid)
            {
                throw new AuthRequestException("Email hoặc mật khẩu không chính xác.");
            }

            if (user.AccountType != expectedAccountType)
            {
                throw new UnauthorizedAccessException("Loại tài khoản này không thể đăng nhập tại cổng đã chọn.");
            }

            return await IssueSessionAsync(user, allowPendingPreview: true);
        }

        public async Task<AuthResponseDto?> CompleteGoogleEmployerRegistrationAsync(
            CompleteGoogleEmployerRegistrationRequestDto request, CancellationToken token, Stream? license = null)
        {
            var key = GoogleEmployerOnboardingKey(request.OnboardingToken);
            if (!_cache.TryGetValue(key, out VerifiedGoogleAccount? google) || google is null)
                throw new UnauthorizedAccessException("Phiên thiết lập đã hết hạn. Hãy đăng nhập lại bằng Google.");

            var registration = request.Registration;
            registration.Email = google.Email;
            await PrepareEmployerRegistrationAsync(registration, license, token);
            var session = await CreateEmployerRegistrationAsync(registration, new User
            {
                Email = google.Email, GoogleId = google.Subject, AccountType = AccountType.Employer, Status = UserStatus.Active
            }, issueOwnerSession: true, token);
            _cache.Remove(key);
            return session;
        }

        private static string GoogleEmployerOnboardingKey(string token) => $"GoogleEmployerOnboarding_{token}";

        public async Task<AuthResponseDto> GoogleLoginAsync(VerifiedGoogleAccount google, AccountType portal, string? linkPassword, CancellationToken token)
        {
            if (portal is not (AccountType.Candidate or AccountType.Employer)) throw new UnauthorizedAccessException();
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
            var users = _context.Users.Include(user => user.CandidateProfile);
            var linked = await users.Where(user => user.GoogleId == google.Subject).Take(2).ToListAsync(token);
            if (linked.Count > 1) throw new AuthRequestException("Liên kết Google chưa hợp lệ. Vui lòng liên hệ hỗ trợ.");
            var user = linked.SingleOrDefault();
            if (user is null)
            {
                var matches = await users.Where(item => item.Email.ToLower() == google.Email).Take(2).ToListAsync(token);
                if (matches.Count > 1) throw new AuthRequestException("Email khớp nhiều tài khoản. Vui lòng đăng nhập bằng mật khẩu.");
                user = matches.SingleOrDefault();
                if (user is null)
                {
                    if (!google.GoogleOwnsEmail)
                        throw new AuthRequestException("Hãy đăng ký bằng email và xác minh hộp thư trước khi liên kết Google.");
                    var name = string.IsNullOrWhiteSpace(google.Name) ? google.Email.Split('@')[0] : google.Name.Trim();
                    name = name[..Math.Min(name.Length, 120)];
                    if (portal == AccountType.Employer)
                    {
                        // This credential only opens company setup. It cannot authenticate dashboard requests.
                        await transaction.CommitAsync(token);
                        var onboardingToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                        _cache.Set(GoogleEmployerOnboardingKey(onboardingToken), google, TimeSpan.FromMinutes(15));
                        return new AuthResponseDto
                        {
                            AccountType = AccountType.Employer.ToString(), Email = google.Email,
                            FullName = name, EmployerOnboardingToken = onboardingToken
                        };
                    }

                    user = new User
                    {
                        Email = google.Email, AccountType = AccountType.Candidate, Status = UserStatus.Active,
                        CandidateProfile = new CandidateProfile { FullName = name, IsLookingForJob = true, RecruiterSearchEnabled = false }
                    };
                    _context.Users.Add(user);
                }
                else
                {
                    CheckGoogleAccess(user, portal);
                    await GetEmployerSessionMembershipAsync(user);
                    if (user.GoogleId != null || string.IsNullOrEmpty(user.PasswordHash))
                        throw new AuthRequestException("Không thể liên kết tài khoản Google này.");
                    if (string.IsNullOrEmpty(linkPassword)) throw new GoogleLinkRequiredException();
                    if (!_passwordHasher.VerifyPassword(linkPassword, user.PasswordHash))
                        throw new AuthRequestException("Mật khẩu CareerConnect chưa đúng.");
                }
                user.GoogleId = google.Subject;
                user.UpdatedAt = DateTimeOffset.UtcNow;
                await _context.SaveChangesAsync(token);
            }
            CheckGoogleAccess(user, portal);
            var session = await IssueSessionAsync(user, allowPendingPreview: true);
            await transaction.CommitAsync(token);
            return session;
        }

        private static void CheckGoogleAccess(User user, AccountType portal)
        {
            if (portal == AccountType.Employer && user.AccountType == AccountType.Candidate && user.Status == UserStatus.Active)
                throw new UnauthorizedAccessException("Email Google này thuộc tài khoản ứng viên. Hãy vào Cổng Ứng viên hoặc chọn email nhà tuyển dụng.");
            if (user.AccountType != portal || user.Status != UserStatus.Active)
                throw new UnauthorizedAccessException("Tài khoản chưa hoạt động hoặc không thuộc cổng đăng nhập này.");
        }

        private async Task<AuthResponseDto> IssueSessionAsync(User user, bool allowPendingPreview = false)
        {
            var employer = await GetEmployerSessionMembershipAsync(user, allowPendingPreview);
            if (employer is { MemberRole: "RECRUITER", Status: "PENDING" })
            {
                return new AuthResponseDto
                {
                    AccountType = nameof(AccountType.Employer), Email = user.Email, FullName = employer.FullName,
                    EmployerPendingCompanyName = employer.CompanyProfile.CompanyName
                };
            }

            var accessToken = _jwtTokenService.GenerateToken(user);
            var refreshToken = await CreateUserSessionAsync(user.Id);

            string fullName = user.Email.Split('@')[0];

            if (user.AccountType == AccountType.Candidate && user.CandidateProfile != null)
            {
                fullName = user.CandidateProfile.FullName;
            }
            else if (employer is { FullName.Length: > 0 })
            {
                fullName = employer.FullName;
            }
            else if (user.AccountType == AccountType.Admin && user.AdminProfile != null)
            {
                fullName = user.AdminProfile.FullName; // Lấy đúng tên của Admin
            }

            return new AuthResponseDto
            {
                UserId = user.Id,
                Email = user.Email,
                FullName = fullName,
                AccountType = user.AccountType.ToString(),
                AccessToken = accessToken,
                RefreshToken = refreshToken
            };
        }

        public async Task<bool> VerifyEmailAsync(VerifyEmailRequestDto request)
        {
            return await _candidateOtp.VerifyAsync(request, async cachedRequest =>
            {
                if (await IsEmailUsedAsync(cachedRequest.Email))
                    throw new CandidateOtpException("Email này đã được sử dụng. Vui lòng đăng nhập hoặc đổi email đăng ký.");

                var hashedPassword = _passwordHasher.HashPassword(cachedRequest.Password);
                var newUser = new User
                {
                    Email = cachedRequest.Email,
                    PasswordHash = hashedPassword,
                    AccountType = AccountType.Candidate,
                    Status = UserStatus.Active,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    CandidateProfile = new CandidateProfile
                    {
                        FullName = cachedRequest.FullName,
                        IsLookingForJob = true,
                        RecruiterSearchEnabled = false
                    }
                };

                _context.Users.Add(newUser);
                await _context.SaveChangesAsync();
                return true;
            });
        }

        private async Task<string> CreateUserSessionAsync(Guid userId)
        {
            var refreshToken = _jwtTokenService.GenerateRefreshTokenString();
            var hashedToken = _jwtTokenService.HashRefreshToken(refreshToken);

            var userSession = new UserSession
            {
                UserId = userId,
                RefreshTokenHash = hashedToken,
                ExpiresAt = DateTime.UtcNow.AddDays(7),
                CreatedAt = DateTime.UtcNow
            };

            _context.UserSessions.Add(userSession);
            await _context.SaveChangesAsync();

            return refreshToken;
        }

        private async Task<CompanyMember?> GetEmployerSessionMembershipAsync(User user, bool allowPendingPreview = false)
        {
            if (user.AccountType != AccountType.Employer) return null;
            var member = await _context.CompanyMembers.AsNoTracking().ForEmployerProfile(user.Id)
                .Include(item => item.CompanyProfile).FirstOrDefaultAsync();

            if (allowPendingPreview && member is { MemberRole: "RECRUITER", Status: "PENDING", CompanyProfile.Status: "ACTIVE" }
                && !string.IsNullOrWhiteSpace(member.CompanyProfile.LicensePdfUrl))
                return member;

            var denial = CompanyMembershipSelection.EmployerPortalDenial(member);
            if (denial is not null) throw new UnauthorizedAccessException(denial);
            return member;
        }

        public async Task<AuthResponseDto> RefreshTokenAsync(RefreshTokenRequestDto request)
        {
            if (string.IsNullOrWhiteSpace(request?.RefreshToken))
            {
                throw new UnauthorizedAccessException("Refresh token không hợp lệ hoặc đã hết hạn.");
            }

            var hashedToken = _jwtTokenService.HashRefreshToken(request.RefreshToken);

            var session = await _context.UserSessions
                .Include(s => s.User)
                .FirstOrDefaultAsync(s => s.RefreshTokenHash == hashedToken && s.RevokedAt == null && s.ExpiresAt > DateTime.UtcNow);

            if (session == null)
            {
                throw new UnauthorizedAccessException("Refresh token không hợp lệ hoặc đã hết hạn.");
            }

            if (session.User.Status != UserStatus.Active)
            {
                throw new UnauthorizedAccessException("Tài khoản không còn hoạt động. Vui lòng liên hệ quản trị viên.");
            }

            await GetEmployerSessionMembershipAsync(session.User);
            var newAccessToken = _jwtTokenService.GenerateToken(session.User);

            return new AuthResponseDto
            {
                UserId = session.User.Id,
                Email = session.User.Email,
                AccountType = session.User.AccountType.ToString(),
                AccessToken = newAccessToken,
                RefreshToken = request.RefreshToken
            };
        }
    }
}
