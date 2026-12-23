# Thiết kế dữ liệu và trạng thái lịch hẹn

**Tình trạng (cập nhật 2026-12-08, tuần 5):**

- Người dùng **chốt nguyên bản** mô hình trạng thái và P01–P03 ngày 2026-12-08.
- Lược đồ đã chạy thành công trên PostgreSQL 16 (máy thử của Claude) qua [db/01-schema.sql](../../../db/01-schema.sql). Cần chạy lại trên PostgreSQL 18 ở máy người học.
- AppointmentApi và NumberingService dùng lược đồ này từ tuần 5. Kết quả kiểm thử: [minh chứng tuần 5](../../weekly/evidence/week-05/README.md).
- So với bản nháp, `db/01-schema.sql` thêm `IF NOT EXISTS` và một ràng buộc `(status = 'Cancelled') = (cancelled_at IS NOT NULL)`.

Căn cứ: đề T09 §3 (dữ liệu tối thiểu: bệnh nhân, bác sĩ/phòng khám, slot, số thứ tự, trạng thái lịch hẹn), yêu cầu N05 và quy tắc P01–P04 trong [requirements.md](requirements.md).

## Bổ sung tuần 6 (2026-12-09)

- Bảng `numbering_requests` (outbox job cấp số) và `processed_commands` (lệnh gọi lượt đã xử lý): [db/04-tuan6-hang-doi.sql](../../../db/04-tuan6-hang-doi.sql).
- Cấp số và gọi lượt chỉ do **QueueWorker** ghi. NumberingService (tuần 5) đã bỏ; câu SQL cấp số giữ nguyên, chuyển sang `QueueWorker/QueueDatabase.cs`.
- Gọi lượt (F06) trong một giao dịch: khóa dòng `queue_counters` của bác sĩ + ngày → ghi `CommandId` (trùng thì dừng) → `InService → Completed` → số nhỏ nhất còn `Queued` → `InService` → `serving_number` = số vừa gọi, hoặc `NULL` khi không còn ai chờ.
- Lệnh gọi lượt mang theo lượt người bấm đang thấy (`expectedServing`); lượt đã đổi thì worker bỏ lệnh (2026-12-15).
- Slot 4 (bác sĩ 3, 10 chỗ) thêm vào dữ liệu mẫu để thử nhiều worker và gọi lượt nhiều lần.

## Bổ sung tuần 7 (2026-12-23)

- Không thêm bảng, không có tệp SQL mới.
- Khi lệnh gọi lượt bị giao lại, worker tìm lại hai lịch mà lệnh đó đã đổi bằng điều kiện `appointments.updated_at = processed_commands.processed_at`: `now()` không đổi trong một giao dịch PostgreSQL nên hai cột có cùng giá trị. Vì vậy cả hai cột phải tiếp tục được ghi bằng `now()` trong cùng giao dịch.

## Mô hình trạng thái (đã chốt)

```mermaid
stateDiagram-v2
    [*] --> PendingNumber: POST /appointments
    PendingNumber --> Queued: cấp số (tuần 3 mô phỏng, tuần 5 gRPC, tuần 6 worker)
    Queued --> InService: gọi lượt (F06)
    InService --> Completed: khám xong
    PendingNumber --> Cancelled: DELETE /appointments/{id}
    Queued --> Cancelled: DELETE /appointments/{id}
    Completed --> [*]
    Cancelled --> [*]
```

| Từ | Sang | Ai làm | Ghi chú |
|---|---|---|---|
| (mới) | PendingNumber | AppointmentApi khi đặt lịch | Giữ chỗ trong slot ngay lúc này |
| PendingNumber | Queued | Bộ cấp số | Chỉ khi vẫn còn PendingNumber. Lịch đã hủy không được nhận số (P04) |
| Queued | InService | Thao tác gọi lượt của bác sĩ | Gọi số nhỏ nhất còn Queued. Bỏ qua số đã hủy (P03) |
| InService | Completed | Thao tác kết thúc lượt | |
| PendingNumber, Queued | Cancelled | Bệnh nhân hủy | Không hủy được khi đã InService/Completed |

Các trạng thái `PendingNumber` và `Queued` trùng với mã đang chạy ở tuần 3. Tuần 5 thêm `Cancelled` cùng `DELETE /appointments/{id}` và `GET /queues/{doctorId}`. Tuần 6 dùng `InService`, `Completed` cho chức năng gọi lượt (F06).

## Quy tắc P01–P03 (đã chốt 2026-12-08)

- **P01, sức chứa slot.** Không giảm chỗ bằng cách đọc rồi ghi. Dùng một câu `UPDATE ... WHERE remaining_seats > 0`, nên hai yêu cầu tranh chỗ cuối chỉ có một yêu cầu được nhận. Khi hủy lịch thì trả lại chỗ.
- **P02, số thứ tự.** Mỗi bác sĩ và mỗi ngày khám có một dãy số riêng bắt đầu từ 1. Một lịch chỉ có một số. Cơ sở dữ liệu chặn số trùng bằng chỉ mục duy nhất, và mỗi lần lấy số đều đi qua bảng đếm `queue_counters`.
- **P03, hủy lịch.** Được hủy khi lịch còn `PendingNumber` hoặc `Queued`. Số của lịch đã hủy giữ nguyên trong bản ghi và không cấp lại cho người khác. Khi gọi lượt thì bỏ qua số đã hủy.
- **Ngày khám** lấy theo giờ Việt Nam: `(start_time AT TIME ZONE 'Asia/Ho_Chi_Minh')::date`.

## Lược đồ SQL (bản chạy được: db/01-schema.sql)

