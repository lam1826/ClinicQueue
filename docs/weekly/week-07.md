# Tuần 7 — Sự kiện RabbitMQ và NotificationService

Tuần 7 làm theo GT07 §7.3 (EduSubmit: worker phát `SubmissionGraded`, `Notification.Api` nhận rồi đẩy SignalR). Sau tuần này ClinicQueue có đủ kiến trúc tối thiểu của đề 09:

```text
Web -> AppointmentApi -> PostgreSQL
            |
            v
        RabbitMQ (job/lệnh) -> QueueWorker -> PostgreSQL
                                   |
                                   v
                      RabbitMQ (sự kiện) -> NotificationService -> SignalR -> Web
```

- **QueueWorker phát sự kiện** lên topic exchange bền vững `clinicqueue.events` sau mỗi lần cấp số hoặc gọi lượt. AppointmentApi phát `appointment.cancelled` khi hủy lịch.
- Tiến trình mới **ClinicQueue.NotificationService** (cổng 5102) có queue bền vững riêng `clinicqueue.notification.events`, bỏ sự kiện trùng theo `EventId`, rồi đẩy SignalR tới nhóm của lịch hẹn và nhóm của hàng đợi.
- **Hub SignalR rời AppointmentApi**, đúng kế hoạch từ tuần 3. API chỉ còn REST và GraphQL.
- Trang bệnh nhân tự chuyển sang **Đang khám** khi được gọi. Trang Gọi lượt tự cập nhật khi có người mới có số, hủy hoặc được gọi, kể cả khi máy khác bấm gọi.
- Tuần này **không thêm bảng hay tệp SQL nào**.

## Mở tài liệu theo thứ tự

1. GT07 §7.1 (tr. 1–6): pub/sub, lệnh khác sự kiện, kiến trúc hướng sự kiện, các mức phụ thuộc.
2. GT07 §7.2 (tr. 7–13): topic exchange, `*` và `#`, hợp đồng sự kiện (EventId, Version), subscriber khử trùng, cầu nối SignalR.
3. TH07 (`Thuc_hanh_7_2_EventDriven_PubSub.pdf`): xem bảng đối chiếu bên dưới.
4. GT07 §7.3 (tr. 14–24): EduSubmit năm project. Đây là khuôn mẫu trực tiếp.

## Đối chiếu GT07 → ClinicQueue

| Giáo trình (EduSubmit) | ClinicQueue | Vị trí mã |
|---|---|---|
| `SubmissionGradedEvent`, exchange kiểu topic (tr. 15–16) | `AppointmentStatusChangedEvent`, `QueueServingChangedEvent`; routing key `appointment.numbered/called/completed/cancelled`, `queue.serving-changed` | [Events.cs](../../src/ClinicQueue.Contracts/Events.cs) |
| EventId mới mỗi lần phát, khử trùng bằng `ConcurrentDictionary` không giới hạn (tr. 10–12) | **EventId tất định**: băm từ lịch + trạng thái + thời điểm, nên phát lại cùng một thay đổi cho cùng EventId. Bộ nhớ khử trùng giữ 2000 mã gần nhất | [EventIds.cs](../../src/ClinicQueue.Contracts/EventIds.cs), [RecentEventIds.cs](../../src/ClinicQueue.NotificationService/RecentEventIds.cs) |
| Worker: chấm → phát → ACK (tr. 17–18) | Commit PostgreSQL → phát (chờ publisher confirm) → ACK. Message bị giao lại thì **phát lại** sự kiện, không bỏ qua | [QueueConsumerService.cs](../../src/ClinicQueue.QueueWorker/QueueConsumerService.cs), [QueueDatabase.cs](../../src/ClinicQueue.QueueWorker/QueueDatabase.cs) |
| Queue của Notification: durable, exclusive = false, autoDelete = false (tr. 19) | Giống; thêm `BasicQos` 20, NACK không requeue với sự kiện hỏng | [QueueEventSubscriber.cs](../../src/ClinicQueue.NotificationService/QueueEventSubscriber.cs) |
| Hub và nhóm theo SubmissionId (tr. 13, 20–21) | `WatchAppointment(id)` cho bệnh nhân; `WatchDoctorQueue(doctorId, date)` cho màn hình gọi lượt, để trống ngày là theo dõi mọi ngày | [QueueHub.cs](../../src/ClinicQueue.NotificationService/QueueHub.cs) |
| `NotificationStore` trong RAM và endpoint tra cứu (tr. 19) | Không lưu. Trạng thái gốc luôn đọc từ AppointmentApi: vào nhóm trước, rồi GET | [app.js](../../src/ClinicQueue.Client/wwwroot/app.js), [goi-luot.js](../../src/ClinicQueue.Client/wwwroot/goi-luot.js) |
| Client phân biệt địa chỉ API và Hub (tr. 21) | `/client-config` trả `apiBaseUrl` và `notificationHubUrl` | [Client/Program.cs](../../src/ClinicQueue.Client/Program.cs) |

