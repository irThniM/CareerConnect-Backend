# Thử nghiệm xếp hạng ứng viên theo tin tuyển dụng

Mở **Doanh nghiệp → Ứng viên phù hợp**, chọn một tin đang tuyển rồi đổi **Cách xếp hạng ứng viên** sang **Mô hình học máy thử nghiệm**. Có thể chuyển qua lại hai chế độ trên cùng một tin. Điểm trên mỗi hồ sơ dùng để xếp thứ tự gợi ý. Nhà tuyển dụng vẫn quyết định có gửi lời mời hay không.

## Thử nghiệm với 300 tin huấn luyện

[`demo-judgments-300-train.json`](demo-judgments-300-train.json) giữ 40 hồ sơ và 65 tin của bộ mở rộng rồi thêm 250 tin giả lập vào tập huấn luyện. Tổng cộng có 315 tin, gồm **300 tin huấn luyện và 15 tin kiểm tra**. Danh sách tin kiểm tra cùng 150 nhãn của chúng được giữ nguyên để đối chiếu hai lần chạy trên cùng dữ liệu.

250 tin mới thuộc 50 nhóm công việc, chia cho 10 doanh nghiệp đã có trong bộ mở rộng. Mỗi nhóm có 5 tin với tiêu đề và nhiệm vụ riêng. Trong một nhóm, các tin chia sẻ bộ kỹ năng và sáu đánh giá minh họa do người soạn đặt theo nhóm công việc. Từng tin còn có bốn hồ sơ ngoài ngành, không trùng kỹ năng, được gắn nhãn 0. Tổng bộ dữ liệu có 3.000 nhãn huấn luyện và 150 nhãn kiểm tra. Nhãn cùng nhóm có liên hệ với nhau, nên kết quả cần được đọc trong phạm vi thử nghiệm giả lập.

Chạy lại từ thư mục backend. Hai lệnh tạo bản mô hình thử nghiệm trong thư mục tạm.

```powershell
$dataset = 'tools/RecruitmentRanking/demo-judgments-300-train.json'
python tools/RecruitmentRanking/train_embedding.py --dataset $dataset --model (Join-Path $env:TEMP 'careerconnect-300-embedding.json')
python tools/RecruitmentRanking/train.py --dataset $dataset --model (Join-Path $env:TEMP 'careerconnect-300-ranker.json')
```

| Chiều gợi ý | NDCG@5 với 50 tin huấn luyện | NDCG@5 với 300 tin huấn luyện |
| --- | ---: | ---: |
| Embedding xếp tin cho ứng viên | 0,9822 | 0,9824 |
| Mô hình theo cặp xếp ứng viên cho doanh nghiệp | 0,9800 | 0,9800 |

Embedding học từ 340 văn bản và chọn ngưỡng 28/100 trên tập huấn luyện. Mô hình xếp hạng học từ 8.043 cặp so sánh. Trên 15 tin kiểm tra cũ, việc tăng dữ liệu cho điểm gợi ý việc làm cao hơn một lượng nhỏ và giữ nguyên điểm xếp ứng viên. Đánh giá thêm bằng các tin được đăng trên Neon cần một tập gắn nhãn riêng, với các tin nằm ngoài tập huấn luyện.

## Bộ thử nghiệm mở rộng

[`demo-judgments-expanded.json`](demo-judgments-expanded.json) bổ sung 20 hồ sơ, 50 tin và 10 doanh nghiệp giả lập vào bộ ban đầu. Mỗi doanh nghiệp mới có 5 tin. Bộ mở rộng có tổng cộng 40 hồ sơ, 65 tin và 650 nhãn phù hợp. Trường `companyId` liên kết các tin mới với thông tin doanh nghiệp để truy vết dữ liệu.

Mỗi tin mới có 10 cặp được gắn nhãn. Sáu cặp được soạn dựa trên yêu cầu công việc và phần kinh nghiệm trong hồ sơ, gồm cả trường hợp có từ khóa chung nhưng làm việc khác lĩnh vực. Bốn cặp còn lại là hồ sơ khác ngành, không có kỹ năng trùng và nhận nhãn 0. Các cặp chưa gắn nhãn nằm ngoài phép đo.

Tập huấn luyện gồm 50 tin và 500 nhãn. Tập kiểm tra gồm 15 tin và 150 nhãn, giữ lại 5 tin kiểm tra cũ và chọn thêm 1 tin từ mỗi doanh nghiệp mới. Cách chia này đo trên tin giữ riêng với tập hồ sơ dùng chung. Nhãn do người soạn bộ demo đặt.

Chạy thử từ thư mục backend. Các lệnh ghi kết quả thử nghiệm vào thư mục tạm.

```powershell
$dataset = 'tools/RecruitmentRanking/demo-judgments-expanded.json'
python tools/RecruitmentRanking/train_embedding.py --dataset $dataset --model (Join-Path $env:TEMP 'careerconnect-expanded-embedding.json')
python tools/RecruitmentRanking/train.py --dataset $dataset --model (Join-Path $env:TEMP 'careerconnect-expanded-ranker.json')
```

Embedding học từ 90 văn bản và đạt NDCG@5 **0,9822** khi xếp tin cho 36 hồ sơ đủ điều kiện đánh giá. Mô hình xếp ứng viên học từ 1.303 cặp so sánh. Trên 15 tin kiểm tra, NDCG@5 đạt **0,9571** khi đếm kỹ năng, **0,9551** khi chia đều trọng số và **0,9800** khi dùng trọng số đã học. Các kết quả mô tả thử nghiệm trên nhãn giả lập. Hai phép đo xếp hai đối tượng khác nhau.

## Dữ liệu của bộ demo ban đầu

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
