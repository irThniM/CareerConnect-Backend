namespace CareerConnect.Application.Auth.Requests
{
    public class RegisterCandidateRequestDto
    {
        [System.ComponentModel.DataAnnotations.Required, System.ComponentModel.DataAnnotations.EmailAddress]
        public string Email { get; set; } = string.Empty;
        [System.ComponentModel.DataAnnotations.Required]
        public string Password { get; set; } = string.Empty;

        // Thuộc tính này sẽ được dùng để tạo bản ghi bên bảng candidate_profiles[cite: 1]
        [System.ComponentModel.DataAnnotations.Required]
        public string FullName { get; set; } = string.Empty;
    }
}
