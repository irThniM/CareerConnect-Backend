# Thử nghiệm xếp hạng ứng viên theo tin tuyển dụng

Mở **Doanh nghiệp → Ứng viên phù hợp**, chọn một tin đang tuyển rồi đổi **Cách xếp hạng ứng viên** sang **Mô hình học máy thử nghiệm**. Có thể chuyển qua lại hai chế độ trên cùng một tin. Điểm trên mỗi hồ sơ dùng để xếp thứ tự gợi ý. Nhà tuyển dụng vẫn quyết định có gửi lời mời hay không.

## Phiên bản nhúng trong ứng dụng

Hai tệp đang được backend nạp là [bộ mã hóa TF-IDF và SVD](../../CareerConnect.Infrastructure/Ai/Models/careerconnect-embedding.json) và [trọng số xếp hạng ứng viên](../../CareerConnect.Api/Ranking/candidate-ranker.json). Cả hai được tạo từ [bộ dữ liệu mở rộng](demo-judgments-expanded.json), gồm 40 hồ sơ và 65 tin giả lập. Bộ mã hóa học từ 90 văn bản (40 hồ sơ và 50 tin). Mô hình theo cặp học từ 500 nhãn của 50 tin. Tập kiểm tra đầy đủ có 15 tin và 150 nhãn. Những hồ sơ đã biết có thể xuất hiện ở cả hai tập do cách chia theo tin.

Backend đưa chức danh, kỹ năng, tóm tắt, các mục kinh nghiệm, dự án, học vấn và phần văn bản CV vào [bộ tạo văn bản đầu vào](../../CareerConnect.Infrastructure/Ai/EmbeddingSourceText.cs). Phía công việc lấy tiêu đề, vị trí, kỹ năng bắt buộc, yêu cầu, mô tả và kinh nghiệm yêu cầu. [Bộ mã hóa](../../CareerConnect.Infrastructure/Ai/LocalTextEmbedding.cs) chuẩn hóa chữ, tính trọng số từ đơn, cụm hai từ và nhóm ba ký tự rồi chiếu về 24 chiều. PostgreSQL dùng pgvector để tính khoảng cách cosine. Điểm hiển thị được tính bằng `100 × (1 − khoảng cách cosine)`, giới hạn trong 0–100 và làm tròn. Phiên bản này lấy 27 làm ngưỡng điểm nội dung.

Phía ứng viên, [API gợi ý việc làm](../../CareerConnect.Api/Controllers/CandidateProfileController.cs) lọc theo trạng thái tin, ngưỡng tương đồng và lĩnh vực khi có thông tin ở cả hai phía. Thứ tự mặc định ưu tiên cùng khu vực, rồi làm từ xa, rồi điểm nội dung. Phía doanh nghiệp, [API gợi ý ứng viên](../../CareerConnect.Api/Controllers/RecruitmentDiscoveryController.cs) ưu tiên số kỹ năng khớp và dùng cosine để phân hạng khi số kỹ năng khớp bằng nhau. Chế độ thử nghiệm tính `2,8475 × tỷ lệ kỹ năng khớp + 1,1196 × độ trùng chức danh`. Độ trùng chức danh là số từ chung chia cho tổng số từ khác nhau của hai chức danh sau chuẩn hóa.

## Kiểm chứng trên 10 tin mới so với bản ban đầu

Chọn 10 tin trong tập kiểm tra mở rộng chưa xuất hiện ở bất kỳ phần nào của bộ ban đầu. Cùng 100 cặp được gắn nhãn 0–2 được dùng cho cả hai phiên bản. Với phép đo ở ngưỡng cosine, nhãn 1 và 2 là phù hợp, nhãn 0 là không phù hợp.

| Chỉ số trên cùng tập | Bản ban đầu | Bản mở rộng đang dùng |
| --- | ---: | ---: |
| Ngưỡng điểm nội dung | 19 | 27 |
| Cặp phù hợp được giữ lại | 37 | 36 |
| Cặp không phù hợp lọt qua ngưỡng | 41 | 9 |
| Precision ở ngưỡng cosine | 47,4% | 80,0% |
| Recall ở ngưỡng cosine | 94,9% | 92,3% |
| NDCG@5 gợi ý việc làm sau lọc theo ngưỡng | 0,8521 | 0,9116 |
| NDCG@5 gợi ý ứng viên, kỹ năng rồi cosine | 0,9735 | 0,9743 |
| NDCG@5 gợi ý ứng viên, mô hình theo cặp | 0,9562 | 0,9716 |

