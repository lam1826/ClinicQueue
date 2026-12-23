# Tuần 6 — RabbitMQ, QueueWorker và gọi lượt

Tuần 6 làm theo GT06 §6.3 (mẫu EduSubmit: `Submission.Api` → queue → `Grading.Worker`). Lời gọi gRPC đồng bộ của tuần 5 được thay bằng **job trong RabbitMQ**:

- `POST /appointments` lưu lịch `PendingNumber`, gửi job vào queue bền vững `clinicqueue.numbering.jobs` rồi trả **202 Accepted** ngay, không chờ cấp số.
- Tiến trình mới **ClinicQueue.QueueWorker** nhận job (manual ACK), cấp số trong PostgreSQL, rồi mới ACK.
- **F06 gọi lượt**: `POST /queues/{doctorId}/call-next` gửi lệnh vào queue `clinicqueue.queue.commands`; worker chuyển lượt đang khám sang `Completed`, gọi số nhỏ nhất còn `Queued` sang `InService` và cập nhật lượt đang phục vụ. Web có trang mới **Gọi lượt** (`/goi-luot.html`).
- Thư viện **ClinicQueue.Contracts** chứa tên queue và kiểu message dùng chung (GT06 tr. 8, 12).
- Lịch `PendingNumber` còn sót từ tuần 5 (do gRPC lỗi/chậm) **được cấp số lại** tự động khi API khởi động.

## Mở tài liệu theo thứ tự

1. GT06 §6.1 (tr. 1–5): MEP hàng đợi, temporal coupling, producer/worker, exchange.
2. GT06 §6.2 (tr. 6–11): connection/channel, `QueueDeclareAsync`, message bền vững, manual ACK/NACK, at-least-once.
3. TH06 (`Thuc_hanh_6_2_RabbitMQ.pdf`): hướng dẫn tham khảo. Các bước kiểm tra của TH06 (publish khi worker chưa chạy, quan sát Ready/Unacked, JSON lỗi, NACK, kill trước ACK, mất kết nối broker) được áp dụng vào ClinicQueue ở các ca Q, M, B và K trong minh chứng.
4. GT06 §6.3 (tr. 11–18): EduSubmit với Contracts/API/Worker. Đây là khuôn mẫu trực tiếp.

## Quyết định của tuần: bỏ NumberingService

Plan để ngỏ việc "giữ gRPC cho một chặng nội bộ hay bỏ như EduSubmit 6.3". Tuần này chọn **bỏ** `ClinicQueue.NumberingService`:

- Đề 09 ghi rõ "Queue Worker sinh số thứ tự". Nếu worker lại gọi gRPC sang NumberingService thì có thêm một tiến trình phải sống, thêm một điểm lỗi, mà không thêm giá trị.
- Toàn bộ logic cấp số (khóa dòng, `queue_counters`, P02/P04) được chuyển nguyên sang `QueueWorker/QueueDatabase.cs`.
- Mã tuần 5 vẫn còn trong lịch sử Git (commit "Tuan 5"), dùng để trình bày phần gRPC khi bảo vệ.

Nếu muốn giữ gRPC, phương án thay thế là worker gọi `AssignNumber` qua gRPC thay vì tự ghi PostgreSQL; phần còn lại của tuần 6 không đổi.

## Đối chiếu GT06 → ClinicQueue

| Giáo trình (EduSubmit) | ClinicQueue | Vị trí mã |
|---|---|---|
| `Contracts`: `QueueNames`, `GradingJobMessage` (tr. 8, 12) | `QueueNames` (2 queue), `AssignNumberJob`, `CallNextCommand`, `ContractJson` (JSON camelCase UTF-8), `RabbitMqSettings` | [src/ClinicQueue.Contracts](../../src/ClinicQueue.Contracts) |
| API trả `Results.Accepted` + `StatusUrl`, trạng thái Processing (tr. 13) | `202 Accepted`, `Location: /appointments/{id}`, trạng thái `PendingNumber` | [Program.cs](../../src/ClinicQueue.AppointmentApi/Program.cs) (`MapPost("/appointments"`) |
| Publisher mở connection mới mỗi lần gửi (tr. 14) | Một connection + channel dùng lại, mở lười; bật **publisher confirm** và `mandatory: true` | [RabbitMqPublisher.cs](../../src/ClinicQueue.AppointmentApi/Messaging/RabbitMqPublisher.cs) |
| `Persistent = true`, `MessageId`, queue durable (tr. 8, 15) | Giống; thêm `Type`, `Timestamp`, `ContentType` | như trên |
| Lưu trạng thái trong `ConcurrentDictionary` RAM (tr. 14–15) | PostgreSQL; job ghi vào **outbox** `numbering_requests` cùng giao dịch với lịch hẹn | [ClinicStore.cs](../../src/ClinicQueue.AppointmentApi/Data/ClinicStore.cs), [db/04-tuan6-hang-doi.sql](../../db/04-tuan6-hang-doi.sql) |
| Worker `autoAck: false`, xử lý rồi `BasicAckAsync` (tr. 16) | Giống; thêm `BasicQos(prefetch 1)`, NACK không requeue khi JSON hỏng, NACK requeue có trễ khi PostgreSQL tạm lỗi | [QueueConsumerService.cs](../../src/ClinicQueue.QueueWorker/QueueConsumerService.cs) |
| Worker chỉ log, chưa ghi kết quả (tr. 16, 18) | Worker ghi số/lượt vào PostgreSQL trong giao dịch, idempotent | [QueueDatabase.cs](../../src/ClinicQueue.QueueWorker/QueueDatabase.cs) |
| Chưa bắt `JsonException` (tr. 9, 16) | `ContractJson.TryDeserialize` trả null → NACK `requeue: false` | [ContractJson.cs](../../src/ClinicQueue.Contracts/ContractJson.cs) |
| `AutomaticRecoveryEnabled` (tr. 11) | Bật ở cả API và worker; worker thử kết nối lại với thời gian chờ tăng dần khi broker chưa sẵn sàng | như trên |

