# Đánh giá ClinicQueue đến tuần 5 · 12/12/2026

**Đạt mốc thực hành dự án tuần 5.** Đánh giá trên main 005c77c cùng các sửa đổi client chưa commit. GitHub main cũng đang ở 005c77c. Đối chiếu hướng dẫn chung, đề 09, phần ứng dụng các chương 1–5 và kỹ thuật thực hành tương ứng. Không chấm các bài nộp lớp riêng.

| Mốc | Kết quả |
| --- | --- |
| 1–2 | Web và API tách tiến trình. REST, DTO, validation, mã lỗi, Location. Bản hiện tại có đủ sáu đường dẫn tối thiểu của đề. |
| 3 | Hub, nhóm theo lịch hẹn, kết nối lại. Ca N14 nhận bản tin hủy qua SignalR. |
| 4 | GraphQL đơn giản theo bài thực hành, truy vấn tổng quan lấy dữ liệu PostgreSQL. N20 đạt. |
| 5 | Đúng hướng chương 5 §5.3 và TH05. REST gọi NumberingService qua gRPC, có .proto, giới hạn thời gian, xử lý lỗi. Hủy lịch trả chỗ, số không tái sử dụng. |

## Kiểm chứng trên Windows

- Build .NET SDK 10.0.403 vào thư mục tạm, 3 project, 0 lỗi và 0 cảnh báo.
- PostgreSQL 18 tạm, API và gRPC trên cổng riêng, tên giả. Chạy scripts/verify-week05.mjs với SignalR 10.0.11. Đạt 28/28 gồm main 20, restart 2, numbering-off 3, numbering-slow 3. N6 cho 5 yêu cầu tranh 2 chỗ, chỉ 2 yêu cầu thành công. Cụm tạm đã dừng.
- Chưa thử giao diện trình duyệt sau các thay đổi cục bộ trong 5 file wwwroot. Bộ kiểm tra này không thay thế phần demo Web.

## Lưu ý trước khi phát triển tiếp

- src/ClinicQueue.AppointmentApi/Program.cs dòng 109–153 lưu lịch trước khi gọi gRPC. Khi dịch vụ tắt, 503 vẫn kèm mã lịch đã giữ chỗ. Dùng mã đó tra cứu hoặc hủy. Không gửi POST thay thế một cách tự động. Đây là giới hạn đã nêu ở tuần 5, tuần 6 xử lý bằng hàng đợi.
- src/ClinicQueue.AppointmentApi/Data/ClinicStore.cs dòng 304 lấy số lớn nhất mọi ngày, trong khi tong-quan.html dòng 48 ghi “Số cấp gần nhất”. Khi thêm ngày khám mới và đánh số lại, nên lọc theo ngày và ghi rõ ngày đang xem.
- Tám chức năng toàn đề còn cần luồng RabbitMQ, worker, gọi lượt, phát sự kiện, Notification Service và triển khai Compose ở các mốc sau. Không tính các phần đó là thiếu ở tuần 5.
- Giữ riêng thay đổi giao diện chưa commit khi tích hợp lịch sử mới. Không tự ghi đè bằng bản khác.

