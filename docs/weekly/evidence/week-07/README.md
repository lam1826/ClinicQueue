# Minh chứng tuần 7 — sự kiện RabbitMQ và NotificationService

Chạy ngày 2026-12-23 trên Windows 11: .NET SDK 10.0.403, PostgreSQL 18.6 (cụm tạm), RabbitMQ 4.4.1 (container Docker tạm), Node 24, `@microsoft/signalr` 10.0.11. Cổng riêng, tên giả; không đụng cơ sở dữ liệu thật.

| Nhóm | Kết quả |
|---|---|
| Tích hợp tuần 7 | **30/30** |
| Hồi quy tuần 6 trên mã tuần 7 | **23/23**, thêm 2 kịch bản lỗi |
| Trình duyệt | **10/10** kịch bản |
| `dotnet build ClinicQueue.slnx` (5 project) | 0 lỗi, 0 cảnh báo |

## 1. Tích hợp — 30/30

Lệnh: `node scripts/verify-week07.mjs <mode> <thư-mục-signalr>`. Kết quả thô: [week07-tests-windows.json](week07-tests-windows.json).

Hai ca "giao lại" E7 và E8 được mô phỏng bằng cách gửi lại đúng message cũ. Các ca G4–G5 và R1–R3 thì giết tiến trình thật.

