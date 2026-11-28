using CareerConnect.Application.Auth.Requests;
using CareerConnect.Application.Auth.Responses;
using CareerConnect.Application.Auth.Services;
using CareerConnect.Application.Auth.Exceptions;
using CareerConnect.Domain.Enums;
using CareerConnect.Infrastructure.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CareerConnect.Api.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController : ControllerBase
    {
        private const int MaxJoinLicenseBytes = 10 * 1024 * 1024;
        private readonly IAuthService _authService;

        public AuthController(IAuthService authService)
        {
            _authService = authService;
        }

        [HttpPost("register/candidate")]
        public async Task<ActionResult<AuthResponseDto>> RegisterCandidate([FromBody] RegisterCandidateRequestDto request)
        {
            try
            {
                var result = await _authService.RegisterCandidateAsync(request);
                return Ok(result);
            }
            catch (CandidateOtpException ex)
            {
                return CandidateOtpError(ex);
            }
            catch (Exception)
            {
                return StatusCode(503, new { message = "Chưa thể gửi mã xác thực. Vui lòng thử lại sau." });
            }
        }

        [HttpPost("candidate-otp/resend")]
        public async Task<IActionResult> ResendCandidateOtp([FromBody] ResendCandidateOtpRequestDto request)
        {
            try { return Ok(await _authService.ResendCandidateOtpAsync(request)); }
            catch (CandidateOtpException ex) { return CandidateOtpError(ex); }
            catch (Exception) { return StatusCode(503, new { message = "Chưa thể gửi lại mã. Vui lòng thử lại sau." }); }
        }

        [HttpPost("candidate-otp/change-email")]
        public async Task<IActionResult> ChangeCandidateRegistrationEmail([FromBody] ChangeCandidateRegistrationEmailRequestDto request)
        {
            try { return Ok(await _authService.ChangeCandidateRegistrationEmailAsync(request)); }
            catch (CandidateOtpException ex) { return CandidateOtpError(ex); }
            catch (Exception) { return StatusCode(503, new { message = "Chưa thể gửi mã đến email mới. Email hiện tại được giữ nguyên." }); }
        }

        private ObjectResult CandidateOtpError(CandidateOtpException exception) =>
            StatusCode(exception.RetryAfterSeconds > 0 ? 429 : 400,
                new { message = exception.Message, retryAfterSeconds = exception.RetryAfterSeconds });

        [HttpPost("register/employer")]
        public Task<IActionResult> RegisterEmployer([FromBody] RegisterEmployerRequestDto request, CancellationToken token = default) =>
            RegisterEmployerCore(request, null, token);

        [HttpPost("register/employer/join")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(MaxJoinLicenseBytes + 64 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxJoinLicenseBytes + 64 * 1024)]
        public async Task<IActionResult> RegisterEmployerWithLicense([FromForm] RegisterEmployerRequestDto request,
            IFormFile? license, CancellationToken token)
        {
            if (JoinLicenseError(request.JoinCompanyId, license) is { } error) return BadRequest(new { message = error });
            using var stream = license!.OpenReadStream();
            return await RegisterEmployerCore(request, stream, token);
        }

        private async Task<IActionResult> RegisterEmployerCore(RegisterEmployerRequestDto request, Stream? license, CancellationToken token)
        {
            try
            {
                await _authService.RegisterEmployerAsync(request, license, token);
                return Ok(new { message = "Đã gửi mã OTP. Vui lòng kiểm tra email." });
            }
            catch (AuthRequestException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (Exception)
            {
                return StatusCode(503, new { message = "Chưa thể đăng ký doanh nghiệp. Vui lòng thử lại sau." });
            }
        }


        [HttpPost("verify-otp/employer")]
        public async Task<IActionResult> VerifyEmployerOtp([FromBody] VerifyEmployerOtpRequestDto request)
        {
            try
            {
                // Truyền thẳng cục request DTO vào Service
                await _authService.VerifyEmployerOtpAsync(request);
                return Ok(new { message = "Xác thực thành công! Tài khoản đang chờ duyệt." });
            }
            catch (AuthRequestException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (Exception)
            {
                return StatusCode(503, new { message = "Chưa thể xác thực doanh nghiệp. Vui lòng thử lại sau." });
            }
        }

        [HttpGet("google/config")]
        public IActionResult GoogleConfig([FromServices] CareerConnect.Api.Auth.GoogleSignInVerifier verifier) =>
            Ok(new { clientId = verifier.ClientId });

        [HttpPost("login/{portal:regex(^(candidate|employer)$)}/google")]
        public async Task<ActionResult<AuthResponseDto>> GoogleLogin(string portal, [FromBody] GoogleLoginRequestDto request,
            [FromServices] CareerConnect.Api.Auth.GoogleSignInVerifier verifier, CancellationToken token)
        {
            try
            {
                var google = await verifier.VerifyAsync(request.Credential, token);
                var role = string.Equals(portal, "candidate", StringComparison.OrdinalIgnoreCase) ? AccountType.Candidate : AccountType.Employer;
                return Ok(await _authService.GoogleLoginAsync(google, role, request.LinkPassword, token));
            }
            catch (GoogleLinkRequiredException)
            {
                return Conflict(new { code = "google_link_required", message = "Nhập mật khẩu CareerConnect để liên kết tài khoản Google." });
            }
            catch (Microsoft.IdentityModel.Tokens.SecurityTokenException)
            {
                return Unauthorized(new { message = "Google chưa xác nhận được phiên này. Hãy chọn lại tài khoản." });
            }
            catch (UnauthorizedAccessException ex) { return StatusCode(403, new { message = ex.Message }); }
            catch (AuthRequestException ex) { return BadRequest(new { message = ex.Message }); }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                return StatusCode(503, new { message = "Chưa thể đăng nhập bằng Google. Vui lòng thử lại." });
            }
        }

        [HttpPost("register/employer/google")]
        public Task<ActionResult<AuthResponseDto>> CompleteGoogleEmployerRegistration(
            CompleteGoogleEmployerRegistrationRequestDto request, CancellationToken token) =>
            CompleteGoogleEmployerRegistrationCore(request, null, token);

        [HttpPost("register/employer/google/join")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(MaxJoinLicenseBytes + 64 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxJoinLicenseBytes + 64 * 1024)]
        public async Task<ActionResult<AuthResponseDto>> CompleteGoogleEmployerRegistrationWithLicense(
            [FromForm] RegisterEmployerRequestDto registration, [FromForm] string onboardingToken, IFormFile? license,
            CancellationToken token)
        {
            if (JoinLicenseError(registration.JoinCompanyId, license) is { } error) return BadRequest(new { message = error });
            if (onboardingToken.Length != 64)
                return Unauthorized(new { message = "Phiên thiết lập đã hết hạn. Hãy đăng nhập lại bằng Google." });
            using var stream = license!.OpenReadStream();
            return await CompleteGoogleEmployerRegistrationCore(new(onboardingToken, registration), stream, token);
        }

        private static string? JoinLicenseError(long? companyId, IFormFile? license)
        {
            if (companyId is null or <= 0) return "Hãy chọn doanh nghiệp muốn gia nhập.";
            if (license is null or { Length: 0 }) return "Hãy tải giấy phép kinh doanh dạng PDF của doanh nghiệp đã chọn.";
            if (license.Length > MaxJoinLicenseBytes) return "Giấy phép kinh doanh không được vượt quá 10 MB.";
            return string.Equals(license.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase)
                ? null : "Chỉ chấp nhận giấy phép kinh doanh dạng PDF.";
        }

        private async Task<ActionResult<AuthResponseDto>> CompleteGoogleEmployerRegistrationCore(
            CompleteGoogleEmployerRegistrationRequestDto request, Stream? license, CancellationToken token)
        {
            try
            {
                var session = await _authService.CompleteGoogleEmployerRegistrationAsync(request, token, license);
                return session is null ? NoContent() : Ok(session);
            }
            catch (AuthRequestException ex) { return BadRequest(new { message = ex.Message }); }
            catch (UnauthorizedAccessException ex) { return Unauthorized(new { message = ex.Message }); }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                return StatusCode(503, new { message = "Chưa thể đăng ký doanh nghiệp. Vui lòng thử lại sau." });
            }
        }

        [HttpPost("login/candidate")]
        public async Task<ActionResult<AuthResponseDto>> CandidateLogin([FromBody] LoginRequestDto request)
        {
            return await LoginForAccountType(request, AccountType.Candidate);
        }

        [HttpPost("login/employer")]
        public async Task<ActionResult<AuthResponseDto>> EmployerLogin([FromBody] LoginRequestDto request)
        {
            return await LoginForAccountType(request, AccountType.Employer);
        }

        [HttpPost("login/admin")]
        public async Task<ActionResult<AuthResponseDto>> AdminLogin([FromBody] LoginRequestDto request)
        {
            return await LoginForAccountType(request, AccountType.Admin);
        }

        private async Task<ActionResult<AuthResponseDto>> LoginForAccountType(
            LoginRequestDto request,
            AccountType expectedAccountType)
        {
            try
            {
                var result = await _authService.LoginAsync(request, expectedAccountType);
                return Ok(result);
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
            }
            catch (AuthRequestException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (Exception)
            {
                return StatusCode(503, new { message = "Chưa thể đăng nhập. Vui lòng thử lại sau." });
            }
        }

        [HttpPost("verify-email")]
        public async Task<IActionResult> VerifyEmail([FromBody] VerifyEmailRequestDto request)
        {
            try
            {
                // Truyền thẳng cục request DTO vào Service
                await _authService.VerifyEmailAsync(request);
                return Ok(new { message = "Kích hoạt tài khoản thành công!" });
            }
            catch (CandidateOtpException ex)
            {
                return CandidateOtpError(ex);
            }
            catch (Exception)
            {
                return StatusCode(503, new { message = "Chưa thể hoàn tất xác thực. Vui lòng thử lại sau." });
            }
        }

        [HttpPost("refresh-token")]
        public async Task<ActionResult<AuthResponseDto>> RefreshToken([FromBody] RefreshTokenRequestDto request)
        {
            try
            {
                var result = await _authService.RefreshTokenAsync(request);
                return Ok(result);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(new { message = ex.Message });
            }
            catch (Exception)
            {
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { message = "Tạm thời chưa thể làm mới phiên đăng nhập. Vui lòng thử lại sau." });
            }
        }
    }
}