## Đối chiếu TH07

TH07 yêu cầu ba project tự viết (`EventDrivenPractice`) làm bài nộp riêng của lớp. Bảng này chỉ cho biết kỹ thuật của từng bước xuất hiện ở đâu trong ClinicQueue.

| TH07 | Trong ClinicQueue | Ca |
|---|---|---|
| Bước 7: phát khi chưa có queue nào gắn vào | Sự kiện mất, REST vẫn đúng | N1, N2 |
| Bước 8, 10: queue riêng, định tuyến theo mẫu | Hai mẫu `appointment.*`, `queue.*`; key lạ bị RabbitMQ bỏ | E1, E12 |
| Bước 9: JSON lỗi → NACK `requeue=false` | Sự kiện hỏng bị loại, queue không kẹt | E11 |
| Bước 11: hai sự kiện cùng EventId | Đẩy một lần, lần sau đếm là trùng | E7, E8, E10 |
| Bước 12: Version 2 có thêm trường; queue bền vững | Subscriber cũ bỏ qua trường lạ; sự kiện chờ khi dịch vụ tắt | E9, F2, F3 |
| Bước 13: cầu nối subscriber → SignalR | Nhận sự kiện, chọn nhóm, đẩy qua hub, rồi ACK | E3, E4, E6 |

## Luồng gọi lượt đầu cuối

```mermaid
sequenceDiagram
    participant S as Trang Gọi lượt
    participant P as Trang bệnh nhân
    participant A as AppointmentApi
    participant Q as RabbitMQ
    participant K as QueueWorker
    participant N as NotificationService
    S->>A: POST /queues/1/call-next
    A->>Q: CallNextCommand (queue lệnh)
    A-->>S: 202
    Q->>K: giao lệnh
    K->>K: giao dịch PostgreSQL (đổi lượt)
    K->>Q: appointment.completed, appointment.called, queue.serving-changed
    K->>Q: ACK lệnh
    Q->>N: sự kiện (queue riêng của Notification)
    N-->>P: AppointmentStatusChanged → "Đang khám"
    N-->>S: QueueChanged (nhóm bác sĩ + ngày)
    N->>Q: ACK sự kiện
    S->>A: GET /queues/1 (đọc trạng thái gốc)
```

Bản tin SignalR chỉ báo "vừa có thay đổi". Trang Gọi lượt luôn đọc lại bằng GET, nên lỡ hay trùng một bản tin cũng không làm sai màn hình.

## Lệnh và sự kiện

| | Lệnh (tuần 6) | Sự kiện (tuần 7) |
|---|---|---|
| Ý nghĩa | "Hãy cấp số", "hãy gọi lượt" | "Lịch đã có số", "số 3 đã được gọi" |
| Đi qua | default exchange → **một** queue | topic exchange → **mỗi subscriber một queue** |
| Số bên nhận | Đúng một (các worker cạnh tranh nhau) | 0, 1 hoặc nhiều; thêm subscriber không phải sửa worker |
| Bên gửi | AppointmentApi | QueueWorker (cấp số, gọi lượt), AppointmentApi (hủy) |
| Bên nhận tắt | Lệnh chờ trong queue | Sự kiện chờ trong queue riêng của subscriber, nếu queue đã được tạo |

