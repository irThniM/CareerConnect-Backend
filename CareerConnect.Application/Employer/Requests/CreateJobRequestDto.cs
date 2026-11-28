namespace CareerConnect.Application.Employer.Requests
{
    using System.ComponentModel.DataAnnotations;

    public class CreateJobRequestDto : IValidatableObject
    {
        [Required(ErrorMessage = "Vui lòng nhập tiêu đề tuyển dụng.")]
        [StringLength(120, MinimumLength = 10, ErrorMessage = "Tiêu đề cần từ 10 đến 120 ký tự.")]
        public string Title { get; set; } = string.Empty;
        [Required(ErrorMessage = "Vui lòng nhập vị trí chuyên môn.")]
        [MinLength(2, ErrorMessage = "Vị trí chuyên môn cần ít nhất 2 ký tự.")]
        public string Position { get; set; } = string.Empty;
        [Required(ErrorMessage = "Vui lòng chọn danh mục tuyển dụng.")]
        public long? CategoryId { get; set; }
        public DateTime? ApplicationDeadline { get; set; }
        // Response metadata for the edit form; publishing/editing never trusts this value.
        public string? PublicationStatus { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn loại công việc.")]
        [RegularExpression("^(FULL_TIME|PART_TIME|INTERN|CONTRACT)$", ErrorMessage = "Loại công việc không hợp lệ.")]
        public string EmploymentType { get; set; } = string.Empty;
        [Required(ErrorMessage = "Vui lòng chọn hình thức làm việc.")]
        [RegularExpression("^(ONSITE|HYBRID|REMOTE)$", ErrorMessage = "Hình thức làm việc không hợp lệ.")]
        public string WorkMode { get; set; } = string.Empty;
        [Range(1, 99, ErrorMessage = "Số lượng tuyển cần từ 1 đến 99 người.")]
        public int Quantity { get; set; } = 1;
        [Range(typeof(decimal), "0", "300000000", ErrorMessage = "Lương tối thiểu cần từ 0 đến 300 triệu VNĐ/tháng.")]
        public decimal? SalaryMin { get; set; }
        [Range(typeof(decimal), "0", "300000000", ErrorMessage = "Lương tối đa cần từ 0 đến 300 triệu VNĐ/tháng.")]
        public decimal? SalaryMax { get; set; }
        public bool IsSalaryNegotiable { get; set; } = false;
        public string? ExperienceRequired { get; set; }
        public string? EducationRequired { get; set; }
        [Required(ErrorMessage = "Vui lòng nhập địa điểm làm việc.")]
        [MinLength(5, ErrorMessage = "Địa điểm làm việc cần ít nhất 5 ký tự.")]
        public string? Location { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập mô tả công việc.")]
        [MinLength(50, ErrorMessage = "Mô tả công việc cần ít nhất 50 ký tự.")]
        public string JobDescription { get; set; } = string.Empty;
        [Required(ErrorMessage = "Vui lòng nhập yêu cầu công việc.")]
        [MinLength(50, ErrorMessage = "Yêu cầu công việc cần ít nhất 50 ký tự.")]
        public string JobRequirements { get; set; } = string.Empty;
        public string? JobBenefits { get; set; }

        public List<long> RequiredSkillIds { get; set; } = new();

        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            if (CategoryId is <= 0)
                yield return new ValidationResult("Vui lòng chọn danh mục tuyển dụng hợp lệ.", [nameof(CategoryId)]);
            if (IsSalaryNegotiable) yield break;
            if (SalaryMin is null)
                yield return new ValidationResult("Nhập lương tối thiểu hoặc chọn thỏa thuận.", [nameof(SalaryMin)]);
            if (SalaryMax is null)
                yield return new ValidationResult("Nhập lương tối đa hoặc chọn thỏa thuận.", [nameof(SalaryMax)]);
            if (SalaryMin.HasValue && SalaryMax.HasValue && SalaryMin > SalaryMax)
                yield return new ValidationResult("Lương tối đa phải lớn hơn hoặc bằng lương tối thiểu.", [nameof(SalaryMax)]);
        }
    }
}
