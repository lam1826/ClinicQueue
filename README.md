# ClinicQueue — Đề tài 09

Hệ thống đặt lịch khám và quản lý hàng đợi cho học phần Phát triển ứng dụng phân tán.

**Trạng thái:** làm cá nhân, 9 tuần; **chương N = tuần N**. Đã chọn Web + PostgreSQL. Tuần 2 hoàn thiện REST/RAM và Web tách riêng. **Tuần 3 (SignalR) đã xong:** API có hub `/hubs/appointments`, đặt lịch trả `PendingNumber` rồi tác vụ nền cấp số mô phỏng và đẩy `AppointmentStatusChanged` tới đúng nhóm của lịch hẹn; Web tự hiện số, tự kết nối lại và đọc lại bằng REST. **Tuần 4 (GraphQL) đã xong:** API có `POST /graphql` cho trang **Tổng quan hàng đợi** (`/tong-quan.html`), máy khách tự chọn trong 8 trường; có bản nháp thiết kế PostgreSQL. **Tuần 5 (gRPC + PostgreSQL) đã xong:** dữ liệu nằm trong PostgreSQL; AppointmentApi gọi `ClinicQueue.NumberingService` qua gRPC nội bộ để cấp số (deadline 3 giây, lỗi trả 503); đủ 6 API tối thiểu với `DELETE /appointments/{id}` và `GET /queues/{doctorId}`. **Tuần 6 (RabbitMQ) đã xong:** đặt lịch trả `202 Accepted`, job cấp số đi qua queue bền vững `clinicqueue.numbering.jobs` tới tiến trình mới `ClinicQueue.QueueWorker` (manual ACK, idempotent, có outbox khi RabbitMQ tắt); gọi lượt (F06) qua `POST /queues/{doctorId}/call-next` và trang **Gọi lượt**; `ClinicQueue.Contracts` chứa hợp đồng message; NumberingService gRPC được bỏ (logic cấp số chuyển vào worker). **Tuần 7 (sự kiện + NotificationService) đã xong:** worker và API phát sự kiện lên topic exchange `clinicqueue.events`; tiến trình mới `ClinicQueue.NotificationService` (cổng 5102) có queue bền vững riêng, bỏ sự kiện trùng theo EventId và đẩy SignalR tới trang bệnh nhân và trang Gọi lượt; hub SignalR đã rời AppointmentApi.

- [Tuần 7 — Sự kiện RabbitMQ và NotificationService](docs/weekly/week-07.md)
- [Tuần 6 — RabbitMQ, QueueWorker và gọi lượt](docs/weekly/week-06.md)
- [Tuần 5 — gRPC nội bộ cấp số và PostgreSQL](docs/weekly/week-05.md)
- [Tuần 4 — GraphQL: màn hình tổng quan hàng đợi](docs/weekly/week-04.md)
- [Tuần 3 — SignalR: đẩy số thứ tự về trình duyệt](docs/weekly/week-03.md)
- [Thiết kế dữ liệu và trạng thái lịch hẹn (P01–P03 đã chốt)](docs/sdlc/course-project/data-model.md)
- [Hướng dẫn tuần 2 — REST và vận dụng vào ClinicQueue](docs/weekly/week-02.md)
- [Kế hoạch tuần 2–9 theo từng chương](docs/sdlc/course-project/plan.md)
- [Báo cáo đọc đầy đủ và các điều chỉnh](docs/sdlc/course-project/reading-review.md)
- [Sổ đọc 259 trang giáo trình và thực hành](docs/sdlc/course-project/reading-notes.md)
- [Mục tiêu và phạm vi](docs/sdlc/course-project/intent.md)
- [Yêu cầu và tiêu chí nghiệm thu](docs/sdlc/course-project/requirements.md)
- [Danh mục nguồn](docs/sdlc/course-project/sources.md)

Nền tảng theo giao đề: C#/.NET 10, ASP.NET Core Minimal API, RabbitMQ, SignalR, cơ sở dữ liệu, các service chạy độc lập, Docker và Git/GitHub. Cách học: **giáo trình giải thích nguyên lý → thực hành hướng dẫn cách làm/kiểm tra → áp dụng vào ClinicQueue theo đề tài 09**. Chỉ rõ nguồn và phần điều chỉnh ở từng bước. Dự án được xây xuyên suốt 9 tuần theo giáo trình: tuần 3 SignalR, tuần 4 GraphQL cho màn hình tổng quan, tuần 5 gRPC nội bộ để cấp số, tuần 6 chuyển sang RabbitMQ, tuần 7 sự kiện và Notification Service, tuần 8 Docker. GraphQL/gRPC là phần vận dụng theo giáo trình, không phải yêu cầu bắt buộc của đề tài 09.

Thư mục dự án: `ClinicQueue`. Solution ở root; các project dưới `src/`. API đã tồn tại nên bỏ qua bước tạo lại. Những project còn lại trong kế hoạch được tạo khi đến tuần tương ứng. Người học tự thực hiện từng bước, ghi kết quả và giải thích; tài liệu không đánh dấu hoàn thành thay cho minh chứng thực tế.


## Chạy các dịch vụ

