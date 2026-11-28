# Khung nhập hồ sơ và avatar từ CV

**Tài liệu lịch sử.** [Luồng đọc CV đang chạy](../README.md#run-locally)

Ngày: 07/11/2026. Trạng thái: **khung dự kiến, chưa được kích hoạt**.

**Cập nhật 08/11/2026:** luồng thực tế đã được triển khai riêng bằng
`QwenResumeProcessingService`, `CandidateAvatarController` và phần tích hợp vào
`CandidateProfileController`. Xem [tài liệu hiện hành](RESUME-QWEN-AVATAR.md).
Các lớp `PlannedResumeDraftAnalyzer`/`PlannedResumePortraitExtractor` trong tài liệu
lịch sử này vẫn là contract dự kiến, không phải implementation đang đăng ký.

## Phạm vi lượt này

Chuẩn bị contract cho local AI phân tích CV và tìm ảnh chân dung để cập nhật avatar. Không triển khai lời gọi Ollama, không đọc/cắt ảnh thật, không upload avatar, không ghi hồ sơ/DB. Không thêm endpoint, không đăng ký các service dự kiến vào DI và không thay IResumeProcessingService đang chạy.

Không cài package, tải model, tạo/chạy migration, chạy API host hoặc gọi dịch vụ ngoài. Các options mới mặc định tắt và chưa bind vào cấu hình ứng dụng; bật giá trị trong options không biến implementation dự kiến thành chức năng thật.

## Các phần chuẩn bị

- `CareerConnect.Application/Candidates/ResumeImport`: bản nháp phân tích có dữ liệu đề xuất, nguồn CV/trang, bằng chứng, cảnh báo và ngữ cảnh khi áp dụng; contract trích ảnh chân dung; các giới hạn/cờ cho bước triển khai sau.
- `CareerConnect.Infrastructure/Ai/ResumeImport`: implementation dự kiến trả trạng thái Disabled rõ ràng. Không trả dữ liệu mẫu hoặc giả thành công, không tự gọi model.
- Frontend có module dự kiến tại `src/features/resume-import`: kiểu dữ liệu và bản xem trước chưa được gắn route/trang hồ sơ/API.
- Điểm tiếp tục tổng hợp: `D:\Projects\CAREERCONNECT_TIEP_TUC_CV_AVATAR.md`.

Các kiểu C# và TypeScript là contract nội bộ dự kiến, chưa phải payload HTTP được nghiệm thu. Khi mở API cần thống nhất serializer, enum/string, tên trường, loại timestamp, trường nullable, candidate ID và revision ở hai phía. Không tự nối fetch vào các endpoint chưa tồn tại.

## Điểm nối sau này

### Phân tích CV

`CandidateProfileController.UploadMyResume` và `ReprocessMyResume` hiện gọi `IResumeProcessingService.ProcessAsync`, nhận `ResumeProcessingResult`, sau đó áp dụng vào hồ sơ. Luồng mới cần lấy bản nháp, kiểm chứng rồi map về dữ liệu cho phép lưu; không chuyển output LLM thẳng vào `ApplyResumeProcessingResultAsync`.

Giữ `ResumeProcessingService` làm đường xử lý hiện tại/fallback. PDF có text và DOCX thông thường tiếp tục có thể lấy chữ trực tiếp. Phân tích scan/ảnh qua model vision là một implementation khác, cần thử nghiệm riêng trước khi bật. Interface `IMultimodalResumeAnalysisService` cũ hiện cũng chỉ là khung; khi thực hiện phải chọn cách dùng chung hoặc adapter, tránh triển khai hai pipeline chồng nhau.

Đầu ra cần phân biệt trường không có bằng chứng, OCR không rõ, dữ liệu mâu thuẫn và trường hợp không hỗ trợ. Không lấy warning/confidence do model tự khai làm bằng chứng đúng. Kiểm kỹ năng/ngôn ngữ theo danh mục và các mốc thời gian bằng backend; cấp ngày đối chiếu thay vì cho model đoán ngày hiện tại.

### Ảnh chân dung

Contract cần hỗ trợ nguồn ảnh nhúng PDF, ảnh DOCX và vùng cắt từ trang scan; có thông tin trang/vùng/provenance. Vùng cắt phải được kiểm trong kích thước trang, không tin tọa độ từ client. Đừng gắn tọa độ của CV mẫu vào xử lý chung.

Một ảnh chân dung đủ điều kiện có thể áp dụng tự động theo chính sách đã chốt; không có ảnh thì giữ ảnh cũ, nhiều ảnh hoặc chưa rõ thì cần chọn. Chưa có bộ phát hiện/đánh giá ảnh đủ điều kiện trong khung này.

`CandidateProfile.AvatarUrl` đã tồn tại nhưng hiện chưa có luồng ghi từ CV và response hiện hành chưa trả trường này. Khi triển khai cần storage ảnh riêng, quyền đọc preview, giới hạn ảnh, lifecycle ảnh tạm và rollback; chỉ cập nhật AvatarUrl sau khi lưu ảnh thành công. Không lấy URL do model sinh để tải về/lưu vào hồ sơ.

## Quyền và tính nhất quán cần thực hiện

- Chủ hồ sơ lấy từ phiên xác thực, không tin owner ID của request body.
- Kết quả áp dụng phải gắn với đúng CV/revision và profile version; CV mới, logout/đổi tài khoản hoặc chỉnh sửa thủ công phải làm kết quả cũ mất hiệu lực.
- Kết quả chỉ là bản nháp, không tự đổi email đăng nhập/xác thực email.
- Không tự tạo Skill toàn hệ thống từ chuỗi model trả về. Hiện code apply có hành vi này nên phải xử lý trước khi nối LLM.
- Không ghi đè nội dung người dùng đã sửa khi reprocess. Cần dữ liệu provenance/merge policy thực tế, không chỉ dựa vào comment trong contract.
- CV/ảnh/model lỗi phải giữ dữ liệu đang tốt. Lưu ảnh mới → kiểm phiên bản/quyền → ghi DB → dọn ảnh cũ sau thành công; rollback ảnh mới khi ghi DB thất bại.
- Snapshot CV trong hồ sơ ứng tuyển giữ nguyên.

Các ràng buộc này được biểu diễn/ghi chú ở khung để không quên khi làm tiếp; chưa có enforcement qua endpoint/service apply vì các phần đó chưa được tạo.

## Embedding và dữ liệu hiện hành

Giữ `IGeminiService`, Gemini embedding, vector 3072, pgvector/cosine và migrations hiện tại. Khi dữ liệu hồ sơ hợp lệ thay đổi, `RefreshNormalizedProfileText` vẫn có thể vô hiệu vector và tạo lại qua Gemini như hiện hành. Local analysis không biến toàn hệ thống thành offline; storage và embedding hiện vẫn dùng dịch vụ ngoài.

Không đưa toàn bộ entity dự kiến vào DbContext. JSONB `resumes.StructuredData` hiện có có thể dùng cho dữ liệu CV, nhưng storage cho draft/provenance/revision cần được quyết định khi triển khai thật; khung chưa tạo schema lưu trữ mới.

## Điều kiện để bật ở lượt sau

1. Implement và kiểm chứng local analyzer; cấu hình model đã xác minh, không tự tải model khi request.
2. Implement extract/render/detect/crop portrait cùng giới hạn file/page/pixel và thử nhiều bố cục.
3. Tạo draft/apply/storage lifecycle và kiểm owner/revision; kết quả model phải qua validation.
4. Thống nhất HTTP DTO/route, đăng ký DI có chủ đích và sửa response/profile UI để hiển thị avatar.
5. Kiểm tra CV text/DOCX/scan, danh mục kỹ năng/ngôn ngữ, no/multiple portrait, manual edits, stale response, timeout/JSON lỗi, storage/DB rollback và snapshot CV.
6. Chạy build/tests rồi mới mở luồng mới. Không diễn giải việc khung build được là tính năng đã hoàn thiện.

## Kiểm tra offline

```powershell
dotnet build CareerConnect-Backend.slnx --no-restore -p:NuGetAudit=false -p:MSBuildEnableWorkloadResolver=false -m:1 -nodeReuse:false
dotnet build tests/CareerConnect.Auth.RegressionTests/CareerConnect.Auth.RegressionTests.csproj --no-restore -p:NuGetAudit=false -p:MSBuildEnableWorkloadResolver=false -m:1 -nodeReuse:false
dotnet tests/CareerConnect.Auth.RegressionTests/bin/Debug/net8.0/CareerConnect.Auth.RegressionTests.dll
```

Các kiểm tra hồi quy hiện hành không nghiệm thu AI/ảnh mới vì chưa có implementation thật. Không chạy API host trong bước này do host seed database lúc khởi động.

Kết quả sau khi dựng khung: solution và regression project build thành công; regression runner chạy qua. Solution còn hai cảnh báo CA1416 cũ ở PDFtoImage, không có lỗi build. Frontend build và 70/70 test qua, lint còn 12 cảnh báo cũ. Đã kiểm tra khung không được gọi từ controller/DI/routes/profile đang hoạt động.
