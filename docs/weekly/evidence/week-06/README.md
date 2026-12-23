# Minh chứng tuần 6 — RabbitMQ + QueueWorker + gọi lượt

Chạy ngày 2026-12-09 trên máy thử của Claude: Linux, .NET SDK 10.0.115, PostgreSQL 16, RabbitMQ 3.12 (plugin quản trị). Cần chạy lại trên máy bạn (Windows, PostgreSQL 18, RabbitMQ 4 qua Docker).

## 0. Chạy trên Windows ngày 2026-12-15 — 23/23 ca tích hợp, 5/5 kịch bản lỗi, 5/5 ca trình duyệt

Môi trường: Windows 11, .NET SDK 10.0.403, PostgreSQL 18.6 (cụm tạm), RabbitMQ 4 (container Docker tạm), cổng riêng, tên giả. Kết quả thô: [week06-tests-windows.json](week06-tests-windows.json). Gồm 21 ca cũ ở mục 1 và hai ca mới:

| Ca | Nội dung | Thực tế |
|---|---|---|
| M13 | Bấm gọi lượt hai lần khi màn hình chưa đổi (hai `CommandId`, cùng `expectedServing`) | 202, 202; chỉ số 1 `InService`, số 2 vẫn `Queued` |
| M14 | `expectedServing=abc` | 400 `INVALID_EXPECTED_SERVING` |

| Kịch bản | Cách thử | Kết quả |
|---|---|---|
| K1 | Giết worker trước ACK (trang quản trị báo Unacked 1) | Message giao lại (`redelivered`), cấp đúng số 1 |
| K4 | Tắt PostgreSQL khi worker đang nhận job: NACK `requeue=true`, bật lại PostgreSQL | Log `Requeue sau 2 giay`; sau khi PostgreSQL chạy lại, lịch nhận số 2 |
| K5 | Bấm gọi lượt hai lần khi worker đang tắt, rồi bật worker | Chỉ số 1 vào khám, số 2 vẫn chờ; lệnh thứ hai bị bỏ qua |
| K3 | Hai worker cạnh tranh 10 job | Số 1–10 không trùng; chia 5 và 5 |
| K2 | Lịch `PendingNumber` sót từ tuần 5, không có dòng outbox | Được cấp số 1 khi API khởi động |

| Trình duyệt | Quan sát |
|---|---|
| Chọn bác sĩ ở trang Gọi lượt khi hàng trống, rồi mới đặt hai lịch | Trang chuyển từ ngày 15/12 sang 11/11; gọi đúng số 1 |
| Bấm đúp "Gọi lượt tiếp" ba lượt liền | Lần lượt: số 1, số 2, hết người chờ. Không qua hai người |
| Bấm gọi khi chưa ai có số | "Chưa có ai đã có số để gọi.", không gửi lệnh |
| Đặt lịch khi worker tắt, rồi bật worker | "Đang chờ cấp số", sau đó số tự hiện không cần tải lại |
| Khung 375 px | Không tràn ngang; menu 4 mục vừa một hàng |

Các mục dưới đây là lần chạy đầu trên Linux ngày 2026-12-09, trước khi thêm `expectedServing`.

## 1. Tích hợp — 21/21 PASS (Linux, 2026-12-09)

Lệnh: `node scripts/verify-week06.mjs <mode>`. Kết quả thô: [week06-tests.json](week06-tests.json).

| Ca | Mode | Nội dung | Mong đợi | Thực tế | KQ |
|---|---|---|---|---|---|
| Q1 | worker-off | GET / cho biết tên hai queue | clinicqueue.numbering.jobs; clinicqueue.queue.commands | clinicqueue.numbering.jobs; clinicqueue.queue.commands | PASS |
| Q2 | worker-off | POST khi worker tắt → 202 Accepted ngay, chưa có số | 202; Location; PendingNumber; < 3 giây | 202; PendingNumber; Location=/appointments/dc52cd2e-20ab-4569-a378-0d5a44636dcb; 14 ms | PASS |
| Q3 | worker-off | Job nằm chờ trong queue bền vững (Ready) | Ready 3; consumers 0 | Ready 3; Unacked 0; consumers 0 | PASS |
| Q4 | worker-off | Đọc lại sau 6 giây: vẫn PendingNumber (không ai xử lý) | 200 PendingNumber | 200; PendingNumber | PASS |
| Q5 | worker-off | Hủy lịch C khi job còn trong queue | 200 Cancelled | 200; Cancelled | PASS |
| M1 | main | Bật worker: backlog được xử lý theo thứ tự | A số 1, B số 2 (Queued) | 200; Queued số 1; 200; Queued số 2 | PASS |
| M2 | main | Job của lịch đã hủy không cấp số (P04) | Cancelled, chưa có số | 200; Cancelled | PASS |
| M3 | main | Đặt lịch khi worker chạy: 202 rồi có số sau vài trăm ms | 202 PendingNumber → Queued số 3 | 202; PendingNumber → 200; Queued số 3 | PASS |
| M4 | main | Job lặp cho lịch đã có số → không cấp số thứ hai (P02) | A vẫn số 1; lastIssuedNumber 3 | 200; Queued số 1; last 3 | PASS |
| M5 | main | Message hỏng bị loại (NACK requeue=false), job sau vẫn chạy | 2 message hỏng đã vào queue; E Queued số 1; Ready 0, Unacked 0 | routed true,true; 200; Queued số 1; Ready 0, Unacked 0 | PASS |
| M6 | main | Trước khi gọi: chưa ai được phục vụ | serving null; 1,2,3 Queued | serving null; 1:Queued,2:Queued,3:Queued | PASS |
| M7 | main | Gọi lượt lần 1 → 202; số 1 InService | 202; serving 1; 1:InService,2:Queued,3:Queued | 202 (Location /queues/1?date=2026-11-11); serving 1; 1:InService,2:Queued,3:Queued | PASS |
| M8 | main | Không hủy được lịch đang khám (P03) | 409 APPOINTMENT_CANNOT_CANCEL | 409 APPOINTMENT_CANNOT_CANCEL | PASS |
| M9 | main | Lệnh gọi lượt lặp (cùng CommandId) chỉ tiến 1 lượt; bỏ qua số 2 đã hủy | A Completed; serving 3; 3:InService | A Completed; serving 3; 3:InService | PASS |
| M10 | main | Gọi khi không còn ai chờ: số 3 Completed, serving null | serving null; hàng đợi rỗng; D Completed | serving null; ; D Completed | PASS |
| M11 | main | Gọi lượt sai tham số | 404 DOCTOR_NOT_FOUND; 400 INVALID_DATE | 404 DOCTOR_NOT_FOUND; 400 INVALID_DATE | PASS |
| M12 | main | Số mới sau khi đã gọi hết vẫn nối dãy (P02) | Queued số 4 | 200; Queued số 4 | PASS |
| B1 | broker-off | RabbitMQ tắt: POST vẫn 202, lịch + job nằm trong outbox | 202 PendingNumber | 202; PendingNumber; 62 ms | PASS |
| B2 | broker-off | RabbitMQ tắt: gọi lượt trả 503 rõ ràng | 503 QUEUE_BROKER_UNAVAILABLE | 503 QUEUE_BROKER_UNAVAILABLE | PASS |
| B3 | broker-off | Đọc lịch vẫn được (chỉ cần PostgreSQL) | 200 PendingNumber | 200; PendingNumber | PASS |
| B4 | broker-back | RabbitMQ bật lại: outbox tự gửi job, worker tự nối lại và cấp số | Queued (trong 60 giây) | 200; Queued số 2 | PASS |

