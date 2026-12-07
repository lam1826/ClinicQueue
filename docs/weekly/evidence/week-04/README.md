# Minh chứng tuần 4 — GraphQL

Chạy ngày 2026-12-06 trên Windows, .NET SDK 10.0.403. API ở http://localhost:15100, Web ở http://localhost:15200; CORS và `Api:BaseUrl` được ghi đè bằng biến môi trường. Chỉ dùng tên giả.

## 1. Tích hợp GraphQL — 14/14 PASS

Kịch bản: [scripts/verify-graphql.mjs](../../../../scripts/verify-graphql.mjs), không cần package ngoài. Kết quả đầy đủ: [graphql-tests.json](graphql-tests.json).

| Ca | Nội dung | Thực tế |
|---|---|---|
| G1 | `GET /` công bố địa chỉ | 200; `graphqlEndpoint` = `/graphql` |
| G2 | `doctors { id name }` | 200; 4 bác sĩ; mỗi bác sĩ đúng 2 khóa; 181 byte |
| G3 | Truy vấn 8 trường, dữ liệu ban đầu | Bác sĩ 1: openSlotCount 1, remainingSeats 3, pending 0, queued 0, lastQueueNumber null; 653 byte |
| G4 | So kích thước cùng endpoint | 181 < 653 byte |
| G5 | Ngay sau POST lịch bác sĩ 1 | POST 201; remainingSeats 2, pendingCount 1, queuedCount 0 |
| G6 | Sau 3 giây (cấp số mô phỏng) | pendingCount 0, queuedCount 1, lastQueueNumber 1 |
| G7 | Trường `price` | 400; data null; "Truong khong ho tro: price. Cac truong ho tro: …" |
| G8 | Truy vấn chỉ có khoảng trắng | 400; "Truy van GraphQL khong duoc rong." |
| G9 | `query { books { id title } }` | 400; hướng dẫn dạng `query { doctors { ... } }` |
| G10 | Viết hoa tên trường `Name` | 400; trường không hỗ trợ (phân biệt hoa thường) |
| G11 | `{ DOCTORS { id id name } }` | 200; trường trùng được gộp, mỗi bác sĩ khóa `id,name` |
| G12 | Thân yêu cầu không phải JSON | 400, do ASP.NET Core từ chối trước khi vào bộ thực thi |
| G13 | Preflight `POST /graphql` từ Web origin | 204; Access-Control-Allow-Origin khớp |
| G14 | REST `GET /doctors` | 200; 4 bác sĩ; khóa cố định `id,name,specialty` |

Chạy lại (API vừa khởi động, dữ liệu RAM sạch):

```powershell
$env:ASPNETCORE_URLS = 'http://localhost:15100'; $env:Cors__AllowedOrigins__0 = 'http://localhost:15200'
dotnet run --no-launch-profile --project src/ClinicQueue.AppointmentApi
# terminal khác:
node scripts/verify-graphql.mjs http://localhost:15100 http://localhost:15200
```

## 2. Trình duyệt thật — 4/4 đạt

Thử trên pane trình duyệt của Claude desktop, sau khi chạy phần 1.

| Ca | Thao tác | Quan sát |
|---|---|---|
| W1 | Mở `/tong-quan.html` | Bảng 4 dòng. Bác sĩ 1: `1 | 2 | 0 | 1 | 1` (khung còn chỗ, chỗ còn, chờ cấp số, đã có số, số gần nhất) |
| W2 | Bấm 3 truy vấn mẫu | "HTTP 200: 4 bác sĩ, mỗi bác sĩ 2 trường"; "… 8 trường"; "HTTP 400: truy vấn bị từ chối" kèm JSON `errors` |
| W3 | Tab trang chủ đặt lịch bác sĩ 2, slot 3, rồi làm mới Tổng quan | Ngay sau đặt: `Tran Thi Binh | 1 | 1 | 1 | 0 | —`. Sau 3 giây: `1 | 1 | 0 | 1 | 1` |
| W4 | Khung 375 px | Trang chủ và Tổng quan không tràn ngang. Menu xuống dòng dưới logo, bảng cuộn ngang trong khung riêng |

## 3. Hồi quy

- `scripts/verify-signalr.mjs` (tuần 3), trên API vừa khởi động: 12/12 PASS.
- `scripts/verify-client.cjs` (tuần 2, Playwright, `Numbering__SimulatedDelaySeconds=3600`): 15/15 PASS, gồm cả kiểm tra desktop/mobile không tràn ngang sau khi thêm mục menu **Tổng quan**.
- `dotnet build ClinicQueue.slnx`: 0 lỗi. `node --check` cho `app.js`, `tong-quan.js` và các script: đạt.