## Luồng đặt lịch mới

```mermaid
sequenceDiagram
    participant W as Web (5200)
    participant A as AppointmentApi (5100)
    participant DB as PostgreSQL
    participant Q as RabbitMQ (clinicqueue.numbering.jobs)
    participant K as QueueWorker
    W->>A: POST /appointments
    A->>DB: giao dịch: giữ chỗ (P01) + lịch PendingNumber + dòng outbox
    A->>Q: publish AssignNumberJob (persistent, chờ confirm)
    A->>DB: outbox.published_at = now()
    A-->>W: 202 Accepted, Location
    Q->>K: giao job (prefetch 1)
    K->>DB: giao dịch: FOR UPDATE, queue_counters + 1, Queued
    K->>Q: ACK
    W->>A: GET /appointments/{id} (mỗi giây, tối đa 20 lần)
    A-->>W: Queued, số thứ tự
```

Tuần 6 chưa có đường đẩy kết quả của worker về trình duyệt, nên Web **hỏi lại bằng GET** (GT06 tr. 18 cũng để client tự hỏi trạng thái). Tuần 7 thay việc này bằng sự kiện RabbitMQ → NotificationService → SignalR.

## Gọi lượt (F05, F06)

```mermaid
sequenceDiagram
    participant S as Trang Gọi lượt
    participant A as AppointmentApi
    participant Q as RabbitMQ (clinicqueue.queue.commands)
    participant K as QueueWorker
    participant DB as PostgreSQL
    S->>A: POST /queues/1/call-next?date=2026-11-11
    A->>Q: CallNextCommand (CommandId mới)
    A-->>S: 202 Accepted, Location /queues/1?date=...
    Q->>K: giao lệnh
    K->>DB: khóa queue_counters; ghi CommandId; InService→Completed; Queued nhỏ nhất→InService; serving_number
    K->>Q: ACK
    S->>A: GET /queues/1 (đọc lại)
```

**Chống gọi qua hai người (bổ sung 2026-12-15).** Hai lần bấm là hai `CommandId` khác nhau, nên `CommandId` chỉ chặn được message giao lại, không chặn được bấm lại. Trang Gọi lượt gửi thêm `expectedServing` (số đang thấy, hoặc `none`). Worker so với `serving_number` trong khóa; lượt đã đổi thì bỏ lệnh. Nhờ vậy bấm hai lần lúc worker tắt, hoặc hai nhân viên cùng bấm, chỉ tiến một lượt. Không gửi tham số này thì worker không kiểm tra.

Quy tắc: số đã hủy bị bỏ qua (P03); không còn ai chờ thì lượt đang khám chuyển `Completed` và `servingNumber` thành `null`; lệnh bị giao lại (cùng `CommandId`) không gọi thêm lượt.

## Ba lỗi phân tán được xử lý

| Tình huống | Hành vi | Ca kiểm thử |
|---|---|---|
| Worker tắt | POST vẫn 202; job nằm **Ready** trong queue; bật worker là xử lý hết backlog | Q2–Q4, M1 |
| Worker chết **trước khi ACK** | Message trở lại queue, worker sau nhận với cờ `redelivered`; vẫn chỉ một số | K1 |
| Message lặp hoặc hỏng | Lịch đã có số → bỏ qua; JSON hỏng → NACK không requeue, queue không kẹt | M4, M5, M9 |
| RabbitMQ tắt | POST vẫn 202, job nằm trong outbox; gọi lượt trả 503 rõ ràng; broker bật lại → outbox tự gửi, worker tự nối lại | B1–B4 |
| API tắt giữa lúc lưu và gửi | Dòng outbox `published_at IS NULL`; relay gửi lại khi API chạy lại | thiết kế, cùng đường với B4 |
| Lịch PendingNumber từ tuần 5 | Lúc khởi động, relay tạo job cho các lịch này | K2 |

