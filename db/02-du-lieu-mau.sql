\encoding UTF8
-- Dữ liệu mẫu giữ đúng bộ dữ liệu RAM tuần 2–4: 4 bác sĩ, 3 slot ngày 2026-11-11 (giờ Việt Nam).
-- ON CONFLICT DO NOTHING: chạy lại không ghi đè chỗ đã đặt.
INSERT INTO doctors (id, full_name, specialty) VALUES
    (1, 'Nguyen Van An', 'Noi tong quat'),
    (2, 'Tran Thi Binh', 'Nhi khoa'),
    (3, 'Le Minh Chau', 'Da lieu'),
    (4, 'Pham Minh Duc', 'Tai mui hong')
ON CONFLICT (id) DO NOTHING;

-- Slot 2 có sức chứa 2 nhưng đã hết chỗ từ đầu, như dữ liệu RAM (dùng để thử 409 SLOT_FULL).
INSERT INTO slots (id, doctor_id, start_time, end_time, capacity, remaining_seats) VALUES
    (1, 1, '2026-11-11 08:00:00+07', '2026-11-11 08:30:00+07', 3, 3),
    (2, 1, '2026-11-11 08:30:00+07', '2026-11-11 09:00:00+07', 2, 0),
    (3, 2, '2026-11-11 09:00:00+07', '2026-11-11 09:30:00+07', 2, 2)
ON CONFLICT (id) DO NOTHING;

-- Tuần 6: thêm một slot rộng (10 chỗ) để thử nhiều worker cạnh tranh và gọi lượt nhiều lần.
-- Chạy lại tệp này trên CSDL cũ chỉ thêm slot 4, không đụng slot 1–3.
INSERT INTO slots (id, doctor_id, start_time, end_time, capacity, remaining_seats) VALUES
    (4, 3, '2026-11-11 13:30:00+07', '2026-11-11 15:30:00+07', 10, 10)
ON CONFLICT (id) DO NOTHING;
