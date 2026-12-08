\encoding UTF8
-- Dòng trên báo psql đọc tệp theo UTF-8 (psql trên Windows mặc định dùng bảng mã của console, làm hỏng chú thích tiếng Việt).
-- Lược đồ ClinicQueue tuần 5, theo docs/sdlc/course-project/data-model.md (P01–P03 đã chốt 2026-12-08).
-- Chạy lại nhiều lần vẫn an toàn (IF NOT EXISTS):
--   psql -h localhost -U clinicqueue -d clinicqueue -f db/01-schema.sql

CREATE TABLE IF NOT EXISTS doctors (
    id          integer PRIMARY KEY,
    full_name   text    NOT NULL,
    specialty   text    NOT NULL
);

CREATE TABLE IF NOT EXISTS slots (
    id              integer     PRIMARY KEY,
    doctor_id       integer     NOT NULL REFERENCES doctors (id),
    start_time      timestamptz NOT NULL,
    end_time        timestamptz NOT NULL,
    capacity        integer     NOT NULL CHECK (capacity > 0),
    remaining_seats integer     NOT NULL,
    CHECK (end_time > start_time),
    -- P01: không bao giờ âm và không vượt sức chứa.
    CHECK (remaining_seats BETWEEN 0 AND capacity)
);

CREATE TABLE IF NOT EXISTS patients (
    id         uuid        PRIMARY KEY,
    full_name  text        NOT NULL CHECK (length(btrim(full_name)) > 0),
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS appointments (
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
    CHECK (status = 'Cancelled' OR (status = 'PendingNumber') = (queue_number IS NULL)),
    CHECK ((status = 'Cancelled') = (cancelled_at IS NOT NULL))
);

-- P02: không có hai lịch cùng bác sĩ, cùng ngày mang cùng một số (kể cả lịch đã hủy).
CREATE UNIQUE INDEX IF NOT EXISTS ux_appointments_queue_number
    ON appointments (doctor_id, visit_date, queue_number)
    WHERE queue_number IS NOT NULL;

-- Phục vụ GET /queues/{doctorId} và màn hình tổng quan.
CREATE INDEX IF NOT EXISTS ix_appointments_doctor_date_status
    ON appointments (doctor_id, visit_date, status);

-- Bộ đếm số thứ tự và lượt đang phục vụ theo bác sĩ + ngày.
CREATE TABLE IF NOT EXISTS queue_counters (
    doctor_id      integer NOT NULL REFERENCES doctors (id),
    visit_date     date    NOT NULL,
    last_number    integer NOT NULL DEFAULT 0,
    serving_number integer,
    PRIMARY KEY (doctor_id, visit_date)
);
