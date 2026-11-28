# Đặt lại mật khẩu qua email

Ứng viên và nhà tuyển dụng mở **Quên mật khẩu?** từ trang đăng nhập của mình. Email đủ điều kiện sẽ nhận liên kết có hạn 20 phút. Đặt lại thành công sẽ tiêu thụ liên kết và thu hồi các refresh token đã cấp. Access token đã phát hành giữ thời hạn hiện hành.

Luồng này áp dụng cho tài khoản đang hoạt động đã có mật khẩu. Tài khoản chỉ đăng nhập Google có thể tiếp tục sử dụng Google.

## Cấu hình

- Áp dụng migration `AddPasswordResetGrants` cùng các migration còn thiếu vào cơ sở dữ liệu của phiên bản đang chạy.
- Đặt `PasswordRecovery__FrontendOrigin` thành origin thực tế của frontend. Khi chạy local có thể dùng `http://localhost:5173`.
- Dùng `EmailSettings__ApiKey` hiện có và khai báo `EmailSettings__SenderEmail` bằng địa chỉ gửi đã được xác minh trên Brevo. [Tài liệu gửi email Brevo](https://developers.brevo.com/reference/send-transac-email)

```powershell
dotnet user-secrets set "PasswordRecovery:FrontendOrigin" "http://localhost:5173" --project CareerConnect.Api
dotnet user-secrets set "EmailSettings:SenderEmail" "<địa chỉ người gửi đã xác minh>" --project CareerConnect.Api
```

## Kiểm tra

[Bài kiểm tra demo PostgreSQL riêng](demo-goi-y-ung-vien.md#kiểm-tra-qua-api-với-postgresql-riêng) thu email vào bộ kiểm tra. Hai cổng đã đổi mật khẩu và đăng nhập lại qua API. Bài kiểm tra cũng xác nhận liên kết dùng một lần và refresh token cũ bị thu hồi. Hai giao diện đã được thử trong Chrome với phản hồi API mô phỏng. Khi cấu hình Brevo trên môi trường bảo vệ, chạy thêm một lượt bằng hộp thư thử mà nhóm dự án quản lý.