```sql
CREATE TABLE doctors (
    id          integer PRIMARY KEY,
    full_name   text    NOT NULL,
    specialty   text    NOT NULL
);

CREATE TABLE slots (
    id              integer     PRIMARY KEY,
    doctor_id       integer     NOT NULL REFERENCES doctors (id),
    start_time      timestamptz NOT NULL,
    end_time        timestamptz NOT NULL,
    capacity        integer     NOT NULL CHECK (capacity > 0),
    remaining_seats integer     NOT NULL,
    CHECK (end_time > start_time),
    CHECK (remaining_seats BETWEEN 0 AND capacity)
);

CREATE TABLE patients (
    id         uuid        PRIMARY KEY,
    full_name  text        NOT NULL CHECK (length(btrim(full_name)) > 0),
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE appointments (
    id           uuid        PRIMARY KEY,
    patient_id   uuid        NOT NULL REFERENCES patients (id),
    doctor_id    integer     NOT NULL REFERENCES doctors (id),
    slot_id      integer     NOT NULL REFERENCES slots (id),
    visit_date   date        NOT NULL,
    status       text        NOT NULL
        CHECK (status IN ('PendingNumber', 'Queued', 'InService', 'Completed', 'Cancelled')),
    queue_number integer     CHECK (queue_number > 0),
    created_at   timestamptz NOT NULL DEFAULT now(),
    updated_at   timestamptz NOT NULL DEFAULT now(),
    cancelled_at timestamptz,
    -- Chờ cấp số thì chưa có số; các trạng thái sau đó phải có số. Lịch hủy có thể có hoặc chưa.
    CHECK (status = 'Cancelled' OR (status = 'PendingNumber') = (queue_number IS NULL))
);

-- P02: không có hai lịch cùng bác sĩ, cùng ngày mang cùng một số (kể cả lịch đã hủy).
CREATE UNIQUE INDEX ux_appointments_queue_number
    ON appointments (doctor_id, visit_date, queue_number)
    WHERE queue_number IS NOT NULL;

-- Phục vụ GET /queues/{doctorId} và màn hình tổng quan.
CREATE INDEX ix_appointments_doctor_date_status
    ON appointments (doctor_id, visit_date, status);

-- Bộ đếm số thứ tự và lượt đang phục vụ theo bác sĩ + ngày.
CREATE TABLE queue_counters (
    doctor_id      integer NOT NULL REFERENCES doctors (id),
    visit_date     date    NOT NULL,
    last_number    integer NOT NULL DEFAULT 0,
    serving_number integer,
    PRIMARY KEY (doctor_id, visit_date)
);
```

Dữ liệu mẫu giữ đúng bộ dữ liệu RAM hiện tại: 4 bác sĩ, slot 1 (bác sĩ 1, 3 chỗ), slot 2 (bác sĩ 1, 0 chỗ), slot 3 (bác sĩ 2, 2 chỗ), cùng ngày 2026-11-11 từ 08:00 giờ Việt Nam.

## Các thao tác chính (đã làm ở tuần 5)

**Đặt lịch (P01)**, trong một giao dịch:

```sql
UPDATE slots SET remaining_seats = remaining_seats - 1
WHERE id = @slotId AND doctor_id = @doctorId AND remaining_seats > 0
RETURNING start_time;
-- 0 dòng: slot không tồn tại, sai bác sĩ hoặc hết chỗ → rollback và trả 404/400/409 như hiện nay.
INSERT INTO patients (id, full_name) VALUES (@patientId, @name);
INSERT INTO appointments (id, patient_id, doctor_id, slot_id, visit_date, status)
VALUES (@id, @patientId, @doctorId, @slotId, (@startTime AT TIME ZONE 'Asia/Ho_Chi_Minh')::date, 'PendingNumber');
```

**Cấp số (P02, P04)**, trong một giao dịch:

```sql
SELECT doctor_id, visit_date FROM appointments
WHERE id = @id AND status = 'PendingNumber'
FOR UPDATE;                      -- khóa dòng; không còn PendingNumber (đã hủy/đã có số) → dừng
INSERT INTO queue_counters (doctor_id, visit_date, last_number)
VALUES (@doctorId, @visitDate, 1)
ON CONFLICT (doctor_id, visit_date)
DO UPDATE SET last_number = queue_counters.last_number + 1
RETURNING last_number;           -- lấy số mới một cách nguyên tử
UPDATE appointments SET status = 'Queued', queue_number = @number, updated_at = now()
WHERE id = @id;
```

Nhờ khóa dòng lịch hẹn rồi mới lấy số, lịch vừa bị hủy không thể quay lại hàng chờ (P04). Nếu cùng một yêu cầu cấp số bị gửi lại (tuần 6), lần sau thấy lịch không còn `PendingNumber` nên không cấp số thứ hai (P02).

## Ánh xạ từ mã RAM hiện tại

| RAM (tuần 2–4) | PostgreSQL (tuần 5) |
|---|---|
| `List<DoctorDto>` | `doctors` |
| `List<SlotDto>` với `RemainingSeats` | `slots` thêm `capacity` |
| `AppointmentDto.PatientName` | `patients.full_name` + `appointments.patient_id` |
| `AppointmentDto` (Status, QueueNumber, CreatedAt, UpdatedAt) | `appointments`, thêm `visit_date`, `cancelled_at` |
| Tính số lớn nhất + 1 trong `bookingLock` | `queue_counters` + chỉ mục duy nhất |
| `lock (bookingLock)` | Giao dịch và khóa dòng của PostgreSQL |

Chuỗi kết nối sẽ đặt trong cấu hình hoặc biến môi trường, không ghi mật khẩu vào mã hay vào Git.
