# Gợi ý hai chiều và giải thích kết quả

## Phạm vi trình giảng viên hướng dẫn

| Nội dung | Hiện trạng có thể trình bày |
| --- | --- |
| Đọc CV | Bộ trích xuất đọc PDF/DOCX và dùng Tesseract cho trang scan. Quy tắc tách các mục từ văn bản nhận được. Ứng viên rà soát và bổ sung trước khi dùng hồ sơ. |
| Tạo và truy vấn vector | Mô hình TF-IDF + SVD huấn luyện từ dữ liệu demo tạo vector 24 chiều. PostgreSQL với pgvector tính khoảng cách cosine giữa hai vector cùng phiên bản. |
| Gợi ý việc cho ứng viên | Lọc tin đang tuyển theo lĩnh vực. Ưu tiên tỷ lệ kỹ năng khớp, số kỹ năng khớp, khu vực rồi độ tương đồng văn bản. |
| Gợi ý ứng viên cho nhà tuyển dụng | Chọn hồ sơ đang tìm việc và đã bật quyền được tìm thấy. Xếp theo số kỹ năng khớp, rồi theo khoảng cách vector trong nhóm cùng số kỹ năng. Doanh nghiệp có thể gửi lời mời ngay khi tin có 0 hồ sơ. |
| Giải thích | Liệt kê kỹ năng khớp và kỹ năng chưa ghi nhận dựa trên dữ liệu hồ sơ. Màn gợi ý việc làm còn nêu thông tin khu vực hoặc làm từ xa khi có dữ liệu. |
| Phân tích CV theo tin | Bộ quy tắc đối chiếu danh sách kỹ năng của hồ sơ với yêu cầu của tin và hiển thị các đoạn bằng chứng. |
| Đối chiếu đề cương | Học vấn và kinh nghiệm có thể góp văn bản vào embedding. Xếp hạng hiện chưa có điểm thành phần riêng cho hai mục này. |

**Đoạn đề xuất đưa vào báo cáo**

CareerConnect hỗ trợ đề xuất hai chiều giữa ứng viên và doanh nghiệp. Backend ghép chức danh, kỹ năng và các đoạn mô tả thành văn bản rồi mã hóa bằng mô hình TF-IDF + SVD do đồ án huấn luyện. PostgreSQL với pgvector hỗ trợ so sánh nội dung hồ sơ và tin tuyển dụng. Hệ thống đối chiếu thêm kỹ năng trong danh mục và hiển thị bằng chứng cho từng đề xuất. Ở phía doanh nghiệp, chỉ các hồ sơ đã cho phép được tìm thấy mới xuất hiện trong danh sách gợi ý. Doanh nghiệp có thể gửi lời mời trước khi nhận hồ sơ đầu tiên.

Xem [kịch bản một tin .NET và ba hồ sơ](demo-goi-y-ung-vien.md) để trình bày thứ hạng và luồng chuyển từ lời mời sang hồ sơ đã nộp.

Luồng [phân tích CV theo tin và mua lượt](CANDIDATE-AI-CREDITS.md) là một thao tác do ứng viên chủ động mở. Kết quả dẫn chứng xuất hiện tại trang phân tích của ứng viên.

## Cách đọc kết quả khi bảo vệ

Ví dụ, tin tuyển dụng nêu C#, ASP.NET Core, REST API, EF Core, Git và PostgreSQL. CV mô tả một dự án C# và một ứng dụng kết nối RESTful API. Hệ thống ghi nhận **2/6 kỹ năng**. Nếu tin yêu cầu một năm làm việc với C# và ASP.NET Core, dự án C# chỉ là dẫn chứng một phần. Người đọc có thể mở đoạn CV mà hệ thống đã dùng để kiểm tra lại.

Điểm cosine 91% trong ví dụ cũ đo độ gần của hai văn bản sau khi mã hóa. Những cụm từ về phát triển phần mềm có thể làm hai văn bản gần nhau dù khác chuyên môn. Mở bảng điểm trong phần phân tích để xem từng phần của tin và hồ sơ đóng góp bao nhiêu. Khu vực được xét riêng. Không sử dụng điểm cosine để suy ra xác suất trúng tuyển.

## Quy tắc xếp hạng

