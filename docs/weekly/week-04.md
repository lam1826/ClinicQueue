# Tuần 4 — GraphQL: màn hình tổng quan hàng đợi

Tuần 4 thêm một cách đọc dữ liệu bên cạnh REST, theo GT04 §4.3 (mẫu EduSubmit). AppointmentApi có thêm điểm cuối `POST /graphql`. Trang mới **Tổng quan** (`/tong-quan.html`) dành cho quầy tiếp đón và dùng điểm cuối này để lấy đúng các cột cần hiển thị. Đặt lịch và tra cứu vẫn dùng REST như cũ.

GraphQL không phải yêu cầu bắt buộc của đề tài 09. Đây là phần vận dụng theo giáo trình (quyết định ngày 2026-11-17).

## Mở tài liệu theo thứ tự

1. GT04 §4.1 (trang 1–6): ba hạn chế của REST (truy xuất thừa, truy xuất thiếu, phình điểm cuối), lược đồ, truy vấn, bộ phân giải, so sánh và cách chọn.
2. GT04 §4.2 (trang 6–14): ví dụ BookCatalog, gồm SDL, `ParseBookFields`, `ShapeBook`, `ExecuteQuery`, `GraphqlResponse` và client dùng `JsonElement?`.
3. GT04 §4.3 (trang 14–22): EduSubmit với `SimpleGraphqlExecutor` và danh sách trường được hỗ trợ. Đây là khuôn mẫu trực tiếp cho tuần này.
4. TH04 (`Thuc_hanh_4_2_BookCatalog_GraphQL.pdf`): bài nộp lớp BookCatalog, làm riêng. Bài dùng cổng 5200, trùng cổng Web của ClinicQueue, nên không chạy hai cái cùng lúc.

## Đối chiếu GT04 → ClinicQueue

| Giáo trình (EduSubmit) | ClinicQueue | Vị trí mã |
|---|---|---|
| Điểm vào `query { assignments { ... } }` | `query { doctors { ... } }`: mỗi bác sĩ là một dòng của bảng hàng đợi | [SimpleGraphqlExecutor.cs:78](../../src/ClinicQueue.AppointmentApi/SimpleGraphqlExecutor.cs:78) |
| `SupportedAssignmentFields`: id, title, description, dueDate, isOpen, submissionCount | `SupportedDoctorFields`: id, name, specialty, openSlotCount, remainingSeats, pendingCount, queuedCount, lastQueueNumber | [SimpleGraphqlExecutor.cs:22](../../src/ClinicQueue.AppointmentApi/SimpleGraphqlExecutor.cs:22) |
| `Execute`: kiểm tra rỗng → tách trường → so danh sách → định hình | Giống hệt ba bước. Riêng bước định hình chạy trong `bookingLock` | [SimpleGraphqlExecutor.cs:34](../../src/ClinicQueue.AppointmentApi/SimpleGraphqlExecutor.cs:34) |
| `ShapeAssignment`: switch theo tên trường; `submissionCount` là trường tính toán | `ShapeDoctor`: 5 trường tính toán (đếm slot còn chỗ, tổng chỗ, đếm lịch theo trạng thái, số lớn nhất) | [SimpleGraphqlExecutor.cs:99](../../src/ClinicQueue.AppointmentApi/SimpleGraphqlExecutor.cs:99) |
| `GraphqlRequest(Query)`, `GraphqlResponse(Data, Errors)` | Giữ nguyên | [SimpleGraphqlExecutor.cs:128](../../src/ClinicQueue.AppointmentApi/SimpleGraphqlExecutor.cs:128) |
| `MapPost("/graphql")`: lỗi trả 400, thành công trả 200 | Giữ nguyên, nằm cạnh các endpoint REST và hub SignalR | [Program.cs:215](../../src/ClinicQueue.AppointmentApi/Program.cs:215) |
| `GET /` có `graphqlEndpoint` | Thêm `graphqlEndpoint` vào phản hồi sẵn có | [Program.cs:75](../../src/ClinicQueue.AppointmentApi/Program.cs:75) |
| Client gửi hai truy vấn: gọn cho danh sách, đầy đủ cho bảng điều khiển | Trang Tổng quan gửi truy vấn 8 trường cho bảng. Khu "Thử truy vấn" có 3 truy vấn mẫu: gọn, đầy đủ, trường sai | [tong-quan.js:14](../../src/ClinicQueue.Client/wwwroot/tong-quan.js:14), [tong-quan.js:28](../../src/ClinicQueue.Client/wwwroot/tong-quan.js:28) |
| Client đọc `Data` bằng `JsonElement?` vì hình dạng do truy vấn quyết định | Trình duyệt đọc JSON động. Bảng chỉ dùng các khóa nó đã xin | [tong-quan.js:56](../../src/ClinicQueue.Client/wwwroot/tong-quan.js:56) |

