# Tuần 5 — gRPC nội bộ cấp số và PostgreSQL

Tuần 5 làm theo GT05 §5.3 (mẫu EduSubmit): **REST ở biên, gRPC ở bên trong**. Trình duyệt vẫn gọi `POST /appointments` bằng JSON như cũ. AppointmentApi lưu lịch vào PostgreSQL rồi gọi dịch vụ mới **ClinicQueue.NumberingService** qua gRPC để cấp số thứ tự, chờ kết quả và trả về cho trình duyệt. Phần cấp số mô phỏng của tuần 3 (`SimulateNumberingAsync`) đã bị bỏ.

Cùng tuần này, dữ liệu chuyển từ RAM sang PostgreSQL theo [data-model.md](../sdlc/course-project/data-model.md), áp dụng P01–P03 đã chốt ngày 2026-12-08. API có thêm `DELETE /appointments/{id}` và `GET /queues/{doctorId}`, nên đã đủ **6 API tối thiểu** của đề 09.

gRPC không phải yêu cầu bắt buộc của đề tài 09. Đây là phần vận dụng theo giáo trình (quyết định ngày 2026-11-17).

> **Từ tuần 6**, NumberingService đã được thay bằng QueueWorker. Các liên kết tới `src/ClinicQueue.NumberingService` và số dòng trong tài liệu này đúng với commit `005c77c`; xem mã bằng `git show 005c77c:src/ClinicQueue.NumberingService/Services/NumberingGrpcService.cs`.

## Mở tài liệu theo thứ tự

1. GT05 §5.1 (trang 1–7): RPC, client stub/server stub, ba trụ cột của gRPC, `.proto`, API hướng khách và API nội bộ.
2. GT05 §5.2 (trang 7–13): CalcGrpc, gồm sinh mã từ `.proto`, `AddGrpc`/`MapGrpcService`, `GrpcChannel`, `RpcException`, deadline và hủy.
3. TH05 (`Thuc_hanh_5_2_CalcGrpc.pdf`): hướng dẫn chi tiết các bước làm gRPC, dùng để tham khảo như giáo trình. Các bước kiểm tra của TH05 (bốn phép tính, lỗi tham số, deadline, hủy, mất kết nối, khởi động lại) được áp dụng vào ClinicQueue ở các ca N, R, F trong minh chứng.
4. GT05 §5.3 (trang 14–19): EduSubmit với `Grading.GrpcService` và `Submission.Api`. Đây là khuôn mẫu trực tiếp cho tuần này.

## Đối chiếu GT05 → ClinicQueue

| Giáo trình (EduSubmit) | ClinicQueue | Vị trí mã |
|---|---|---|
| `grading.proto`: `GradingService.GradeSubmission` | `numbering.proto`: `QueueNumbering.AssignNumber`; reply có `queue_number`, `status`, `updated_at` (Timestamp), `newly_assigned`, `visit_date` | [numbering.proto](../../src/ClinicQueue.NumberingService/Protos/numbering.proto) |
| `GrpcServices="Server"` trong Grading, `"Client"` trong API, cùng một tệp | Giống hệt: API trỏ `Include` tới tệp `.proto` của NumberingService | [AppointmentApi.csproj](../../src/ClinicQueue.AppointmentApi/ClinicQueue.AppointmentApi.csproj) |
| `GradingService : GradingServiceBase` chấm điểm giả lập | `NumberingGrpcService : QueueNumberingBase` cấp số thật trong PostgreSQL: khóa dòng lịch hẹn, tăng `queue_counters`, chuyển `PendingNumber → Queued` | [NumberingGrpcService.cs:44](../../src/ClinicQueue.NumberingService/Services/NumberingGrpcService.cs:44) |
| `Divide` chia 0 → `InvalidArgument` | Mã lịch sai → `InvalidArgument`; không có lịch → `NotFound`; lịch đã hủy → `FailedPrecondition`; lịch đã có số → trả lại số cũ | [NumberingGrpcService.cs:20](../../src/ClinicQueue.NumberingService/Services/NumberingGrpcService.cs:20) |
| Channel singleton tới `http://localhost:5101` ghi cứng | Cùng cổng 5101 nhưng đọc từ `Numbering:GrpcAddress`, như ghi chú trang 19 khuyên | [Program.cs:41](../../src/ClinicQueue.AppointmentApi/Program.cs:41) |
| `await gradingClient.GradeSubmissionAsync(...)`, chưa có deadline hay catch (trang 18) | Có deadline `Numbering:DeadlineSeconds` (3 giây), truyền `RequestAborted`, bắt `RpcException` | [Program.cs:123](../../src/ClinicQueue.AppointmentApi/Program.cs:123), [Program.cs:135](../../src/ClinicQueue.AppointmentApi/Program.cs:135) |
| Dừng Grading thì API lỗi 500 (trang 19) | Trả 503 `NUMBERING_UNAVAILABLE`, kèm lịch đã lưu ở trạng thái `PendingNumber` | [Program.cs:135](../../src/ClinicQueue.AppointmentApi/Program.cs:135) |