## Vì sao commit → phát → ACK

| Worker chết ở đâu | Điều xảy ra | Ca |
|---|---|---|
| Trước commit | Giao dịch bị hủy; message giao lại và làm lại từ đầu | Tuần 6, K1 |
| Sau commit, trước khi phát | Message giao lại. Worker thấy việc đã xong nên không cấp số hay gọi thêm, chỉ **phát bù** sự kiện | R1–R3 |
| Sau khi phát, trước ACK | Message giao lại, phát lần hai với cùng EventId; NotificationService bỏ bản trùng | E7, E8 (gửi lại đúng message cũ) |

Gọi lượt đổi hai bệnh nhân cùng lúc (người vừa khám xong và người vừa được gọi). Khi lệnh bị giao lại, worker phải phát lại **đủ ba** sự kiện; nếu chỉ phát lại lượt đang phục vụ thì bệnh nhân vừa được gọi không bao giờ hay biết. Worker tìm lại hai người này mà không cần bảng mới: trong PostgreSQL, `now()` đứng yên suốt một giao dịch, nên `appointments.updated_at` của họ bằng đúng `processed_commands.processed_at` của lệnh.

## Khi một thành phần tắt

| Tình huống | Hành vi | Ca |
|---|---|---|
| NotificationService tắt | Đặt lịch, cấp số, gọi lượt vẫn chạy; sự kiện chờ trong queue bền vững. Trang web báo mất kết nối, tự hỏi lại bằng GET khi đang chờ số hoặc chờ kết quả gọi lượt; ngoài ra dùng nút đọc lại | F1, F2, trình duyệt |
| NotificationService bật lại | Nhận đủ sự kiện đã chờ; trình duyệt tự nối lại, vào lại nhóm, rồi GET | F3–F5 |
| RabbitMQ chết đột ngột giữa commit và phát | Lần phát lỗi ngay; RabbitMQ chạy lại thì worker nhận lại job và phát bù | G4, G5 |
| RabbitMQ tắt lúc hủy lịch | Hủy vẫn trả 200. **Sự kiện hủy đó mất**, máy khác thấy đúng ở lần GET kế tiếp | G1, G2 |
| QueueWorker tắt lúc bấm gọi | Sau khoảng 8 giây trang báo chưa thấy thay đổi; bật worker thì lượt tự hiện | trình duyệt |

## Một lỗi đáng nhớ gặp khi kiểm thử

Bản đầu tiên phát sự kiện trên **cùng kết nối** RabbitMQ với consumer. Khi RabbitMQ bị giết đúng lúc worker sắp phát, worker treo vĩnh viễn dù đã nối lại được:

- Thư viện đợi hàm xử lý message chạy xong mới báo đóng channel phát.
- Hàm xử lý lại đang đợi broker xác nhận trên chính channel đó.

Hai bên chờ nhau mãi. Cách sửa là phát trên **kết nối riêng**: kết nối này báo lỗi ngay, message quay về queue và được giao lại. Trên trang quản trị RabbitMQ, tab Connections vì thế có hai kết nối của QueueWorker. Ca G4–G5 giữ cho lỗi này không quay lại.

## Chạy và quan sát

