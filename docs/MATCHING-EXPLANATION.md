# Gợi ý hai chiều và giải thích kết quả

## Phạm vi trình giảng viên hướng dẫn

| Nội dung | Hiện trạng có thể trình bày |
| --- | --- |
| Đọc CV | Bộ trích xuất đọc PDF/DOCX và dùng Tesseract cho trang scan. Quy tắc tách các mục từ văn bản nhận được. Ứng viên rà soát và bổ sung trước khi dùng hồ sơ. |
| Tạo và truy vấn vector | Mô hình TF-IDF + SVD huấn luyện từ dữ liệu demo tạo vector 24 chiều. PostgreSQL với pgvector tính khoảng cách cosine giữa hai vector cùng phiên bản. |
| Gợi ý việc cho ứng viên | Lọc tin đang nhận hồ sơ và mức độ liên quan, sau đó ưu tiên khu vực, làm từ xa và tương đồng nội dung. |
| Gợi ý ứng viên cho nhà tuyển dụng | Chọn hồ sơ đang tìm việc và đã bật quyền được tìm thấy. Xếp theo số kỹ năng khớp, rồi theo khoảng cách vector trong nhóm cùng số kỹ năng. Doanh nghiệp có thể gửi lời mời ngay khi tin có 0 hồ sơ. |
| Giải thích | Liệt kê kỹ năng khớp và kỹ năng chưa ghi nhận dựa trên dữ liệu hồ sơ. Màn gợi ý việc làm còn nêu thông tin khu vực hoặc làm từ xa khi có dữ liệu. |
| Phân tích CV theo tin | Bộ quy tắc đối chiếu danh sách kỹ năng của hồ sơ với yêu cầu của tin và hiển thị các đoạn bằng chứng. |
| Đối chiếu đề cương | Học vấn và kinh nghiệm có thể góp văn bản vào embedding. Xếp hạng hiện chưa có điểm thành phần riêng cho hai mục này. |

**Đoạn đề xuất đưa vào báo cáo**

CareerConnect hỗ trợ đề xuất hai chiều giữa ứng viên và doanh nghiệp. Backend ghép chức danh, kỹ năng và các đoạn mô tả thành văn bản rồi mã hóa bằng mô hình TF-IDF + SVD do đồ án huấn luyện. PostgreSQL với pgvector hỗ trợ so sánh nội dung hồ sơ và tin tuyển dụng. Hệ thống đối chiếu thêm kỹ năng trong danh mục và hiển thị bằng chứng cho từng đề xuất. Ở phía doanh nghiệp, chỉ các hồ sơ đã cho phép được tìm thấy mới xuất hiện trong danh sách gợi ý. Doanh nghiệp có thể gửi lời mời trước khi nhận hồ sơ đầu tiên.

Xem [kịch bản một tin .NET và ba hồ sơ](demo-goi-y-ung-vien.md) để trình bày thứ hạng và luồng chuyển từ lời mời sang hồ sơ đã nộp.

Luồng [phân tích CV theo tin và mua lượt](CANDIDATE-AI-CREDITS.md) là một thao tác do ứng viên chủ động mở. Kết quả dẫn chứng xuất hiện tại trang phân tích của ứng viên.

## Hành vi

- Trang gợi ý việc làm của ứng viên nhận `matchExplanation` trong từng mục của `GET /api/CandidateProfile/me/recommendations`.
- Danh sách hồ sơ của doanh nghiệp nhận trường này khi xem một tin cụ thể bằng `GET /api/applications/employer?jobId=...`. Truy vấn chủ doanh nghiệp và hồ sơ đã nộp giữ nguyên; danh sách tất cả tin không cần tính giải thích cho từng hồ sơ.
- Backend đối chiếu ID kỹ năng trong danh mục của tin với ID kỹ năng đã ghi nhận trong **hồ sơ ứng viên hiện tại**. Mục chưa khớp được gọi là “chưa ghi nhận”, không kết luận ứng viên không có năng lực đó. CV tải về từ hồ sơ ứng tuyển là bản đã lưu tại lúc nộp; dữ liệu kỹ năng hiện tại có thể khác bản CV ấy.
- Phần trăm tương đồng nội dung vẫn là giá trị vector đang dùng để xếp thứ tự, không phải xác suất được tuyển. `skillScore` là tỷ lệ kỹ năng được ghi nhận trên số kỹ năng yêu cầu; các thành phần không đủ bằng chứng có giá trị `null`. Không tự tổng hợp một điểm mới để đổi thứ tự gợi ý.
- Lời giải thích dùng dữ liệu kỹ năng, khu vực và chế độ làm việc của tin và hồ sơ. Chế độ làm việc từ xa là thông tin của tin tuyển dụng.

## Quyền và giới hạn

Ứng viên xem giải thích cho hồ sơ của mình. Trong danh sách hồ sơ đã nộp, doanh nghiệp xem giải thích cho tin thuộc phạm vi tài khoản được cấp quyền. Trong danh sách gợi ý trước khi ứng tuyển, doanh nghiệp xem kỹ năng liên quan từ các hồ sơ đã bật quyền được tìm thấy.

Kỹ năng trong bản CV gốc có thể chưa được liên kết với một ID đang hoạt động trong danh mục. Khi đó mục chưa xuất hiện trong danh sách kỹ năng hồ sơ và cần người dùng rà soát. Điểm học vấn/kinh nghiệm vẫn để trống cho đến khi có quy tắc đối chiếu riêng có bằng chứng; mục địa điểm và làm từ xa hiện là nhận xét, chưa là điểm thành phần có trọng số.

## Kiểm tra

Bộ hồi quy nằm trong `tests/CareerConnect.Auth.RegressionTests`. Bài kiểm tra PostgreSQL riêng dùng vector và CV mẫu để kiểm tra quy tắc xếp hạng, luồng thao tác và việc tạo lại vector cho dữ liệu cũ. Xem [cách huấn luyện và đánh giá](../tools/RecruitmentRanking/README.md#embedding-for-candidates-and-jobs).