Lược đồ tương ứng (SDL):

```graphql
type DoctorQueue {
  id: ID!
  name: String!
  specialty: String!
  openSlotCount: Int!     # số khung giờ còn chỗ
  remainingSeats: Int!    # tổng chỗ còn trong các khung giờ
  pendingCount: Int!      # số lịch đang chờ cấp số
  queuedCount: Int!       # số lịch đã có số, chờ khám
  lastQueueNumber: Int    # số lớn nhất đã cấp; null khi chưa cấp số nào
}

type Query {
  doctors: [DoctorQueue!]!
}
```

## Vì sao màn hình tổng quan hợp với GraphQL

- **Nếu chỉ dùng REST:** màn hình này phải gọi `GET /doctors`, rồi `GET /doctors/{id}/slots` cho từng bác sĩ (truy xuất thiếu, nhiều lượt đi–về). Số lịch đang chờ thì chưa có endpoint nào trả. Làm thêm một endpoint riêng cho bảng này chính là "phình điểm cuối" (GT04 §4.1.1).
- **Với GraphQL:** một yêu cầu lấy đủ dữ liệu. Màn hình khác chỉ cần đổi danh sách trường, không cần endpoint mới. Ca G4 đo được truy vấn gọn trả 181 byte, truy vấn đầy đủ 653 byte, cùng một địa chỉ.
- **Máy chủ vẫn giữ hợp đồng:** chỉ 8 trường được công bố. Ví dụ hỏi `price` trả 400. Máy khách không đọc tự do được dữ liệu trong RAM, chẳng hạn tên bệnh nhân (GT04 §4.3.2).
- **REST vẫn là đường chính:** đặt lịch cần mã trạng thái 201/400/404/409 và Location; tra cứu theo mã cần URI ổn định. Đề tài 09 bắt buộc 6 API REST, nên REST giữ nguyên.

## Khác giáo trình và vì sao

1. **Đọc trong `bookingLock`.** EduSubmit có dữ liệu không đổi. Ở ClinicQueue, POST và tác vụ cấp số sửa danh sách liên tục, nên bộ thực thi đọc trong cùng khóa để các con số trong một phản hồi khớp nhau (ví dụ chỗ còn và số lịch chờ cùng một thời điểm).
2. **Regex có `\b`** trước `doctors`, để chuỗi như `mydoctors { id }` không bị nhận nhầm. Tên trường vẫn phân biệt hoa thường như GraphQL (ca G10). Riêng từ khóa gốc theo giáo trình thì không phân biệt (ca G11).
3. **Client là trình duyệt**, nên trang Tổng quan dùng `fetch` thay cho `HttpClient` và hiển thị lỗi ngay trên trang. CORS của tuần 3 đã cho phép POST JSON từ Web, nên không phải sửa (ca G13).
4. **Tự làm mới mỗi 10 giây**, và tạm dừng khi tab bị ẩn. Màn hình tổng quan không cần tức thời từng giây nên thăm dò định kỳ là đủ (GT03, câu thảo luận 2). Tuần 7 có thể thay bằng SignalR theo nhóm bác sĩ.
5. **Chưa làm** truy vấn lồng (bài tập 2), tham số, biến hay mutation. Giáo trình §4.3 và TH04 cũng không yêu cầu.

## Chạy và quan sát

Tại thư mục ClinicQueue:

```powershell
dotnet build ClinicQueue.slnx
```

Terminal API:

```powershell
dotnet run --project src/ClinicQueue.AppointmentApi --launch-profile http
```

Terminal Web:

```powershell
dotnet run --project src/ClinicQueue.Client --launch-profile http
```