RabbitMQ và cơ sở dữ liệu chuẩn bị như [tuần 6](week-06.md#chuẩn-bị-một-lần). Bốn terminal; đặt `$env:PGPASSWORD` ở terminal của API và worker:

```powershell
dotnet run --project src/ClinicQueue.NotificationService --launch-profile http
dotnet run --project src/ClinicQueue.AppointmentApi --launch-profile http
dotnet run --project src/ClinicQueue.QueueWorker
dotnet run --project src/ClinicQueue.Client --launch-profile http
```

**Lần đầu tiên, chạy NotificationService trước.** Nó tạo queue và binding; sự kiện phát ra trước đó bị RabbitMQ bỏ. Từ lần sau thứ tự nào cũng được, vì queue là bền vững.

- Mở http://localhost:5200 (đặt lịch) và http://localhost:5200/goi-luot.html (gọi lượt) ở hai cửa sổ cạnh nhau. Đặt lịch: trang Gọi lượt tự thêm người. Bấm gọi: trang bệnh nhân tự chuyển **Đang khám**.
- http://localhost:5102 cho biết số sự kiện đã nhận, đã đẩy, trùng và bị loại.
- Trang quản trị RabbitMQ, tab Exchanges → `clinicqueue.events` → Bindings: thấy hai mẫu `appointment.*`, `queue.*`.
- Tắt NotificationService rồi gọi vài lượt: `clinicqueue.notification.events` có Ready tăng. Bật lại: Ready về 0.
- Worker chết giữa commit và phát: chạy worker với `$env:Worker__PublishDelayMs = '8000'`, bấm gọi lượt, rồi trong 8 giây đó giết worker bằng `Stop-Process -Name ClinicQueue.QueueWorker -Force`. Chạy lại worker bình thường: log có `khong goi them, chi phat lai su kien`, và trang bệnh nhân đổi trạng thái.

## Tự chạy kiểm thử

Script giả làm trình duyệt nên cần thư viện SignalR cho Node. Mode `main` cần cơ sở dữ liệu vừa đặt lại; `db/03-dat-lai-demo.sql` **xóa mọi lịch hẹn**.

```powershell
npm install @microsoft/signalr@10.0.11 --prefix "$env:TEMP\signalr"
& 'C:\Program Files\PostgreSQL\18\bin\psql.exe' -h localhost -U clinicqueue -d clinicqueue -f db/03-dat-lai-demo.sql
node scripts/verify-week07.mjs main "$env:TEMP\signalr"
```

Các mode còn lại (`broker-crash`, `worker-crash`, `notification-restart`, `broker-restart`) chạy sau `main`. Script in dòng `>>>` khi cần bạn tắt hoặc bật một thành phần, rồi tự đi tiếp. Điều kiện của từng mode ghi ở đầu [verify-week07.mjs](../../scripts/verify-week07.mjs).

## Kiểm thử trên Windows (2026-12-23, .NET 10.0.403, PostgreSQL 18, RabbitMQ 4)

- Tuần 7: **30/30** ca tích hợp, gồm giết worker, giết RabbitMQ, tắt/bật NotificationService.
- Hồi quy tuần 6 trên mã tuần 7: **23/23**, cùng hai kịch bản tắt PostgreSQL và hai worker cạnh tranh.
- Trình duyệt: **10/10** kịch bản.

Chi tiết: [minh chứng tuần 7](evidence/week-07/README.md).

## Khác giáo trình và vì sao

- **EventId tất định** thay cho Guid ngẫu nhiên: phát lại sau sự cố vẫn bị nhận ra là trùng.
- **Không có NotificationStore**: NotificationService không giữ dữ liệu nghiệp vụ. Nguồn sự thật là PostgreSQL, đọc qua REST.
- **Publisher confirm và kết nối riêng** khi phát sự kiện: worker chỉ ACK khi broker đã nhận sự kiện, và không treo khi broker chết.
- **Vẫn giữ hỏi lại bằng GET** làm đường dự phòng trong lúc chờ. Chờ cấp số: 5 giây một lần khi có hub, 1 giây khi không có, dừng sau 20 giây. Chờ kết quả gọi lượt: mỗi giây, 8 lần.

## Giới hạn của mốc tuần 7

- Chưa có outbox cho sự kiện (GT07 tr. 18 cũng chưa có): hủy lịch đúng lúc RabbitMQ tắt thì sự kiện hủy mất.
- Bộ nhớ khử trùng nằm trong RAM, mất khi NotificationService khởi động lại. Chấp nhận được, vì đẩy lại cùng một trạng thái không gây sai.
- Chỉ chạy một NotificationService. Nhiều bản cùng chạy cần SignalR backplane (Redis), ngoài phạm vi.
- Trang Tổng quan (GraphQL) vẫn tự làm mới mỗi 10 giây, chưa nghe sự kiện.
- `scripts/verify-signalr.mjs` (tuần 3) hết áp dụng vì hub đã chuyển dịch vụ; các ca tương ứng nằm trong `verify-week07.mjs`.
