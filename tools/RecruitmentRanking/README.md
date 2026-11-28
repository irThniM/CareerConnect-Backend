# Thử nghiệm xếp hạng ứng viên theo tin tuyển dụng

Mở **Doanh nghiệp → Ứng viên phù hợp**, chọn một tin đang tuyển rồi đổi **Cách xếp hạng ứng viên** sang **Mô hình học máy thử nghiệm**. Có thể chuyển qua lại hai chế độ trên cùng một tin. Điểm trên mỗi hồ sơ dùng để xếp thứ tự gợi ý. Nhà tuyển dụng vẫn quyết định có gửi lời mời hay không.

## Dữ liệu

`demo-judgments.json` gồm 20 hồ sơ giả lập, 15 tin và 150 đánh giá hồ sơ–tin minh họa. Một đánh giá bằng **0** nếu ít phù hợp, **1** nếu phù hợp một phần và **2** nếu phù hợp tốt. Phần `evidence` của hồ sơ và `summary` của tin cung cấp ngữ cảnh khi đọc nhãn. Các nhãn này do tác giả bộ demo soạn, chưa có đánh giá độc lập từ nhà tuyển dụng.

Bộ dữ liệu chia theo tin. 10 tin với 100 đánh giá được dùng để học, 5 tin với 50 đánh giá được giữ riêng. Một số hồ sơ xuất hiện ở cả hai nhóm vì thử nghiệm đo khả năng xếp hạng cho **tin chưa gặp**, với một nguồn hồ sơ có sẵn.

Khi chuẩn bị bộ dữ liệu tiếp theo, dùng hồ sơ demo hoặc hồ sơ được đồng ý dùng cho đánh giá. Từ Neon, lấy chức danh trong `candidate_profiles` và kỹ năng từ `candidate_skills` ghép với `skills`. Phía tuyển dụng lấy tiêu đề trong `jobs` và kỹ năng qua `job_profiles`, `job_required_skills` và `skills`. Thay mã thật bằng mã giả danh trước khi xuất. Giữ cách viết tên kỹ năng nhất quán ở hai phía, vì backend đối chiếu theo cùng mã kỹ năng. Tạo `judgments` cho mỗi tin và chỉ định `testJobIds` trước khi chạy.

## Huấn luyện và tái lập

Chạy từ thư mục backend với Python 3.10 trở lên.

```powershell
python tools/RecruitmentRanking/train.py
```

Mô hình học trọng số của hai tiêu chí nằm trong khoảng 0–1.

- **Tỷ lệ kỹ năng khớp** bằng số kỹ năng yêu cầu có trong hồ sơ chia cho tổng số kỹ năng yêu cầu.
- **Mức trùng chức danh** dùng độ tương đồng Jaccard sau khi chuẩn hóa chữ thường, bỏ dấu và tách từ. Ví dụ `C#` và `C++` là hai từ khác nhau.

Trong mỗi tin huấn luyện, với hai hồ sơ được chấm khác mức, tạo vector chênh lệch giữa hồ sơ được chấm cao và hồ sơ được chấm thấp. Script tối ưu hàm mất mát logistic trên 242 chênh lệch như vậy, có phạt L2. Khi suy luận, điểm là tích vô hướng giữa vector tiêu chí của một hồ sơ và vector trọng số đã học.

Script in kết quả từng tin, thứ tự top 5 và NDCG@5 trung bình. Bộ trọng số được ghi vào `CareerConnect.Api/Ranking/candidate-ranker.json`. Chọn `--dataset` để thay dữ liệu và `--model` để lưu một bản thử riêng. Khi đưa một bộ trọng số vào API, build và chạy lại backend để nạp tài nguyên nhúng mới.

## Kết quả thử nghiệm

| Cách xếp trên cùng nhóm hồ sơ | NDCG@5 trung bình trên 5 tin |
| --- | ---: |
| Đếm kỹ năng khớp | 0,9758 |
| Chia đều trọng số cho hai tiêu chí | 0,9966 |
| Trọng số do mô hình học | 0,9966 |

Trên tập demo này, hai tiêu chí cho thứ tự tốt hơn đếm kỹ năng. Hai cách gán trọng số đạt cùng điểm. Chẳng hạn với tin `hr-talent`, việc thêm chức danh giúp đưa hồ sơ `p16` vào top 5. Với tin `dotnet-web`, cả ba cách đều đưa `p03` lên trên `p04` dù nhãn chấm `p04` cao hơn. Chức danh gần với tin và một kỹ năng trùng chưa phản ánh được kinh nghiệm thực hiện dự án trong ví dụ này.

Đối chứng đếm kỹ năng là phần quy tắc đầu tiên của cách ghép hiện tại. Bộ demo không có embedding nên phép đo chưa bao gồm toàn bộ cách ghép đang chạy trên web. Để kết luận về hiệu quả thực tế cần tập nhãn độc lập hơn và so sánh cả hai chế độ trên cùng nhóm hồ sơ đã được đánh giá.

## Suy luận trên web

`GET /api/recruitment/jobs/{jobId}/candidates?ranking=learned` dùng chức danh và kỹ năng đã có trong cơ sở dữ liệu. API kiểm tra quyền của doanh nghiệp với tin, quyền hiển thị của hồ sơ và loại hồ sơ đã ứng tuyển hoặc đã nhận lời mời. Backend tính điểm trong .NET và giữ tối đa 30 gợi ý. Ở bước xếp hạng này, API không gọi dịch vụ AI, mô hình ngôn ngữ hoặc trình đọc CV. Khi hồ sơ mới chưa có chức danh hay kỹ năng khớp, có thể chưa xuất hiện trong danh sách.

## Embedding for candidates and jobs

`train_embedding.py` huấn luyện vocab, trọng số TF-IDF và phép chiếu SVD từ 20 hồ sơ và 10 tin demo. Năm tin còn lại được giữ để đánh giá ngoài nhóm tin huấn luyện. Script dùng NumPy và chạy trên máy.

```powershell
python tools/RecruitmentRanking/train_embedding.py
```

Backend nạp file `CareerConnect.Infrastructure/Ai/Models/careerconnect-embedding.json` khi chạy và biến văn bản hồ sơ hoặc tin thành vector 24 chiều. Văn bản hồ sơ lấy từ chức danh, kỹ năng, tóm tắt và nội dung nghề nghiệp đã trích từ CV. Văn bản tin lấy từ chức danh, kỹ năng, yêu cầu và mô tả. PostgreSQL/pgvector tính cosine giữa hai vector có cùng phiên bản. Ngưỡng lọc bằng 19 trên thang điểm cosine đã làm tròn, được chọn theo balanced accuracy của các cặp huấn luyện.

Phép đo trên năm tin giữ riêng vẫn dùng tập hồ sơ demo nói trên. Muốn đo khả năng tổng quát hóa, cần thêm hồ sơ mới và nhãn phù hợp do người đánh giá độc lập chấm. Khi dùng bộ trọng số mới, build lại backend và để tác vụ nền lập chỉ mục lại dữ liệu hiện có.