## Luồng đặt lịch mới

```mermaid
sequenceDiagram
    participant W as Web (5200)
    participant A as AppointmentApi (5100)
    participant DB as PostgreSQL
    participant N as NumberingService (5101, gRPC)
    W->>A: POST /appointments (JSON)
    A->>DB: giao dịch 1: UPDATE slots ... remaining_seats > 0; INSERT patient, appointment (PendingNumber)
    A->>N: AssignNumber(appointment_id), deadline 3 s
    N->>DB: giao dịch 2: SELECT ... FOR UPDATE; queue_counters + 1; UPDATE Queued
    N-->>A: AssignNumberReply (số, Queued)
    A-->>W: 201 Created + Location, Queued, số thứ tự
    A--)W: SignalR AppointmentStatusChanged (tab khác đang theo dõi)
```

Nếu gRPC lỗi (dịch vụ tắt: `Unavailable`; chậm quá 3 giây: `DeadlineExceeded`), giao dịch 1 đã commit nên lịch vẫn tồn tại và vẫn giữ chỗ. API trả **503** kèm lịch `PendingNumber`. Web hiện lịch đó, báo lỗi và cho phép đọc lại hoặc hủy. Đây chính là điểm yếu của gọi đồng bộ: dịch vụ phía sau gặp sự cố thì người dùng thấy lỗi ngay, còn lịch phải chờ người cấp số lại. Tuần 6 dùng RabbitMQ để giải quyết, vì hàng đợi giữ yêu cầu cho tới khi worker chạy lại.

## Quy tắc P01–P03 trong mã

- **P01, giữ chỗ:** một câu `UPDATE slots SET remaining_seats = remaining_seats - 1 WHERE ... remaining_seats > 0` ([ClinicStore.cs:82](../../src/ClinicQueue.AppointmentApi/Data/ClinicStore.cs:82)). Ca N6: 5 yêu cầu đồng thời tranh 2 chỗ thì đúng 2 được nhận, 3 nhận 409.
- **P02, số thứ tự:** `INSERT ... ON CONFLICT DO UPDATE SET last_number = last_number + 1 RETURNING` trên `queue_counters`, cùng chỉ mục duy nhất `(doctor_id, visit_date, queue_number)`.
- **P03, hủy:** chỉ khi `PendingNumber` hoặc `Queued`; giữ số cũ trong bản ghi, trả lại chỗ, không cấp lại số ([ClinicStore.cs:162](../../src/ClinicQueue.AppointmentApi/Data/ClinicStore.cs:162)). Ca N17: sau khi hủy số 1, lịch mới nhận số 3.
- **P04:** cả hủy lịch lẫn cấp số đều `SELECT ... FOR UPDATE` dòng lịch hẹn, nên không thể vừa hủy vừa nhận số.

## Khác giáo trình và vì sao

1. Tên service trong `.proto` là `QueueNumbering`, không phải `Numbering`. Lý do: mã sinh ra cho `service Numbering` đặt trong namespace `ClinicQueue.Numbering.Grpc` thì C# hiểu nhầm `Numbering` là namespace `ClinicQueue.Numbering` (lỗi CS0234 khi build lần đầu).
2. NumberingService có độ trễ giả lập `Numbering:SimulatedDelayMs` (mặc định 0) để thử deadline, giống cách thử "server chậm" của TH05.
3. Mật khẩu PostgreSQL không nằm trong `appsettings.json`. Npgsql đọc biến môi trường `PGPASSWORD`.
4. GraphQL tuần 4 giờ đọc một câu SQL tổng hợp. Trường tính toán không còn "chỉ chạy khi được hỏi". Với 4 bác sĩ, đánh đổi này chấp nhận được.
5. `POST /appointments` trả `Queued` có số ngay, không còn `PendingNumber` rồi đợi 2 giây như tuần 3. SignalR vẫn đẩy thay đổi khi cấp số và khi hủy.

## Chuẩn bị PostgreSQL (một lần)

PostgreSQL 18 đã chạy ở cổng 5432 trên máy. Tại thư mục dự án:

