\encoding UTF8
-- CHỈ dùng khi thử nghiệm/demo: xóa mọi lịch hẹn và đưa slot về số chỗ ban đầu.
--   psql -h localhost -U clinicqueue -d clinicqueue -f db/03-dat-lai-demo.sql
-- Tuần 6: xóa cả hai bảng phụ của 04-tuan6-hang-doi.sql (phải chạy 04 trước lần đầu).
BEGIN;
TRUNCATE numbering_requests, processed_commands, appointments, patients, queue_counters;
UPDATE slots SET remaining_seats = CASE id WHEN 2 THEN 0 ELSE capacity END;
COMMIT;