| Ca | Mode | Nội dung | Mong đợi | Thực tế | KQ |
|---|---|---|---|---|---|
| N1 | first-run | Chưa có NotificationService: worker vẫn cấp số, sự kiện không có queue nhận nên bị bỏ | queue sự kiện chưa tồn tại (404); lịch Queued | queue: HTTP 404; Queued | PASS |
| N2 | first-run | Bật NotificationService sau: không nhận được sự kiện cũ, đọc REST vẫn đúng | received 0; Queued số 1 | received 0; Queued số 1 | PASS |
| E1 | main | Queue riêng của NotificationService: bền vững, gắn hai mẫu vào topic exchange | connected; durable, không exclusive/autoDelete; appointment.*,queue.* | connected true; durable true, exclusive false, autoDelete false; appointment.*,queue.* | PASS |
| E2 | main | Bệnh nhân A biết số của mình: vào nhóm rồi GET, không lỡ tin | Queued số 1 | GET: số 1 | PASS |
| E3 | main | Màn hình gọi lượt được đẩy tin khi A có số | QueueChanged: Queued số 1 | AppointmentStatusChanged: Queued số 1 | PASS |
| E4 | main | Gọi lượt: A được báo đang khám, nhân viên được báo lượt đang phục vụ | 202; A InService; servingNumber 1 | 202; A InService; servingNumber 1 | PASS |
| E5 | main | Bấm lại khi lượt đã đổi (expectedServing cũ): không đổi lượt, không phát sự kiện | received +0; serving 1 | received +0; forwarded +0; duplicates +0; rejected +0; serving 1 | PASS |
| E6 | main | Hủy B: API phát appointment.cancelled, cả B và nhân viên nhận được | 200; Cancelled; Cancelled | 200; B Cancelled; nhân viên Cancelled | PASS |
| E7 | main | Lệnh gọi lượt bị giao lại: không gọi thêm ai, phát lại đủ sự kiện và bị khử trùng theo EventId | lần 1: forwarded +3; lần 2: duplicates +3; serving 3; A Completed một lần, C InService một lần | lần 1: received +3; forwarded +3; duplicates +0; rejected +0; lần 2: received +3; forwarded +0; duplicates +3; rejected +0; serving 3; A Completed; C InService | PASS |
| E8 | main | Job cấp số bị giao lại: không cấp số mới, phát lại sự kiện và bị khử trùng | duplicates +1; forwarded +0; vẫn số 4 | received +1; forwarded +0; duplicates +1; rejected +0; D số 4 | PASS |
| E9 | main | Sự kiện version 2 có thêm trường priority: subscriber cũ vẫn đọc được | forwarded +1; C nhận 1 tin | received +1; forwarded +1; duplicates +0; rejected +0; C nhận 1 tin | PASS |
| E10 | main | Cùng EventId phát hai lần: chỉ đẩy một lần | forwarded +1; duplicates +1; C nhận 1 tin | received +2; forwarded +1; duplicates +1; rejected +0; C nhận 1 tin | PASS |
| E11 | main | Sự kiện hỏng, thiếu trường, kiểu lạ: bị loại, queue không kẹt | rejected +3; Ready 0, Unacked 0 | received +3; forwarded +0; duplicates +0; rejected +3; Ready 0, Unacked 0 | PASS |
| E12 | main | Routing key không khớp mẫu nào: RabbitMQ bỏ sự kiện | routed false; received +0 | routed false; received +0; forwarded +0; duplicates +0; rejected +0 | PASS |
| E13 | main | Theo dõi bác sĩ 2 không kèm ngày: vẫn được báo khi có lịch mới | QueueChanged ngày 2026-11-11 | ngày 2026-11-11: Queued | PASS |
| E14 | main | Nhóm khác không nhận nhầm: bác sĩ khác, và cùng bác sĩ khác ngày | 0 tin; 0 tin | 0 tin; 0 tin | PASS |
| E15 | main | Hub từ chối tham số sai; hub cũ ở AppointmentApi không còn | từ chối ×3; 404 | từ chối, từ chối, từ chối; 404 | PASS |
| G4 | broker-crash | RabbitMQ chết sau commit, trước khi phát sự kiện: số đã có trong CSDL nhưng chưa ai được báo | Queued; bệnh nhân chưa có tin | Queued số 7; không có tin | PASS |
| G5 | broker-crash | RabbitMQ chạy lại: worker nhận lại job, không cấp số mới, phát bù sự kiện | Queued số 7 | Queued; CSDL vẫn số 7 | PASS |
| R1 | worker-crash | Worker chết sau commit, trước khi phát sự kiện: CSDL đã đổi lượt nhưng chưa ai được báo | serving 2; consumers 0; hai bệnh nhân chưa có tin | serving 2; consumers 0; không có tin; không có tin | PASS |
| R2 | worker-crash | Worker chạy lại, nhận lệnh giao lại và phát bù đủ sự kiện cho cả hai bệnh nhân | số 1 Completed; số 2 InService | số 1 Completed; số 2 InService | PASS |
| R3 | worker-crash | Lệnh giao lại không gọi thêm một lượt | serving 2 | serving 2; 2:InService,3:Queued,4:Queued | PASS |
| F1 | notification-restart | NotificationService tắt: đặt lịch, cấp số, gọi lượt vẫn chạy | 202 và Queued; 202 và serving 3 | 202 và Queued; 202 và serving 3 | PASS |
| F2 | notification-restart | Sự kiện nằm chờ trong queue bền vững | Ready 4; consumers 0; bệnh nhân chưa có tin | Ready 4; consumers 0; không có tin | PASS |
| F3 | notification-restart | Bật lại: nhận đủ các sự kiện đã chờ | received 4; Ready 0 | received 4; Ready 0 | PASS |
| F4 | notification-restart | Trình duyệt tự nối lại, vào lại nhóm và GET: thấy đúng trạng thái đã lỡ | InService | InService | PASS |
| F5 | notification-restart | Sau khi nối lại, tin mới lại được đẩy tới | Completed | Completed | PASS |
| G1 | broker-restart | RabbitMQ tắt: hủy lịch vẫn được, đọc REST vẫn đúng | 200 trong 5 giây; Cancelled | 200 sau 341 ms; Cancelled | PASS |
| G2 | broker-restart | Giới hạn đã biết: sự kiện hủy phát lúc RabbitMQ tắt thì mất (chưa có outbox cho sự kiện) | nhân viên không nhận tin Cancelled | không có tin | PASS |
| G3 | broker-restart | RabbitMQ bật lại: worker và NotificationService tự nối lại, sự kiện mới được đẩy | Queued | Queued | PASS |

