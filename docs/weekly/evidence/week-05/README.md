# Minh chứng tuần 5 — gRPC + PostgreSQL

Chạy ngày 2026-12-08 trên máy Linux của Claude: .NET SDK 10.0.115, PostgreSQL 16, cổng mặc định 5100/5101/5200. Chỉ dùng tên giả. Kết quả đầy đủ: [week05-tests.json](week05-tests.json).

> Đây là minh chứng do Claude chạy. Hãy chạy lại trên Windows với PostgreSQL 18 và thay tệp JSON bằng kết quả của chính bạn.

## 1. Tích hợp — 28/28 PASS

Kịch bản: [scripts/verify-week05.mjs](../../../../scripts/verify-week05.mjs), không cần package ngoài (ca N14 cần `@microsoft/signalr`).

| Ca | Nội dung | Mong đợi | Thực tế | Kết quả |
|---|---|---|---|---|
| N1 | GET / cho biết địa chỉ NumberingService | 200; http://localhost:5101 | 200; http://localhost:5101 | PASS |
| N2 | GET /doctors đọc từ PostgreSQL | 200; 4 bác sĩ | 200; 4 bác sĩ | PASS |
| N3 | POST lịch bác sĩ 1 → gRPC cấp số đồng bộ | 201; Location; Queued số 1 | 201; Queued số 1; Location=/appointments/e58c50a9-9f6f-467e-a7aa-0d090bf646e2; 19 ms | PASS |
| N4 | GET Location đọc lại từ PostgreSQL | 200; Queued số 1; visitDate 2026-11-11 | 200; Queued số 1; visitDate 2026-11-11 | PASS |
| N5 | Lịch thứ hai cùng bác sĩ, cùng ngày | 201; Queued số 2 | 201; Queued số 2 | PASS |
| N6 | 5 yêu cầu đồng thời tranh 2 chỗ của slot 3 (P01, P02) | 2 × 201 số {1,2}; 3 × 409 SLOT_FULL | 2 × 201 số {1,2}; 3 × 409 | PASS |
| N7 | Slot 2 đã hết chỗ | 409 SLOT_FULL | 409 SLOT_FULL | PASS |
| N8 | Slot không thuộc bác sĩ | 400 SLOT_DOCTOR_MISMATCH | 400 SLOT_DOCTOR_MISMATCH | PASS |
| N9 | Slot không tồn tại | 404 SLOT_NOT_FOUND | 404 SLOT_NOT_FOUND | PASS |
| N10 | Bác sĩ không tồn tại | 404 DOCTOR_NOT_FOUND | 404 DOCTOR_NOT_FOUND | PASS |
| N11 | Thiếu tên bệnh nhân | 400 INVALID_APPOINTMENT | 400 INVALID_APPOINTMENT | PASS |
| N12 | GET /queues/1 (ngày mặc định) | 200; 2026-11-11; số 1,2 Queued; lastIssuedNumber 2 | 200; 2026-11-11; số 1,2; last 2 | PASS |
| N13 | DELETE lịch A (P03): Cancelled, giữ số cũ, trả lại chỗ | 200; Cancelled số 1; slot 1 tăng 1 chỗ | 200; Cancelled số 1; slot 1: 1 → 2 | PASS |
| N14 | SignalR đẩy Cancelled tới nhóm của lịch A | 1 bản tin; status Cancelled | 1 bản tin; Cancelled | PASS |
| N15 | Hủy lần hai | 409 APPOINTMENT_ALREADY_CANCELLED | 409 APPOINTMENT_ALREADY_CANCELLED | PASS |
| N16 | Hủy lịch không tồn tại | 404 APPOINTMENT_NOT_FOUND | 404 APPOINTMENT_NOT_FOUND | PASS |
| N17 | Lịch mới sau khi hủy không dùng lại số 1 (P03) | 201; Queued số 3 | 201; Queued số 3 | PASS |
| N18 | Hàng đợi bỏ lịch đã hủy | số 2,3; queuedCount 2; lastIssuedNumber 3 | số 2,3; queued 2; last 3 | PASS |
| N19 | GET /queues lỗi tham số và bác sĩ | 400 INVALID_DATE; 404 DOCTOR_NOT_FOUND | 400 INVALID_DATE; 404 DOCTOR_NOT_FOUND | PASS |
| N20 | GraphQL tuần 4 đọc PostgreSQL | bác sĩ 1: remainingSeats 1, pending 0, queued 2, lastQueueNumber 3 | {"id":1,"remainingSeats":1,"pendingCount":0,"queuedCount":2,"lastQueueNumber":3} | PASS |
| R1 | Sau khi khởi động lại hai dịch vụ, lịch vẫn còn (N05) | 200 Queued số 2; 200 Cancelled số 1 | 200; Queued số 2; 200; Cancelled số 1 | PASS |
| R2 | Số tiếp theo nối dãy cũ, không bắt đầu lại từ 1 | 201; Queued số 4 | 201; Queued số 4 | PASS |
| F1 | POST khi NumberingService tắt | 503 NUMBERING_UNAVAILABLE (Unavailable); lịch PendingNumber vẫn được lưu | 503 NUMBERING_UNAVAILABLE (Unavailable); PendingNumber; 65 ms | PASS |
| F1b | Đọc lại lịch vừa lỗi cấp số | 200 PendingNumber, chưa có số | 200; PendingNumber | PASS |
| F1c | Lịch PendingNumber vẫn hủy được để trả chỗ | 200 Cancelled | 200; Cancelled | PASS |
| F2 | POST khi NumberingService chậm hơn deadline | 503 NUMBERING_UNAVAILABLE (DeadlineExceeded); lịch PendingNumber vẫn được lưu | 503 NUMBERING_UNAVAILABLE (DeadlineExceeded); PendingNumber; 3088 ms | PASS |
| F2b | Đọc lại lịch vừa lỗi cấp số | 200 PendingNumber, chưa có số | 200; PendingNumber | PASS |
| F2c | Lịch PendingNumber vẫn hủy được để trả chỗ | 200 Cancelled | 200; Cancelled | PASS |