Lần đầu, tạo cơ sở dữ liệu theo [week-05.md, mục Chuẩn bị PostgreSQL](docs/weekly/week-05.md#chuẩn-bị-postgresql-một-lần), rồi chạy thêm `db/04-tuan6-hang-doi.sql` và chạy RabbitMQ theo [week-06.md, mục Chuẩn bị](docs/weekly/week-06.md#chuẩn-bị-một-lần). Mở bốn terminal tại thư mục dự án ClinicQueue; ở terminal của API và worker, đặt `$env:PGPASSWORD = '<mật khẩu tài khoản clinicqueue>'` trước. Lần đầu tiên hãy chạy NotificationService trước, vì nó tạo queue nhận sự kiện:

```powershell
dotnet run --project src/ClinicQueue.NotificationService --launch-profile http
dotnet run --project src/ClinicQueue.AppointmentApi --launch-profile http
dotnet run --project src/ClinicQueue.QueueWorker
dotnet run --project src/ClinicQueue.Client --launch-profile http
```

Mở http://localhost:5200; API ở http://localhost:5100; NotificationService (hub SignalR `/hubs/queue`) ở http://localhost:5102; giao diện quản trị RabbitMQ ở http://localhost:15672 (guest/guest). QueueWorker không có cổng HTTP. Cấu hình nằm trong Client appsettings (`Api:BaseUrl`, `Notification:HubUrl`), API appsettings (`Cors:AllowedOrigins`, `ConnectionStrings:ClinicQueue`, `RabbitMq:*`, `Outbox:*`), QueueWorker appsettings (`ConnectionStrings:ClinicQueue`, `RabbitMq:*`, `Worker:*`), NotificationService appsettings (`Cors:AllowedOrigins`, `RabbitMq:*`).

Trên trang chủ, chọn **Đặt lịch khám**, đặt một khung giờ: API trả 202 ngay, số thứ tự được đẩy về trang qua SignalR khi QueueWorker cấp xong; khi được gọi khám, trang tự chuyển sang **Đang khám**. Dùng **Tra cứu lịch hẹn** để mở lại lịch bằng mã; **Hủy lịch hẹn** để hủy khi lịch còn chờ. Trang **Gọi lượt** (http://localhost:5200/goi-luot.html) gọi lượt tiếp theo của từng bác sĩ và tự cập nhật khi hàng đợi đổi. Nếu QueueWorker tắt, lịch vẫn được nhận và chờ trong RabbitMQ; bật lại worker thì được cấp số.

- [Giải thích tách client/server và từng phần mã](Giai_thich/Tach_Client_Server_Tuan2.md)
- [Triển khai](docs/sdlc/course-project/implementation.md)
- [Báo cáo kiểm chứng và lệnh chạy test](docs/sdlc/course-project/test-report.md)


Trang **Tổng quan** (http://localhost:5200/tong-quan.html) cho quầy tiếp đón: bảng hàng đợi theo bác sĩ lấy bằng một truy vấn GraphQL, tự làm mới mỗi 10 giây, kèm khu thử truy vấn với các trường khác nhau.

## Bộ hoàn tất tuần 7

- [Tổng kết, đối chiếu GT07, chạy và quan sát](docs/weekly/week-07.md)
- [Minh chứng: 30 ca tích hợp, 10 kịch bản trình duyệt, hồi quy tuần 6 trên Windows](docs/weekly/evidence/week-07/README.md)
- [Request mẫu](docs/weekly/week-07.http)
- [Giải thích từng phần và ôn tập GT07](Giai_thich/On_tap_Tuan7.md) (chỉ có trên máy)

## Bộ hoàn tất tuần 6

- [Tổng kết, đối chiếu GT06, chạy và quan sát](docs/weekly/week-06.md)
- [Minh chứng: 23 ca tích hợp, 5 kịch bản lỗi, 5 ca trình duyệt trên Windows](docs/weekly/evidence/week-06/README.md)
- [Request mẫu](docs/weekly/week-06.http)
- [Giải thích từng phần và ôn tập GT06](Giai_thich/On_tap_Tuan6.md) (chỉ có trên máy)

## Bộ hoàn tất tuần 5

- [Tổng kết, đối chiếu GT05, chạy và quan sát](docs/weekly/week-05.md)
- [Minh chứng: 28 ca tích hợp, 4 ca trình duyệt](docs/weekly/evidence/week-05/README.md)
- [Request mẫu](docs/weekly/week-05.http)
- [Lược đồ và dữ liệu mẫu PostgreSQL](db/)
- [Giải thích từng phần và ôn tập GT05](Giai_thich/On_tap_Tuan5.md) (chỉ có trên máy)

## Bộ hoàn tất tuần 4

- [Tổng kết, đối chiếu GT04, chạy và quan sát](docs/weekly/week-04.md)
- [Minh chứng: 14 ca GraphQL, 4 ca trình duyệt, hồi quy tuần 2–3](docs/weekly/evidence/week-04/README.md)
- [Request mẫu GraphQL](docs/weekly/week-04.http)
- [Giải thích từng phần và ôn tập GT04](Giai_thich/On_tap_Tuan4.md) (chỉ có trên máy)

## Bộ hoàn tất tuần 3

- [Tổng kết, đối chiếu GT03, chạy và quan sát](docs/weekly/week-03.md)
- [Minh chứng: 12 ca SignalR, 5 ca trình duyệt, hồi quy tuần 2](docs/weekly/evidence/week-03/README.md)
- [Request mẫu negotiate/đặt lịch/đọc lại](docs/weekly/week-03.http)
- [Giải thích từng phần và ôn tập GT03](Giai_thich/On_tap_Tuan3.md) (chỉ có trên máy)

## Bộ hoàn tất tuần2

- [Mở từ đây: tổng kết, chạy và giải thích luồng](docs/weekly/week-02.md)
- [Ôn tập và lời giải GT02/TH02](Giai_thich/On_tap_Tuan2.md)
- [31 ca HTTP thực tế và ảnh Web](docs/weekly/evidence/week-02/README.md)
- [Request mẫu để tự thử](docs/weekly/week-02.http)

Nếu đang chạy phiên cũ, Ctrl+C ở các terminal rồi chạy lại bốn lệnh phía trên. Danh sách hiện có 4 bác sĩ.
