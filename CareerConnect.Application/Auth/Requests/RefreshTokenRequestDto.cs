namespace CareerConnect.Application.Auth.Requests
{
    public class RefreshTokenRequestDto
    {
        [System.ComponentModel.DataAnnotations.Required(ErrorMessage = "Vui lòng cung cấp refresh token.")]
        public string RefreshToken { get; set; } = string.Empty;
    }
}
