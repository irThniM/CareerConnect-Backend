# Phân tích CV bằng Qwen và cập nhật avatar

**Tài liệu lịch sử.** Backend hiện đọc PDF/DOCX trực tiếp và dùng Tesseract cho trang scan. [Cấu hình hiện tại](../README.md#run-locally)

Ngày triển khai: 08/11/2026. Tài liệu này thay cho trạng thái chỉ có khung trong RESUME-IMPORT-SCAFFOLD.md; ghi nhận kiểm chứng thực tế được cập nhật cuối tài liệu.

## Hành vi

- Upload PDF/DOCX → đọc nội dung bằng Qwen local → kiểm tra dữ liệu → cập nhật hồ sơ và các mục CV phù hợp.
- PDF/DOCX có lớp chữ dùng model văn bản; trang scan dùng model vision. Không dùng Gemini để đọc CV; Gemini embedding vẫn giữ nguyên.
- Ảnh trang PDF và ảnh nhúng DOCX được tìm khuôn mặt bằng YuNet/ONNX Runtime chạy CPU tại máy. Chỉ tìm được đúng một khuôn mặt rõ thì cắt vùng đầu/vai và lưu avatar trên Cloudinary. Không tin tọa độ chân dung do Qwen 2B đề xuất. Không có ảnh, nhiều khuôn mặt hoặc ảnh chưa rõ thì giữ avatar cũ và trả cảnh báo.
- Ứng viên cũng có thể tải ảnh riêng từ máy lên hoặc xóa avatar, không cần tải CV.
- Email đọc trong CV không thay email đăng nhập. Thông tin thiếu không được bổ sung bằng suy đoán. Kỹ năng chỉ được liên kết với danh mục đang hoạt động.
- Xử lý lại CV giữ các giá trị người dùng đã sửa khi có thể đối chiếu nguồn nhập trước; không tự ghi đè avatar tải thủ công. Các kiểm tra phiên bản chặn kết quả xử lý cũ áp dụng lên hồ sơ đã thay đổi.

## Chạy local

Ollama phải chạy trên máy mà backend có thể truy cập. Cài đúng hai tên model:

```powershell
ollama pull qwen3:4b-instruct
ollama pull qwen3-vl:2b-instruct
ollama list
```

Không thay bằng `qwen3-vl:2b`: tên mặc định đã trỏ đến bản Thinking trong lần thử trước. Backend không tự tải model khi có request. Model Instruct được chỉ định rõ để tránh suy luận dài không cần thiết.

Nếu đã có model trong `ollama list` thì không cần tải lại. Khi hoàn tất cài đặt, mở Ollama rồi chạy backend theo README. Upload ảnh đại diện riêng chỉ cần cấu hình Cloudinary, không phụ thuộc Ollama.

Bộ tìm khuôn mặt đi kèm mã nguồn và được chép vào thư mục build/publish, không tải model lúc upload CV. Thông tin nguồn, giấy phép và checksum nằm cạnh file model trong `CareerConnect.Infrastructure/Ai/ResumeImport/Models`. Đây là bộ phát hiện khuôn mặt để cắt ảnh, không xác minh danh tính ứng viên. Nếu thiếu asset/runtime thì nội dung CV vẫn được phân tích và avatar hiện tại được giữ lại kèm cảnh báo.

Asset YuNet khoảng 230 KB; thư viện chạy CPU ONNX Runtime 1.31.1 là phụ thuộc riêng, gói NuGet đa nền tảng tải khoảng 160 MB. Hai phần này dùng lại sau khi cài, không tải theo từng CV.

## Cấu hình

Defaults của `OllamaResumeOptions` dùng localhost và các model ở trên. File `CareerConnect.Api/appsettings.Ollama.example.json` là bản tham khảo không chứa secret; ASP.NET không tự nạp file example. Nếu cần đổi cấu hình, chép section OllamaResume sang cấu hình local hoặc dùng biến môi trường, ví dụ `OllamaResume__BaseUrl`.

`AllowLegacyFallback=false` giúp lỗi kết nối/model được hiển thị rõ, thay vì âm thầm trả kết quả parser cũ như thể Qwen đã phân tích thành công. Có thể bật fallback có chủ đích; kết quả phải có cảnh báo nêu phương pháp được dùng.

Một request inference tại một thời điểm giúp hạn chế bộ nhớ trên máy VRAM 4 GB; model được yêu cầu giải phóng sau lời gọi. CV nhiều trang vẫn có thể mất thời gian. Giới hạn trang, ảnh, timeout, context và đầu ra được cấu hình trong OllamaResume.

Backend ở container/hosting không truy cập Ollama trên laptop bằng localhost. Cần đặt BaseUrl đến một dịch vụ inference mà backend thực sự truy cập được; không công khai cổng Ollama tùy tiện. Đây không phải thay đổi hosting tự động trong lượt triển khai.

## Cloudinary

Dùng section CloudinarySettings hiện hành: CloudName, ApiKey, ApiSecret. Không đưa khóa vào frontend hay commit khóa mới trong ví dụ.

Avatar là ảnh phục vụ hiển thị hồ sơ; CV tiếp tục dùng storage file authenticated như trước. Avatar có public ID riêng theo chủ hồ sơ và mỗi lần upload. Ảnh được giải mã, kiểm kích thước, xoay theo orientation và chuẩn hóa PNG; không dùng URL do trình duyệt hoặc model tự sinh để yêu cầu server tải ảnh.

Không thêm cột DB cho public ID: dọn ảnh cũ chỉ khi URL khớp chặt Cloudinary cloud/folder/profile được quản lý. Không xóa một asset khác chỉ vì URL nằm trong trường avatar. Việc thay/xóa có kiểm phiên bản hồ sơ; ảnh mới được dọn khi cập nhật DB thất bại, ảnh cũ chỉ dọn sau thành công.

## API ảnh đại diện

- `POST /api/CandidateProfile/me/avatar`: tài khoản Candidate, multipart field `file`, PNG/JPG/WebP, tối đa 5 MB. Kiểm nội dung thật và kích thước ảnh ở server.
- `DELETE /api/CandidateProfile/me/avatar`: tài khoản Candidate, xóa avatar đang thuộc hồ sơ.
- Thành công trả `{ avatarUrl, updatedAt }`; đây là response một phần, không phải toàn bộ CandidateProfile.
- Hai endpoint avatar yêu cầu header `X-Profile-Updated-At` lấy nguyên từ response hồ sơ mới nhất. Hồ sơ thay đổi sẽ trả 409 trước khi ghi; frontend cũng gửi header này trên các thao tác CV/hồ sơ hiện hành để tránh ghi đè từ tab cũ.
- Response hồ sơ/CV bổ sung `avatarUrl`, `portfolioUrl`; response CV có danh sách warnings để giao diện hiển thị điều cần rà soát.
- Không có migration mới chỉ để bật AvatarUrl vì trường này đã có trong entity/schema hiện hành.

## Những điều không nên suy ra từ kết quả model

JSON đúng cấu trúc không chứng minh nội dung CV đúng. Hệ thống giới hạn và đối chiếu các trường với nguồn; người dùng vẫn cần rà soát thông tin sau upload. Vùng chân dung được kiểm trong trang và chỉ nhận trường hợp một chân dung rõ, không phải nhận diện danh tính người trong ảnh.

Không ảnh, nhiều chân dung hoặc ảnh chưa đủ rõ sẽ giữ avatar cũ. Có thể dùng nút tải ảnh riêng để thay ảnh mong muốn. Không dùng tọa độ cắt cố định của CV mẫu cho các CV khác.

## Kiểm tra

Offline regression suite không gọi dịch vụ ngoài. Chỉ manual smoke flag mới gọi Ollama thật:

```powershell
dotnet build tests/CareerConnect.Auth.RegressionTests/CareerConnect.Auth.RegressionTests.csproj --no-restore -p:NuGetAudit=false -m:1
dotnet tests/CareerConnect.Auth.RegressionTests/bin/Debug/net8.0/CareerConnect.Auth.RegressionTests.dll
dotnet tests/CareerConnect.Auth.RegressionTests/bin/Debug/net8.0/CareerConnect.Auth.RegressionTests.dll --resume-local-smoke "D:\duong-dan\cv.pdf" "D:\thu-muc-ket-qua"
```

Manual CV smoke dùng chính service đang được đăng ký, không khởi động API host, không seed hoặc ghi Neon và không upload CV/avatar lên Cloudinary. Nó lưu JSON kết quả và ảnh chân dung nếu tìm được vào thư mục chỉ định.

Kiểm tra Cloudinary riêng (có upload một ảnh màu giả lập, tải kiểm tra rồi xóa ngay; không đụng hồ sơ thật):

```powershell
dotnet tests/CareerConnect.Auth.RegressionTests/bin/Debug/net8.0/CareerConnect.Auth.RegressionTests.dll --avatar-cloudinary-smoke "D:\Projects\Backend\CareerConnect-Backend\CareerConnect.Api" "D:\thu-muc-ket-qua"
```

Kiểm tra này nạp cấu hình API local, không in credentials và không chạy trong bộ test offline.

Kiểm tra riêng bộ tìm khuôn mặt bằng ảnh trang CV có một chân dung rõ:

```powershell
dotnet tests/CareerConnect.Auth.RegressionTests/bin/Debug/net8.0/CareerConnect.Auth.RegressionTests.dll --resume-face-smoke "D:\duong-dan\trang-cv.png" "D:\thu-muc-ket-qua"
```

Phép thử lưu ảnh cắt tự động, kiểm thêm trường hợp hai bản sao ảnh và cấu trúc model; không gọi Ollama, Cloudinary hay DB. Bộ hồi quy offline cũng kiểm ảnh trắng, ảnh hỏng và hủy xử lý bằng model đi kèm.

Khi nghiệm thu đầy đủ qua trình duyệt cần thử upload CV, sửa tay rồi reprocess, tải avatar riêng, xóa avatar, CV không ảnh/nhiều ảnh, model tắt, file hỏng/quá cỡ, thay hồ sơ khi request đang chạy, lỗi storage và khôi phục ảnh cũ. Giữ nguyên khả năng tải CV snapshot đã nộp trước đó.

## Kết quả kiểm chứng lượt triển khai

- Backend build thành công; 226 kiểm tra hồi quy qua, gồm kiểm dữ liệu Qwen, quyền/version avatar, rollback/dọn ảnh, giữ chỉnh sửa thủ công, lọc dự án bị chép trùng vào kinh nghiệm và model khuôn mặt đi kèm.
- Frontend build thành công; 80/80 test qua. Lint không có lỗi; các cảnh báo toàn dự án có từ trước được giữ nguyên.
- Cloudinary thật: tải một ảnh màu giả lập, lấy ảnh và xóa thành công trong 3,4 giây; không thay dữ liệu ứng viên.
- YuNet thật trên ảnh trang 1 CV mẫu: một khuôn mặt, ảnh cắt đã mở kiểm tra; 0,379 giây. Ảnh ghép hai bản sao phát hiện hai khuôn mặt và không trả avatar. Model/license/provenance đã được kiểm có trong output API và regression project.
- Lượt CV tích hợp cuối với `CV_Ngô_Minh_Trí.pdf`: 83,96 giây; tên, điện thoại, chức danh, GitHub, 6 kỹ năng, 2 công việc, 4 dự án và một mục học vấn; ảnh chân dung PNG 53.777 bytes đã mở kiểm tra. Dự án mà model chép trùng vào kinh nghiệm được loại kèm cảnh báo. Kết quả nằm tại `D:\Projects\output\cv-qwen-integrated-test`: `cv-result.json`, `cv-recognized-text.txt`, `cv-portrait.png` và `KET_QUA_KIEM_TRA.md`.
- Còn lỗi nhận dạng dấu ở địa chỉ: kết quả có “Hò Chí Minh”. CV gốc cũng có thông tin học vấn chưa nhất quán. Đây là kết quả một CV mẫu, không phải bằng chứng OCR/LLM chính xác tuyệt đối; giao diện hiển thị cảnh báo và cho sửa lại.

Các kiểm tra trên chưa bao gồm nghiệm thu đăng nhập/upload qua trình duyệt với DB thật, kiểm thử tải đồng thời trên Neon hay một tập nhiều CV để đo độ chính xác tổng quát. Không chạy migration hoặc API host trong lượt kiểm tra này. Build sạch còn ba cảnh báo nền tảng PDFtoImage CA1416; build tăng dần cuối không có lỗi/cảnh báo.
