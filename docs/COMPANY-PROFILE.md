# Hồ sơ doanh nghiệp — hoàn thiện ngày 12/11/2026

Trang `/employer/profile` gộp thông tin công ty, giấy phép kinh doanh, thông tin người phụ trách và bảo mật tài khoản.

## Các phần đã làm

- Sửa website, ngành nghề, quy mô, email, điện thoại và giới thiệu công ty. Tên pháp lý, mã số thuế và địa chỉ vẫn lấy từ quy trình xác minh giấy phép.
- Xem giấy phép đã lưu; chủ doanh nghiệp đang chờ xác minh có thể tải PDF tối đa 10 MB để đối chiếu bằng luồng KYB hiện có.
- Tải, thay và gỡ logo công ty hoặc ảnh riêng của người phụ trách. Ảnh PNG/JPG/WebP tối đa 5 MB được lưu vào Cloudinary đang dùng của dự án. Logo giữ trọn hình; ảnh cá nhân được cắt vuông ở giữa.
- Logo xuất hiện trên hồ sơ, bảng điều khiển doanh nghiệp và phần công ty trong chi tiết việc làm. Ảnh cá nhân xuất hiện trên hồ sơ, đầu trang quản lý và liên hệ người đăng tin trong hồ sơ đã ứng tuyển.
- Sửa tên, email, số Zalo, Facebook của người phụ trách; bật/tắt từng kênh cho ứng viên đã nộp hồ sơ vào tin do chính người đó đăng. Liên hệ chung của công ty là phần riêng.
- Đổi mật khẩu bằng mật khẩu hiện tại; mật khẩu mới ít nhất 8 ký tự, không quá 72 byte UTF-8 và khác mật khẩu cũ. Sau khi đổi, thiết bị hiện tại đăng xuất. Refresh session được thu hồi; access token trên thiết bị khác còn hiệu lực tới khi hết hạn theo cấu hình hiện tại.
- Chủ doanh nghiệp được sửa thông tin chung, logo và giấy phép. Nhân viên chỉ sửa thông tin/ảnh cá nhân. Hồ sơ bị khóa không được cập nhật.
- Kiểm tra phiên đăng nhập để phản hồi cũ không ghi đè phiên mới. Khi hồ sơ thay đổi ở tab khác, yêu cầu tải bản mới trước khi lưu tiếp.

## Cần làm trước khi chạy thử

**Migration mới chưa được áp dụng vào database thật.** Migration `20261110120000_AddCompanyLogo` thêm cột nullable `LogoUrl` vào bảng `companies_profile`. Cần cập nhật schema trước khi chạy API mới, nếu không các truy vấn hồ sơ công ty có thể báo thiếu cột. Không cần tạo lại database hay thêm dữ liệu mẫu.

Từ thư mục `D:\Projects\Backend\CareerConnect-Backend`, dùng cấu hình kết nối hiện có trong User Secrets và chạy:

```powershell
dotnet ef database update 20261110120000_AddCompanyLogo --project CareerConnect.Infrastructure --startup-project CareerConnect.Api --context AppDbContext --configuration Release -- --environment Development
```

Lệnh trên áp dụng cả các migration trước đó nếu database đang thiếu. Sau đó khởi động lại backend và frontend. Cloudinary sử dụng ba giá trị cấu hình hiện có: `CloudinarySettings:CloudName`, `CloudinarySettings:ApiKey`, `CloudinarySettings:ApiSecret`; không đưa khóa vào mã nguồn.

## Checklist tự test ngắn

| Thao tác | Kết quả mong đợi |
| --- | --- |
| Đăng nhập chủ doanh nghiệp, sửa giới thiệu và liên hệ, lưu rồi F5 | Nội dung mới vẫn còn; thông tin pháp lý không bị đổi theo form |
| Tải logo ngang và avatar cá nhân, F5, rồi gỡ ảnh | Hai ảnh độc lập; logo không bị cắt mất hai bên; ảnh được lưu/xóa đúng mục |
| Đăng nhập nhân viên | Không sửa được logo/thông tin chung; vẫn sửa được ảnh và liên hệ của chính mình |
| Bật/tắt email, Zalo, Facebook rồi mở hồ sơ đã ứng tuyển bằng tài khoản ứng viên | Chỉ hiện kênh được bật của đúng người đăng tin; không ảnh hưởng liên hệ chung công ty |
| Với doanh nghiệp chờ xác minh, chọn giấy phép PDF đúng mã số thuế | Xác minh và cập nhật hồ sơ theo luồng KYB; file sai hoặc quá dung lượng có thông báo |
| Mở hai tab, lưu tab thứ nhất rồi lưu dữ liệu cũ ở tab thứ hai | Tab thứ hai báo hồ sơ đã thay đổi và cho tải bản mới |
| Nhập sai mật khẩu hiện tại, sau đó đổi bằng mật khẩu đúng | Lần sai không đổi mật khẩu; lần đúng đăng xuất, đăng nhập lại được bằng mật khẩu mới |

## Xác nhận build

- Backend và project kiểm tra: build Release thành công, 0 lỗi; còn 3 cảnh báo CA1416 tại mã chuyển PDF thành ảnh đã có.
- Frontend: TypeScript và Vite build thành công.
- Lint các file frontend liên quan: 0 lỗi, 1 cảnh báo ở `Dashboard.tsx` về cập nhật state trong effect.
- Theo yêu cầu ở lượt tiếp tục ngày 12/11, không chạy lại bộ test đầy đủ, không chạy API để tạo dữ liệu và không cập nhật database thật. Upload Cloudinary, KYB và các luồng đăng nhập cần được thử thực tế sau khi cập nhật schema.

## Các API liên quan

| API | Nội dung |
| --- | --- |
| `GET /api/Company/my-profile` | Hồ sơ công ty và người đang đăng nhập |
| `PUT /api/Company/my-profile` | Lưu thông tin công ty; cần `X-Company-Updated-At` |
| `PUT /api/Company/my-member-settings` | Lưu thông tin cá nhân/hiển thị liên hệ; cần `X-Company-Updated-At` |
| `POST`, `DELETE /api/Company/me/logo` | Thay/gỡ logo; cần `X-Company-Updated-At` |
| `POST`, `DELETE /api/Company/me/member-avatar` | Thay/gỡ ảnh cá nhân |
| `POST /api/Company/verify-kyb` | Gửi PDF giấy phép để xác minh |
| `PUT /api/Auth/change-password` | Đổi mật khẩu, thu hồi refresh session |

API ảnh nhận multipart trường `file`; API giấy phép dùng trường `document`. Client lấy giá trị `updatedAt` từ hồ sơ để gửi lại khi lưu, giữ nguyên độ chính xác của chuỗi thời gian.
