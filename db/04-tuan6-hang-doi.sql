\encoding UTF8
-- Tuần 6 (RabbitMQ + QueueWorker): hai bảng phụ. Chạy sau 01-schema.sql; chạy lại nhiều lần vẫn an toàn.
--   psql -h localhost -U clinicqueue -d clinicqueue -f db/04-tuan6-hang-doi.sql

-- "Hộp thư đi" nhỏ (outbox) cho job cấp số. AppointmentApi ghi dòng này CÙNG giao dịch với lịch hẹn,
-- nên không có chuyện lưu lịch thành công mà mất yêu cầu cấp số (rủi ro "lưu DB xong nhưng publish lỗi"
-- trong plan.md). published_at chỉ được ghi sau khi RabbitMQ xác nhận (publisher confirm).
CREATE TABLE IF NOT EXISTS numbering_requests (
    appointment_id   uuid        PRIMARY KEY REFERENCES appointments (id),
    job_id           uuid        NOT NULL,
    created_at       timestamptz NOT NULL DEFAULT now(),
    published_at     timestamptz,
    publish_attempts integer     NOT NULL DEFAULT 0,
    last_error       text
);

CREATE INDEX IF NOT EXISTS ix_numbering_requests_unpublished
    ON numbering_requests (created_at)
    WHERE published_at IS NULL;

-- Lệnh gọi lượt đã xử lý. QueueWorker ghi CommandId cùng giao dịch với việc đổi lượt,
-- nên lệnh bị RabbitMQ giao lại (at-least-once) không gọi thêm một lượt nữa.
CREATE TABLE IF NOT EXISTS processed_commands (
    command_id   uuid        PRIMARY KEY,
    command_type text        NOT NULL,
    processed_at timestamptz NOT NULL DEFAULT now()
);