Điều kiện từng mode: `worker-off` (CSDL vừa đặt lại, worker tắt) → `main` (bật worker) → `broker-off` (tắt RabbitMQ) → `broker-back` (bật lại RabbitMQ, giữ nguyên API và worker).

## 2. Kịch bản lỗi thủ công

| Ca | Kịch bản | Kết quả | Log |
|---|---|---|---|
| K1 | Worker chạy với `Worker__ProcessingDelayMs=8000`; đặt lịch; sau 6 giây trang quản trị báo `Ready 0, Unacked 1`; `kill -9` worker; bật worker thường | Lịch vẫn PendingNumber khi worker chết; worker mới nhận message với cờ `redelivered` và cấp **số 1** (một lần duy nhất) | [worker-log-kill-truoc-ack.txt](worker-log-kill-truoc-ack.txt) |
| K2 | Chèn thẳng vào CSDL một lịch `PendingNumber` không có dòng outbox (giống lịch sót từ tuần 5), khởi động lại API | Log `Tao job cap so cho 1 lich PendingNumber con sot lai`, sau đó lịch `Queued` số 1 | [api-log-outbox-lich-sot.txt](api-log-outbox-lich-sot.txt) |
| K3 | Hai worker (`ProcessingDelayMs=500`), 10 lịch vào slot 4 | Mỗi worker 5 job (luân phiên 1,3,5,7,9 / 2,4,6,8,10); hàng đợi đủ số 1–10, không trùng | [hai-worker-canh-tranh.txt](hai-worker-canh-tranh.txt) |

Log worker của lần chạy chính: [worker-log-main.txt](worker-log-main.txt) (thấy job lặp bị bỏ qua, 2 message hỏng bị loại, các lần gọi lượt).

## 3. Trình duyệt (Playwright + Chrome headless) — đạt

| Ca | Nội dung | Kết quả |
|---|---|---|
| W1 | Trang chủ: chọn bác sĩ 1, slot 1, đặt lịch | Số 1 hiện, trạng thái "Đã có số, chờ đến lượt khám" |
| W2 | Trang Gọi lượt: chọn bác sĩ 1, bấm Gọi lượt tiếp | Đang phục vụ: — → 1, "Mời số 1 vào khám." |
| W3 | Trang bệnh nhân sau khi được gọi | Vẫn hiện "Đã có số…" vì tuần 6 chưa đẩy lượt mới về trình duyệt (tuần 7 xử lý) |
| W4 | Lỗi JavaScript | 0 |

Ảnh: [week06-dat-lich.png](week06-dat-lich.png), [week06-goi-luot.png](week06-goi-luot.png).

## 4. Build

`dotnet build ClinicQueue.slnx`: 0 lỗi, 0 cảnh báo (4 project: AppointmentApi, Client, Contracts, QueueWorker).

## Chạy lại trên máy bạn

```powershell
$psql = 'C:\Program Files\PostgreSQL\18\bin\psql.exe'
& $psql -h localhost -U clinicqueue -d clinicqueue -f db/03-dat-lai-demo.sql
# API chạy, worker TẮT:
node scripts/verify-week06.mjs worker-off
# bật worker, rồi:
node scripts/verify-week06.mjs main
# docker stop clinicqueue-rabbit, rồi:
node scripts/verify-week06.mjs broker-off
# docker start clinicqueue-rabbit, rồi (trong 1 phút):
node scripts/verify-week06.mjs broker-back
```
