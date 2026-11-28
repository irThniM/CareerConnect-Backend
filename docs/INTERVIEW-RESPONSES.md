# Phản hồi lịch phỏng vấn

**Tài liệu lịch sử, đã ngừng áp dụng từ 05/11/2026.** Hai bên hiện tự liên hệ; API phản hồi lịch và cập nhật kết quả tuyển dụng cũ trả 410. Dữ liệu trước đây được giữ. Xem [thiết kế đang dùng](JOB-PUBLICATION.md). Nội dung bên dưới ghi lại triển khai cũ.

Nhà tuyển dụng tiếp tục tạo hoặc thay lịch qua API cập nhật trạng thái ứng tuyển hiện có. Ứng viên phản hồi trong trang **Đã ứng tuyển**; nhà tuyển dụng xem kết quả tại danh sách ứng viên của tin và bấm **Làm mới** để lấy dữ liệu mới nhất.

## API

`PUT /api/interviews/{interviewId}/response`, yêu cầu Bearer token của ứng viên sở hữu hồ sơ ứng tuyển:

```json
{
  "response": "CONFIRMED",
  "responseNote": "Tôi sẽ tham gia đúng giờ."
}
```

`response` nhận `CONFIRMED` hoặc `DECLINED`; ghi chú tùy chọn, tối đa 1000 ký tự. Thành công trả thông tin lịch, trạng thái, ghi chú phản hồi và `respondedAt`.

| HTTP | Ý nghĩa |
| --- | --- |
| 200 | Đã lưu câu trả lời. |
| 400 | Lựa chọn/ghi chú không hợp lệ hoặc gửi `requestedNewTime` khi chức năng này chưa hỗ trợ. |
| 401 | Không xác thực được phiên đăng nhập. |
| 403 | Loại tài khoản không phải ứng viên. |
| 404 | Không có lịch thuộc hồ sơ của ứng viên này. |
| 409 | Lịch đã được trả lời, thay đổi, hủy, quá giờ hoặc hồ sơ không còn ở giai đoạn phỏng vấn. |

Chỉ lịch `PROPOSED` trong tương lai, thuộc application `INTERVIEW`, mới nhận phản hồi. Một lịch chỉ có một câu trả lời; gửi lặp kể cả cùng nội dung trả 409 và giao diện tải lại dữ liệu. Ứng viên xác nhận/từ chối cuộc hẹn không tự thay đổi trạng thái tuyển dụng `INTERVIEW`.

Phần cập nhật database kiểm tra lại chủ hồ sơ, trạng thái, thời gian và phiên bản lịch ngay trong câu UPDATE. Một phản hồi đến muộn không thể khôi phục lịch đã hủy. Khi nhà tuyển dụng thay lịch hoặc chuyển hồ sơ khỏi phỏng vấn, lịch `PROPOSED`/`CONFIRMED` bị hủy, vẫn giữ ghi chú và thời điểm phản hồi cũ. Gửi lại đúng lịch và ghi chú hiện tại giữ câu trả lời đã có.

## Kiểm tra demo

1. Ứng viên nộp hồ sơ vào tin đang mở.
2. Doanh nghiệp đúng công ty chuyển hồ sơ sang phỏng vấn, chọn thời gian trong tương lai và ghi chú địa điểm/link họp.
3. Ứng viên mở **Đã ứng tuyển**, chọn xác nhận hoặc từ chối, thêm ghi chú nếu cần.
4. Doanh nghiệp làm mới danh sách ứng viên, kiểm tra kết quả và ghi chú.
5. Doanh nghiệp đổi lịch; lịch cũ hiển thị đã hủy, lịch mới chờ phản hồi.
6. Kiểm tra ứng viên khác, lịch quá giờ, hồ sơ đã kết thúc và gửi phản hồi hai lần đều không làm thay đổi dữ liệu trái quy tắc.

Không thêm bảng/cột hoặc chạy migration. Chưa có đề nghị giờ mới từ ứng viên, hủy chủ động bởi ứng viên, thông báo email hoặc cập nhật thời gian thực.
