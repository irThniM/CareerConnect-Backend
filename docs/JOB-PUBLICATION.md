# Tin tuyển dụng và liên hệ trực tiếp

Thiết kế hiện tại dùng từ ngày 05/11/2026: CareerConnect nhận hồ sơ, hỗ trợ ưu tiên đọc CV và cung cấp thông tin liên hệ cho đúng bên. Doanh nghiệp và ứng viên tự trao đổi qua email, điện thoại hoặc Zalo. Hệ thống không suy đoán đã tuyển đủ người từ số CV, lượt liên hệ hay việc hết hạn tin.

## Vòng đời tin

| Trạng thái | Hành vi |
| --- | --- |
| OPEN | Đang nhận hồ sơ, còn hạn. Có thể sửa nội dung hoặc ngừng nhận sớm. |
| EXPIRED | Hết hạn nhận hồ sơ; ẩn khỏi tìm kiếm/gợi ý công khai, vẫn giữ trên dashboard và lưu trữ. |
| CLOSED | Doanh nghiệp chủ động ngừng nhận; dữ liệu được giữ như cũ. |

Tin mới và mỗi lần đăng lại có hạn đúng 30 ngày từ thời điểm server xử lý. Client không tự chọn hoặc thay hạn. Tin cũ có hạn rõ ràng giữ hạn hiện hữu; tin cũ chưa có hạn dùng ngày tạo +30 ngày. Hết hạn được xác định chính xác theo thời gian, không phải chờ đến hết ngày.

Trạng thái EXPIRED được tính khi đọc từ hạn tin, nên việc chặn nhận hồ sơ không phụ thuộc vào background worker. Cột trạng thái vật lý có thể vẫn là OPEN; các truy vấn công khai, gợi ý, thống kê và tiếp nhận hồ sơ đều phải kiểm tra hạn tương ứng.

**Lưu chỉnh sửa** chỉ đổi nội dung, không mở lại tin hay kéo dài hạn. **Đăng lại** là thao tác riêng dành cho tin CLOSED/EXPIRED: mở form có nội dung cũ, cho chỉnh sửa và chỉ công bố sau khi kiểm tra hạn mức.

Đăng lại giữ nguyên JobId, CV/snapshot, ứng viên đã nộp, số lượng hồ sơ và lịch sử; không tạo bản sao hoặc xóa hồ sơ cũ. Vì vẫn là cùng tin, ứng viên đã nộp không gửi thêm hồ sơ trùng. Lần đăng lại dùng một lượt đăng theo cơ chế gói hiện tại; gói không giới hạn tiếp tục dùng quy tắc không giới hạn. Không đủ lượt hoặc thao tác lỗi thì không tái kích hoạt hoặc mất lượt.

## API

- `POST /api/EmployerJob/create`: tạo tin, hạn do server đặt.
- `GET /api/EmployerJob/{id}/edit`: lấy nội dung và metadata publicationStatus/applicationDeadline.
- `PUT /api/EmployerJob/{id}`: sửa nội dung, giữ hạn/trạng thái.
- `PUT /api/EmployerJob/{id}/close`: ngừng nhận hồ sơ, không body, không xóa dữ liệu.
- `POST /api/EmployerJob/{id}/repost`: gửi nội dung đã chỉnh để mở lại cùng tin trong 30 ngày.
- API gia hạn tự chọn cũ trả 410. Không có đường cập nhật ngày để kéo dài miễn phí.

Đăng lại có kiểm tra chủ doanh nghiệp, thành viên và trạng thái xác minh công ty, danh mục/kỹ năng và hạn mức tại backend. Cập nhật giành quyền đăng lại cùng trừ quota nằm trong một transaction; hai request đồng thời không được trừ hai lần cho một lần mở lại.

API nộp CV kiểm tra lại tin còn nhận hồ sơ khi tăng bộ đếm nguyên tử trong transaction. Đóng/hết hạn tin hoặc nộp trùng không để lại lượt đếm tăng sai.

## Liên hệ và dữ liệu cũ

Doanh nghiệp xem email/số điện thoại của ứng viên đã nộp vào tin thuộc công ty mình. Ứng viên xem thông tin liên hệ doanh nghiệp trong hồ sơ đã gửi. Liên kết email mở trình soạn thư của người dùng; hệ thống không tự gửi thư hoặc đánh dấu rằng thư đã được gửi/đọc.

Giao diện không còn chọn Đã tuyển/Mời phỏng vấn hay xác nhận lịch. Dữ liệu phỏng vấn/trạng thái cũ được giữ; API chỉnh trạng thái ứng tuyển và phản hồi lịch cũ trả 410, không thay đổi dữ liệu.

## Kịch bản kiểm tra

1. Tạo tin với công ty đã xác minh và đủ lượt: hạn là 30 ngày, lượt đăng giảm đúng gói.
2. Sửa nội dung: hạn và lượt không đổi.
3. Ngừng nhận: tin vào Lưu trữ, CV đã nộp vẫn xem/tải được; ứng viên không nộp mới được.
4. Chọn Đăng lại, sửa nội dung, công bố: vẫn cùng tin, mở thêm 30 ngày và dùng lượt mới.
5. Thử hết lượt và bấm gửi lặp: không mở lại trái phép, không trừ hai lượt.
6. Kiểm tra đúng thời điểm hết hạn: không xuất hiện trong tìm kiếm/gợi ý, không nhận CV; dashboard vẫn hiển thị Hết hạn.
7. Doanh nghiệp khác không xem/tải hồ sơ hay thông tin liên hệ ứng viên của tin.

Kiểm tra tự động hiện dùng fake/intercepted Npgsql và test client offline. Cần thử thêm với PostgreSQL và trình duyệt thật trước nghiệm thu. Không cần thêm cột/bảng hoặc migration cho thay đổi này.