Precision là tỷ lệ cặp phù hợp trong những cặp lọt qua ngưỡng. Recall là tỷ lệ cặp phù hợp được giữ lại trong tất cả cặp phù hợp đã gắn nhãn. NDCG@5 đo chất lượng thứ tự của năm gợi ý đầu trên thang 0–1, cho trọng số cao hơn với kết quả đúng ở vị trí đầu. Hai phiên bản đều được đo ngoại tuyến bằng nhãn giả lập. Vì đã dùng 10 tin này để chọn phiên bản, cần một tập mới để kiểm chứng độc lập sau khi chọn. Phép đo chỉ dùng các cặp có nhãn, chưa đo tác động của lọc khu vực, lĩnh vực, quyền hiển thị và dữ liệu thực tế trên Neon. Trên 5 tin kiểm tra của bộ ban đầu, NDCG@5 theo hai chiều lần lượt giữ ở 0,9412 và 0,9966 sau khi cập nhật.

**Ví dụ truy vết.** Trong tin `net-checkout-connectors`, vị trí tích hợp thanh toán .NET yêu cầu C#, ASP.NET Core, REST API và RabbitMQ. Hồ sơ `p21` khớp 4/4 kỹ năng, cosine 0,8280 và có nhãn 2. Hồ sơ `p02` khớp 3/4, thiếu RabbitMQ, cosine 0,4061 và có nhãn 1. Ở thứ tự mặc định của phía doanh nghiệp, `p21` xếp trước `p02` nhờ số kỹ năng khớp.

Chạy lại phép đo trên các tệp mô hình đã lưu, từ thư mục backend:

```powershell
$data = 'tools/RecruitmentRanking'
python "$data/evaluate.py" --dataset "$data/demo-judgments-expanded.json" --exclude-dataset "$data/demo-judgments.json"
```

Để đối chiếu bản cũ, chạy hai script huấn luyện với `--dataset tools/RecruitmentRanking/demo-judgments.json` và `--model` trỏ tới hai tệp riêng trong thư mục tạm. Sau đó truyền các tệp đó cho `evaluate.py` bằng `--embedding` và `--ranker`. Chương trình trả cả số cặp đúng và sai ở ngưỡng lọc và thứ tự mẫu theo từng tin. Backend cần được build lại để nạp bộ trọng số mới. [Tác vụ nền](../../CareerConnect.Api/Services/LocalEmbeddingWorker.cs) tạo lại vectơ cho các bản ghi còn mang phiên bản cũ.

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

Trong mỗi tin huấn luyện, với hai hồ sơ được chấm khác mức, tạo vector chênh lệch giữa hồ sơ được chấm cao và hồ sơ được chấm thấp. Script tối ưu hàm mất mát logistic trên 1.303 chênh lệch của bộ mở rộng, có phạt L2. Khi suy luận, điểm là tích vô hướng giữa vector tiêu chí của một hồ sơ và vector trọng số đã học.

Script in kết quả từng tin, thứ tự top 5 và NDCG@5 trung bình. Bộ trọng số được ghi vào `CareerConnect.Api/Ranking/candidate-ranker.json`. Chọn `--dataset` để thay dữ liệu và `--model` để lưu một bản thử riêng. Khi đưa một bộ trọng số vào API, build và chạy lại backend để nạp tài nguyên nhúng mới.

## Kết quả thử nghiệm ban đầu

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

`train_embedding.py` huấn luyện từ điển, trọng số TF-IDF và phép chiếu SVD. Mặc định script dùng bộ mở rộng gồm 40 hồ sơ và 50 tin huấn luyện, giữ riêng 15 tin để đánh giá. Script dùng NumPy và chạy trên máy.

```powershell
python tools/RecruitmentRanking/train_embedding.py
```

Backend nạp file `CareerConnect.Infrastructure/Ai/Models/careerconnect-embedding.json` khi chạy và biến văn bản hồ sơ hoặc tin thành vector 24 chiều. PostgreSQL/pgvector tính cosine giữa hai vector có cùng phiên bản. Ngưỡng lọc được chọn dựa trên balanced accuracy của các cặp huấn luyện. Bộ mở rộng chọn ngưỡng 27 trên thang cosine đã làm tròn.

Các phép đo dùng tập hồ sơ demo nói trên. Muốn đo khả năng tổng quát hóa, cần thêm hồ sơ mới và nhãn phù hợp do người đánh giá độc lập chấm.