- Bộ đối chiếu đọc kỹ năng đã khai báo và kỹ năng nhận diện được trong yêu cầu. Phía ứng viên dùng danh sách kỹ năng, tóm tắt và các phần nội dung CV. Tên gọi tương đương được chuẩn hóa và mỗi kỹ năng chỉ tính một lần.
- Tỷ lệ kỹ năng bằng số tên trùng chia cho tổng số tên nhận diện trong yêu cầu. Nếu không nhận diện được kỹ năng ở tin, tỷ lệ để trống. Với yêu cầu cho phép chọn Selenium hoặc Playwright, CV ghi Playwright có thể đáp ứng yêu cầu dù chỉ ghi nhận một trong hai tên.
- Đưa một cặp vào diện xem xét nếu có kỹ năng khớp hoặc cosine sau làm tròn đạt ngưỡng của mô hình, hiện là 27 trên 100. Nếu không có kỹ năng khớp, chỉ trùng kỹ năng chung trong khi tin còn nêu chuyên môn, hoặc chỉ trùng một kỹ năng trong nhiều kỹ năng và cosine dưới ngưỡng, cặp đó thuộc **Khám phá thêm**. Khi thiếu vectơ, hệ thống chỉ dựa vào kỹ năng.
- Trang gợi ý đầy đủ lấy cả hai nhóm. Trang chủ và khung hồ sơ chỉ lấy nhóm chính. Trong nhóm chính, ưu tiên tỷ lệ khớp, rồi số kỹ năng khớp, cùng tỉnh thành, làm từ xa, điểm văn bản và mã tin. Tìm kiếm theo ngày đăng vẫn sắp tin mới trước.
- Mặc định bên doanh nghiệp ưu tiên số kỹ năng khớp rồi đến khoảng cách cosine. Chế độ thử nghiệm dùng mô hình xếp hạng theo kỹ năng và chức danh. Hệ thống trả tối đa 30 hồ sơ, ưu tiên nhóm chính.

## Ranh giới dữ liệu

Ứng viên chủ động bật tìm việc và cho phép doanh nghiệp tìm thấy hồ sơ. Trước khi ứng tuyển, doanh nghiệp xem tên, chức danh và kỹ năng liên quan. Sau khi ứng viên nộp qua lời mời, mở **Lời mời đã gửi → Đã nộp CV → Xem chi tiết CV** để xem bản lưu tại thời điểm nộp. Trang quản lý hồ sơ đã nộp vẫn đối chiếu mã kỹ năng trong danh mục của hồ sơ hiện tại.

Kết quả phụ thuộc chất lượng trích xuất văn bản và vốn từ của bộ nhận diện. Những điều kiện về thời lượng, trình độ hoặc phạm vi công việc cần được kiểm tra bằng dẫn chứng cụ thể.

## Kiểm tra

Chạy `dotnet run --project tests/CareerConnect.Auth.RegressionTests -- --review-checks` từ thư mục backend. Có thể kiểm tra một CV cục bộ bằng `dotnet run --project tests/CareerConnect.Auth.RegressionTests -- --resume-skills "duong-dan-CV.pdf"`. Lệnh thứ hai chỉ in tên kỹ năng nhận diện được.

Kết quả kiểm tra quy tắc trên 100 cặp dữ liệu giả lập có nhãn, trước lọc lĩnh vực, trạng thái, quyền hiển thị và giới hạn danh sách của API

| Cách chọn | Cặp có nhãn phù hợp | Cặp có nhãn chưa phù hợp |
| --- | ---: | ---: |
| Ngưỡng cosine cũ | 36 | 9 |
| Theo kỹ năng | 34 | 4 |
| Khám phá thêm | 5 | 11 |

Hai dòng cuối chia các cặp được xét theo quy tắc mới thành hai nhóm riêng. Dữ liệu đã dùng trong quá trình chỉnh quy tắc nên kết quả chỉ phục vụ kiểm tra hồi quy. Cần bộ kiểm thử độc lập trước khi kết luận về hiệu quả thực tế.

Bộ hồi quy nằm trong `tests/CareerConnect.Auth.RegressionTests`. Bài kiểm tra PostgreSQL riêng dùng vector và CV mẫu để kiểm tra quy tắc xếp hạng, luồng thao tác và việc tạo lại vector cho dữ liệu cũ. Xem [cách huấn luyện và đánh giá](../tools/RecruitmentRanking/README.md#embedding-for-candidates-and-jobs).