ACK chỉ cho **at-least-once**, không phải exactly-once (GT06 câu 8). Tính đúng đến từ chỗ worker xử lý idempotent trong giao dịch PostgreSQL, không phải từ RabbitMQ.

## Chuẩn bị (một lần)

1. RabbitMQ có giao diện quản trị, chạy bằng Docker:

   ```powershell
   docker run -d --name clinicqueue-rabbit --hostname clinicqueue-rabbit -v clinicqueue-rabbit-data:/var/lib/rabbitmq -p 5672:5672 -p 15672:15672 rabbitmq:4-management
   ```

   `-v` giữ dữ liệu queue khi tạo lại container; `--hostname` cố định vì RabbitMQ đặt tên thư mục dữ liệu theo hostname.

   Mở http://localhost:15672 (guest/guest) để xem queue.
2. Thêm bảng tuần 6 và slot 4 vào CSDL đã có (an toàn khi chạy lại):

   ```powershell
   $psql = 'C:\Program Files\PostgreSQL\18\bin\psql.exe'
   & $psql -h localhost -U clinicqueue -d clinicqueue -f db/04-tuan6-hang-doi.sql
   & $psql -h localhost -U clinicqueue -d clinicqueue -f db/02-du-lieu-mau.sql
   ```

## Chạy và quan sát

Ba terminal, mỗi cái đặt `$env:PGPASSWORD` trước:

```powershell
dotnet run --project src/ClinicQueue.AppointmentApi --launch-profile http
dotnet run --project src/ClinicQueue.QueueWorker
dotnet run --project src/ClinicQueue.Client --launch-profile http
```

- http://localhost:5200: đặt lịch, số hiện sau khoảng 1 giây.
- http://localhost:5200/goi-luot.html: chọn bác sĩ, bấm **Gọi lượt tiếp**.
- Tắt worker (Ctrl+C), đặt vài lịch: trên trang quản trị RabbitMQ, `clinicqueue.numbering.jobs` có Ready tăng dần. Bật lại worker: Ready về 0, các lịch có số.
- Thử kill trước ACK: chạy worker với `$env:Worker__ProcessingDelayMs = '8000'`, đặt lịch, đóng cửa sổ worker trong 8 giây đó. Bật lại worker: log có `redelivered`.
- Hai worker cạnh tranh: mở hai terminal chạy worker, đặt 10 lịch vào slot 4 (bác sĩ 3): mỗi worker nhận một nửa.

## Kiểm thử trên Windows (2026-12-15, .NET 10.0.403, PostgreSQL 18, RabbitMQ 4)

23/23 ca tích hợp, 5/5 kịch bản lỗi (giết worker trước ACK, tắt PostgreSQL, hai worker, bấm gọi hai lần, lịch sót tuần 5), 5/5 ca trình duyệt. Xem [minh chứng](evidence/week-06/README.md). Lần này sửa hai lỗi của trang Gọi lượt: giữ nhầm ngày khi hàng trống và gọi qua hai người khi bấm lại.

## Lần chạy đầu (2026-12-09, Linux, .NET 10.0.115, PostgreSQL 16, RabbitMQ 3.12)

- Tích hợp: **21/21 PASS** qua `scripts/verify-week06.mjs` (4 mode).
- Kịch bản lỗi thủ công: kill trước ACK, lịch sót tuần 5, hai worker cạnh tranh: đạt.
- Trình duyệt (Chrome headless): đặt lịch → số tự hiện; trang Gọi lượt gọi được số 1; 0 lỗi JavaScript.

Chi tiết: [minh chứng tuần 6](evidence/week-06/README.md).

## Hồi quy với các tuần trước

- 6 API tối thiểu giữ nguyên đường dẫn. `POST /appointments` đổi từ `201` sang **`202`** (có chủ đích: kết quả có sau). Web xử lý cả hai.
- GraphQL tuần 4 và `DELETE` tuần 5 giữ nguyên. SignalR hub vẫn ở API, chỉ còn đẩy khi hủy lịch (tuần 7 chuyển sang NotificationService).
- `scripts/verify-week05.mjs` hết áp dụng (không còn NumberingService, không còn 201/503 khi cấp số).

## Giới hạn của mốc tuần 6

- Trình duyệt chưa được đẩy số/lượt mới; phải hỏi lại bằng GET (tuần 7).
- Chưa có dead-letter queue: message hỏng bị bỏ và chỉ còn dấu vết trong log.
- Lệnh gọi lượt không qua outbox: RabbitMQ tắt thì trả 503 để người dùng bấm lại.
- Chưa phân quyền cho trang Gọi lượt (ngoài phạm vi, plan §Phạm vi).