```powershell
psql -U postgres -h localhost -f db/00-tao-csdl.sql      # hỏi mật khẩu cho tài khoản clinicqueue
$env:PGPASSWORD = '<mật khẩu vừa đặt>'
psql -h localhost -U clinicqueue -d clinicqueue -f db/01-schema.sql
psql -h localhost -U clinicqueue -d clinicqueue -f db/02-du-lieu-mau.sql
```

`$env:PGPASSWORD` chỉ sống trong cửa sổ PowerShell hiện tại, nên đặt lại ở mỗi terminal chạy dịch vụ.

## Chạy và quan sát

Ba terminal, mỗi terminal đặt `$env:PGPASSWORD` trước:

```powershell
dotnet run --project src/ClinicQueue.NumberingService --launch-profile http   # 5101, gRPC
dotnet run --project src/ClinicQueue.AppointmentApi --launch-profile http     # 5100, REST + SignalR + GraphQL
dotnet run --project src/ClinicQueue.Client --launch-profile http             # 5200, Web
```

1. Mở http://localhost:5200, đặt lịch bác sĩ 1, khung 08:00. Số thứ tự hiện ngay. Terminal NumberingService ghi `Cap so 1 cho lich ...`.
2. Bấm **Hủy lịch hẹn**. Trạng thái thành "Đã hủy", số giữ nguyên, khung giờ được trả lại chỗ.
3. Tắt NumberingService (Ctrl+C) rồi đặt lịch. Web báo lỗi HTTP 503 `NUMBERING_UNAVAILABLE`, lịch hiện "Đang chờ cấp số". Terminal API ghi `Goi NumberingService that bai ... Unavailable`.
4. Chạy lại NumberingService với `$env:Numbering__SimulatedDelayMs = '5000'`, đặt lịch: sau khoảng 3 giây nhận 503 `DeadlineExceeded`. Terminal NumberingService ghi `Service method 'AssignNumber' canceled`, tức deadline đã truyền sang server và server đã dừng.
5. Tắt rồi bật cả hai dịch vụ, tra cứu lại mã lịch: dữ liệu còn nguyên. Lịch mới nối tiếp dãy số cũ.

Các request mẫu nằm trong [week-05.http](week-05.http).

## Kiểm thử đã chạy (2026-12-08, Linux, .NET 10.0.115, PostgreSQL 16)

[Minh chứng chi tiết](evidence/week-05/README.md): 28/28 ca tích hợp PASS (`scripts/verify-week05.mjs`), 4/4 ca trình duyệt đạt, build 0 cảnh báo, 0 lỗi.

Các ca này chạy trên máy của Claude. Bạn cần chạy lại trên Windows với PostgreSQL 18 để có minh chứng của chính mình.

## Hồi quy với các tuần trước

- `scripts/verify-signalr.mjs` (tuần 3) và ca G5–G6 của `scripts/verify-graphql.mjs` (tuần 4) chờ trạng thái `PendingNumber` rồi đợi cấp số mô phỏng sau 2 giây. Tuần 5 đã cố ý bỏ hành vi này, nên các ca đó **không còn áp dụng**. Phần SignalR được kiểm lại bằng ca N14 (hủy lịch được đẩy tới đúng nhóm). Phần GraphQL được kiểm lại bằng ca N20.
- `scripts/verify-client.cjs` (tuần 2) dùng cấu hình `Numbering__SimulatedDelaySeconds`, không còn tồn tại. Các ca trình duyệt của tuần 5 thay thế phần này.

## Giới hạn của mốc tuần 5

- Cấp số vẫn **đồng bộ**: NumberingService tắt thì đặt lịch trả 503. Lịch `PendingNumber` bị bỏ lại không được tự động cấp số lại. Tuần 6 giải quyết bằng RabbitMQ và QueueWorker.
- Chưa có gọi lượt (`InService`, `Completed`, F06). `servingNumber` trong `GET /queues` luôn là `null`.
- Hai dịch vụ dùng chung một cơ sở dữ liệu (đúng phạm vi học tập, GT09 tr. 3). Chưa có migration tự động: lược đồ chạy bằng `psql`.
- Chưa có project test .NET. Kiểm thử là kịch bản Node gọi API thật.

## Việc của người học

1. Đọc GT05 và TH05 theo thứ tự ở trên để hiểu từng bước.
2. Tạo cơ sở dữ liệu trên máy, chạy ba dịch vụ, làm lại 5 bước quan sát.
3. Chạy `scripts/verify-week05.mjs` theo hướng dẫn trong [minh chứng](evidence/week-05/README.md), so với kết quả ở đây.
4. Trả lời câu hỏi ôn tập trong `Giai_thich/On_tap_Tuan5.md`.
5. Kiểm tra lịch sử commit tuần 5 rồi tự push lên GitHub.