1. Mở http://localhost:5200/tong-quan.html (hoặc bấm **Tổng quan** trên thanh menu). Bảng có 4 bác sĩ. DevTools > Network chỉ có một request `POST /graphql`.
2. Mở trang chủ ở tab khác và đặt lịch bác sĩ 1. Quay lại Tổng quan, bấm **Làm mới** (hoặc chờ 10 giây): "Chỗ còn" giảm 1, "Chờ cấp số" tăng 1. Khoảng 2 giây sau, "Đã có số" tăng 1 và "Số cấp gần nhất" là số vừa cấp.
3. Ở khu **Thử truy vấn GraphQL**: bấm "Gọn" (mỗi bác sĩ 2 trường), "Đầy đủ" (8 trường) và "Lỗi: trường price" (HTTP 400 kèm `errors`). Có thể tự gõ, ví dụ `query { doctors { name queuedCount } }`.

Request mẫu: [week-04.http](week-04.http).

## Kiểm thử đã chạy (2026-12-06, cổng thử 15100/15200, dữ liệu giả)

| Nhóm | Kết quả | Minh chứng |
|---|---|---|
| Tích hợp GraphQL (`scripts/verify-graphql.mjs`), 14 ca: GET /, truy vấn gọn và đầy đủ, so kích thước, số liệu đổi theo đặt lịch và cấp số, trường sai, rỗng, sai gốc, viết hoa, trùng trường, thân không phải JSON, CORS, REST không đổi | 14/14 PASS | [evidence/week-04](evidence/week-04/README.md) |
| Trình duyệt thật: bảng tải được, 3 truy vấn mẫu, đặt lịch ở tab khác rồi bảng đổi từ "chờ cấp số" sang "đã có số", điện thoại 375 px không tràn ngang | 4/4 đạt | evidence/week-04 |
| Hồi quy tuần 3 (`scripts/verify-signalr.mjs`) | 12/12 PASS | |
| Hồi quy tuần 2 (`scripts/verify-client.cjs`, Playwright, `Numbering__SimulatedDelaySeconds=3600`) | 15/15 PASS | |
| `dotnet build ClinicQueue.slnx` | 0 lỗi | |

## Chuẩn bị PostgreSQL (tuần 5)

Bản nháp thiết kế dữ liệu ở [data-model.md](../sdlc/course-project/data-model.md), gồm:

- Mô hình trạng thái `PendingNumber → Queued → InService → Completed`, có nhánh `Cancelled`.
- Quy tắc P01–P03 đề xuất: giữ chỗ bằng một câu UPDATE có điều kiện; số thứ tự theo bác sĩ + ngày với chỉ mục duy nhất; hủy không tái dùng số.
- Lược đồ SQL 5 bảng và câu lệnh đặt lịch, cấp số.

Đây vẫn là **đề xuất chờ xác nhận**. SQL chưa chạy thử. PostgreSQL 18 đã chạy trên máy (cổng 5432), nhưng tuần 5 mới tạo cơ sở dữ liệu và nối API.

## Giới hạn của mốc tuần 4

- Bộ phân tích bằng regex chỉ đọc được một khối phẳng `doctors { ... }`. Chưa có alias, fragment, truy vấn lồng, tham số, biến, mutation, introspection. Không dùng cách này cho hệ thống thật (GT04 §4.3.1).
- Mỗi trường tính toán duyệt lại toàn bộ danh sách. Với RAM và vài chục lịch thì không đáng kể. Khi chuyển sang PostgreSQL phải gom truy vấn để tránh N+1 (GT04 §4.1.3).
- `POST /graphql` không dùng được bộ nhớ đệm HTTP như `GET`.
- Dữ liệu vẫn nằm trong RAM, không có xác thực. Ai mở được trang Tổng quan đều xem được số liệu tổng hợp (không có thông tin bệnh nhân).

## Việc của người học

- Đọc giải thích và lời giải ôn tập GT04 trong `Giai_thich/On_tap_Tuan4.md` (chỉ có trên máy).
- TH04 nộp lớp (BookCatalog) làm riêng: tự viết, chạy client với truy vấn A/B/C và hai ca lỗi biên, lập bảng kết quả.
- Xem và chốt mô hình trạng thái cùng P01–P03 trong data-model.md trước tuần 5.
