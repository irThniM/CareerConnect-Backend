# Demo gợi ý ứng viên và mời ứng tuyển

## Chuẩn bị trên môi trường demo

- Dùng cơ sở dữ liệu demo riêng và áp dụng các migration của phiên bản sẽ bảo vệ. Luồng mời ứng tuyển dùng `AddJobInvitations`. Phần đề nghị nhận việc dùng `AddStructuredJobOffers`.
- Dùng một tài khoản doanh nghiệp đã xác minh và ba tài khoản ứng viên thử.
- Đăng tin **.NET Backend Developer** với ba kỹ năng bắt buộc **C#**, **SQL Server**, **Docker**. Kiểm tra tin đang nhận hồ sơ và có **0 hồ sơ**.
- Tải ba CV giả lập từ thư mục `output/pdf/demo-bao-ve` trong workspace, rồi kiểm tra kỹ năng đã xuất hiện trong hồ sơ sau khi phân tích. Giữ **Đang tìm việc** và bật **Cho phép doanh nghiệp tìm thấy hồ sơ của tôi** trong **Cài đặt → Tìm việc** cho cả ba tài khoản.

**Nội dung tin mẫu**

> Phát triển API nội bộ trên .NET tại TP. Hồ Chí Minh. Công việc gồm xây dựng REST API, viết truy vấn SQL Server, đóng gói ứng dụng bằng Docker và phối hợp kiểm thử trước khi phát hành. Làm việc toàn thời gian tại văn phòng. Kỹ năng bắt buộc gồm C#, SQL Server và Docker. Mức lương tham khảo 18–25 triệu đồng/tháng.

| Hồ sơ mẫu | Kỹ năng liên quan | Điều cần quan sát |
| --- | --- | --- |
| An · .NET Backend | C#, SQL Server, Docker | Ba kỹ năng khớp |
| Bình · Junior Backend | C#, SQL Server | Hai kỹ năng khớp, chưa ghi nhận Docker |
| Chi · QA Automation | SQL Server | Một kỹ năng khớp, chưa ghi nhận C# và Docker |

## Trình tự trình bày

1. Mở **Doanh nghiệp → Bảng điều khiển → Ứng viên phù hợp** ngay tại tin mới. Chỉ ra thứ tự An, Bình, Chi và phần giải thích kỹ năng. Nếu có embedding cho cả tin và hồ sơ, màn hình còn hiện độ tương đồng ngữ nghĩa. Xếp hạng ưu tiên số kỹ năng khớp rồi đến độ tương đồng.
2. Bấm **Mời ứng tuyển** cho Bình và Chi. Doanh nghiệp thấy hai lời mời chờ phản hồi. Mở **Hồ sơ ứng tuyển** để xác nhận số hồ sơ vẫn là 0.
3. Chuyển sang Bình, mở chuông **Thông báo → Lời mời ứng tuyển → Xem tin tuyển dụng**. Quay về lời mời, chọn **Ứng tuyển → Xác nhận nộp CV**. Với Chi, chọn **Từ chối lời mời**.
4. Làm mới trang doanh nghiệp. Bình có trạng thái **Đã nộp CV** và có mặt trong danh sách ứng tuyển để tải CV. Chi có trạng thái **Đã từ chối** và không có hồ sơ ứng tuyển.
5. Thống nhất giờ với ứng viên ngoài hệ thống. Trong thẻ hồ sơ của Bình, mở **Ghi lịch phỏng vấn**, nhập giờ đã hẹn và địa điểm hoặc liên kết họp, rồi bấm **Ghi lịch và báo ứng viên**. Chuyển sang Bình, mở thông báo và bấm **Xác nhận tham gia**. Quay lại doanh nghiệp để kiểm tra trạng thái.
6. Tắt quyền tìm thấy hồ sơ ở tài khoản An. Làm mới danh sách gợi ý của doanh nghiệp và xác nhận An biến mất. Hồ sơ Bình đã chủ động nộp vẫn có trong danh sách ứng tuyển.
7. Nếu trình bày chốt tuyển, doanh nghiệp tạo đề nghị nhận việc từ hồ sơ của Bình. Bình mở thông báo và chấp nhận, sau đó doanh nghiệp xác nhận chốt tuyển để hồ sơ chuyển sang **Đã tuyển**.

## Kiểm tra qua API với PostgreSQL riêng

Chạy từ thư mục backend. Tạo một cơ sở dữ liệu trống tên `careerconnect_defense` trên PostgreSQL local có pgvector, sau đó truyền chuỗi kết nối của cơ sở dữ liệu đó qua biến môi trường. Lệnh chạy tự áp dụng migration, tạo một doanh nghiệp, một tin và ba hồ sơ giả lập, rồi mở API trên cổng loopback tạm thời.

```powershell
dotnet build tests/CareerConnect.Auth.RegressionTests -c Release -m:1
$env:CAREERCONNECT_DEFENSE_DB = '<chuỗi kết nối PostgreSQL local>'
dotnet tests/CareerConnect.Auth.RegressionTests/bin/Release/net8.0/CareerConnect.Auth.RegressionTests.dll --defense-demo
```

Bài kiểm tra đi qua các API đăng nhập, gợi ý hai chiều, gửi lời mời, nộp CV từ lời mời, tải CV, gửi thông báo, xác nhận phỏng vấn, chốt tuyển và đặt lại mật khẩu. Vector, kho CV và hộp thư được cấp từ dữ liệu kiểm thử để các bước có kết quả tái lập được. Dùng ca chạy thủ công ở trên với CV và dịch vụ thật để đánh giá thêm chất lượng trích xuất, thời gian xử lý và thao tác trên trình duyệt.

**Kết quả chạy kiểm tra**

- Tin bắt đầu với 0 hồ sơ. Doanh nghiệp thấy An 3/3, Bình 2/3 và Chi 1/3. Phía ứng viên cũng nhận được gợi ý cho tin.
- Khi Bình nộp CV từ lời mời và Chi từ chối, doanh nghiệp nhận đúng một hồ sơ. Bình xác nhận được lịch, chấp nhận đề nghị nhận việc, và hồ sơ chuyển sang trạng thái đã tuyển.
- Truy vấn lịch sử migration của cơ sở dữ liệu đang cấu hình cho Neon cho thấy `AddStructuredJobOffers` và `AddPasswordResetGrants` chưa áp dụng. Cần áp dụng migration trên môi trường đã chọn trước khi demo chốt tuyển hoặc đặt lại mật khẩu ở đó.

