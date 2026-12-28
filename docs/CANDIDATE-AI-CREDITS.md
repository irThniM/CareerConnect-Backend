# Phân tích CV và mua lượt cho ứng viên

## Chạy thử

- Áp dụng migration `AddCandidateAiCredits` cho cơ sở dữ liệu của môi trường đang chạy.
- Bộ đối chiếu `careerconnect-evidence-rules-v4` chạy trong backend và dùng dữ liệu CareerConnect đã lưu.
- VNPay dùng cấu hình Sandbox hiện tại `Vnpay:TmnCode` và `Vnpay:HashSecret`. Endpoint IPN đang dùng ở `/api/company/billing/vnpay/ipn` tiếp nhận cả đơn của ứng viên. Để VNPay xác nhận thật, endpoint này phải trỏ đến bản backend mới và truy cập được qua HTTPS.
- Nếu cần đặt URL quay lại riêng, cấu hình `Vnpay:CandidateReturnUrl`, ví dụ `http://localhost:5173/profile/ai-credits` khi chạy local. Khi để trống, backend dùng origin gửi yêu cầu đã có trong danh sách CORS.
- Mở một tin đang tuyển bằng tài khoản ứng viên, chọn **Phân tích CV theo việc làm**, xác nhận dùng hồ sơ hiện tại và bấm **Phân tích CV**. Mở **Hồ sơ & CV → Lượt phân tích CV** để xem cửa hàng và lịch sử mua lượt.

## Phạm vi chức năng

Mỗi tài khoản có một lượt dùng thử. Hai gói Sandbox sử dụng mức giá mẫu 15.000 ₫ cho 3 lượt và 40.000 ₫ cho 10 lượt. Giỏ hàng lưu trên trình duyệt theo tài khoản. Backend tính lại giá và lưu nội dung đơn. Lượt được cộng đúng một lần khi backend xác minh kết quả thành công có chữ ký hợp lệ từ IPN, URL quay lại hoặc QueryDR. Để đối soát đơn cũ bằng QueryDR, mở đơn trong **Lịch sử mua lượt** rồi bấm **Kiểm tra lại**.

Đặt `Vnpay:PaymentUrl` theo URL Sandbox cấp cho merchant. Backend dùng cùng tên miền cho checkout và tra cứu QueryDR. Nếu merchant đã đổi, cần dùng cấu hình Sandbox gốc để tra cứu các đơn đã được tạo bằng merchant cũ.

Backend dùng chung bộ nhận diện kỹ năng với danh sách gợi ý. Từng yêu cầu được phân loại thành khớp, khớp một phần, chưa có dẫn chứng hoặc cần đối chiếu. Các đoạn được dẫn nguồn đã qua bộ lọc thông tin liên hệ. Bảng cosine có thể mở riêng để xem đóng góp của từng phần văn bản.

Khi không có nội dung nghề nghiệp để đối chiếu hoặc tin chưa nêu yêu cầu, hệ thống từ chối phân tích trước bước tính lượt. Với kết quả cũ từ phiên bản 1 đến 3, hệ thống kiểm tra dấu vân tay nội dung theo phiên bản tương ứng. Nếu tìm thấy kết quả đã trả phí cho cùng bằng chứng và ngôn ngữ, hệ thống cập nhật lại theo quy tắc mới mà không trừ thêm lượt.

Chỉ một phân tích đang xử lý cho mỗi tài khoản. Lượt được trừ khi đã lưu được báo cáo. Yêu cầu thất bại giữ nguyên số lượt. Chạy lại trên cùng tin, cùng bằng chứng, cùng model và ngôn ngữ trả kết quả đã lưu.

## Kiểm tra

Bài kiểm tra `--defense-demo` chạy bộ đối chiếu cục bộ và IPN mô phỏng trên PostgreSQL riêng. Nó kiểm tra báo cáo có dẫn chứng, lỗi phân tích, yêu cầu đồng thời, dùng lại báo cáo, đơn nhiều gói, cách ly dữ liệu giữa tài khoản, chữ ký, số tiền và việc cộng lượt khi VNPay gửi lại kết quả. Khi diễn tập với CV giả lập, chạy thêm một vòng qua giao diện VNPay Sandbox để xác minh cấu hình IPN.