Ghi chú:

- N3: cả vòng REST → PostgreSQL → gRPC → PostgreSQL → REST mất 19 ms trên máy thử.
- F2: API chờ đúng deadline 3 giây (3088 ms) rồi trả 503. Nhật ký NumberingService ([numbering-log-deadline.txt](numbering-log-deadline.txt)) ghi `Service method 'AssignNumber' canceled`. Như vậy deadline đã truyền sang server, server dừng chờ và rollback, không cấp số muộn. Kiểm tra cơ sở dữ liệu sau lượt chạy: lịch này không có số (`queue_number` null) và `queue_counters` không có dòng nào.
- Nhật ký API khi cấp số lỗi: [api-log-loi-cap-so.txt](api-log-loi-cap-so.txt).

## 2. Trình duyệt thật (Playwright, Chromium) — 4/4 đạt

| Ca | Thao tác | Quan sát |
|---|---|---|
| W1 | Đặt lịch bác sĩ 1, khung 08:00 | "Đã có số, chờ đến lượt khám", số 1, thông báo "Đã đặt lịch và đã có số thứ tự." ([ảnh](web-dat-lich.png)) |
| W2 | Bấm **Hủy lịch hẹn** | "Đã hủy", số 1 giữ nguyên, nút Hủy bị khóa, thông báo "Đã hủy lịch hẹn. Chỗ của khung giờ đã được trả lại." ([ảnh](web-huy-lich.png)) |
| W3 | Tắt NumberingService rồi đặt lịch | Lịch hiện "Đang chờ cấp số", "Chưa được cấp"; thông báo lỗi kèm `NUMBERING_UNAVAILABLE; HTTP 503`; nút Hủy vẫn dùng được ([ảnh](web-loi-cap-so.png)) |
| W4 | Khung 375 px | Không tràn ngang |

## 3. Build

`dotnet build ClinicQueue.slnx`: 0 cảnh báo, 0 lỗi. `node --check` cho `app.js` và `verify-week05.mjs`: đạt.

## Chạy lại trên máy bạn

Mỗi terminal đặt `$env:PGPASSWORD` trước. Đặt lại dữ liệu trước mỗi lượt `main` và `numbering-off`:

```powershell
psql -h localhost -U clinicqueue -d clinicqueue -f db/03-dat-lai-demo.sql
# chạy NumberingService và AppointmentApi (xem week-05.md), rồi:
npm install @microsoft/signalr --prefix $env:TEMP\signalr
node scripts/verify-week05.mjs main http://localhost:5100 $env:TEMP\signalr
# Ctrl+C cả hai dịch vụ, chạy lại cả hai, rồi:
node scripts/verify-week05.mjs restart
# Đặt lại dữ liệu, tắt NumberingService, rồi:
node scripts/verify-week05.mjs numbering-off
# Chạy NumberingService với $env:Numbering__SimulatedDelayMs = '5000', rồi:
node scripts/verify-week05.mjs numbering-slow
```