## 2. Log đáng xem

- [worker-log-phat-bu-su-kien.txt](worker-log-phat-bu-su-kien.txt): worker bị giết sau commit; chạy lại thì phát bù đủ ba sự kiện, không gọi thêm lượt (R1–R3).
- [worker-log-rabbitmq-chet.txt](worker-log-rabbitmq-chet.txt): RabbitMQ bị giết sau commit; worker báo lỗi ngay, nhận lại job và phát bù (G4–G5). Trước khi tách kết nối phát sự kiện, ca này làm worker treo vĩnh viễn.
- [notification-log-trung-va-hong.txt](notification-log-trung-va-hong.txt): sự kiện trùng EventId bị bỏ qua, sự kiện hỏng bị loại (E7, E8, E10, E11).

## 3. Hồi quy tuần 6 — 23/23

`node scripts/verify-week06.mjs` trên mã tuần 7: worker-off 5/5, main 14/14, broker-off 3/3, broker-back 1/1. Kết quả thô: [week06-regression-windows.json](week06-regression-windows.json). Script đổi một chỗ: chờ theo số message trong queue thay vì chờ cứng 6 giây.

| Kịch bản | Kết quả |
|---|---|
| K4: tắt PostgreSQL khi worker đang nhận job | Job giữ lại, bật PostgreSQL thì được cấp số |
| K3: hai worker cạnh tranh 7 job | Số 4–10, không trùng. Chia không đều: tính cả phiên, một worker cấp 14 số, worker kia 1 số |

## 4. Trình duyệt — 10/10

| # | Thao tác | Quan sát |
|---|---|---|
| 1 | Chọn bác sĩ ở trang Gọi lượt khi hàng trống, rồi mới có người đặt lịch | Trang tự chuyển từ ngày 23/12 sang 11/11 và hiện người vừa đặt |
| 2 | Đặt lịch ở trang bệnh nhân | Số tự hiện nhờ SignalR; tab Network chỉ có một GET lịch hẹn |
| 3 | Bấm **Gọi lượt tiếp** | "Mời số 1 vào khám."; trang bệnh nhân tự sang **Đang khám**, "Đến lượt số 1: mời vào phòng khám.", nút Hủy bị khóa |
| 4 | Gọi lượt từ nơi khác | Trang Gọi lượt tự báo "Mời số 2 vào khám."; bệnh nhân số 1 thành "Đã khám xong" |
| 5 | Tắt NotificationService | Hai trang báo mất kết nối tự động; đặt lịch và gọi lượt vẫn chạy qua REST |
| 6 | Bật lại NotificationService | Trong 20 giây hai trang tự nối lại; trang bệnh nhân hiện đúng trạng thái đã lỡ |
| 7 | Bấm đúp **Gọi lượt tiếp** | Chỉ gửi một lệnh, chỉ tiến một lượt |
| 8 | Bấm gọi khi QueueWorker tắt, rồi bật lại | Sau khoảng 8 giây: "Chưa thấy thay đổi: QueueWorker có thể đang tắt…"; bật worker thì tự hiện "Mời số 2 vào khám." |
| 9 | Khung 375 px, cả hai trang | Không tràn ngang |
| 10 | Trang Tổng quan (GraphQL) | Vẫn đọc đúng sau khi API bỏ cấu hình CORS của SignalR |

Console không có lỗi trên trang vừa tải khi các dịch vụ đều chạy. Khi NotificationService tắt, thư viện SignalR ghi lỗi kết nối vào console; đó là hành vi bình thường.

Hai ảnh dưới đây chụp cùng một lượt: số 6 được gọi, trang bệnh nhân đổi theo.

![Trang Gọi lượt](week07-goi-luot.jpg)

![Trang bệnh nhân](week07-benh-nhan-dang-kham.jpg)

## Chưa kiểm

- Chưa chạy trên cơ sở dữ liệu và RabbitMQ bạn dùng hằng ngày.
- Chưa thử nhiều bản NotificationService cùng lúc (ngoài phạm vi).
