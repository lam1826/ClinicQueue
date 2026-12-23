using Npgsql;

// Tuần 5: mọi truy cập PostgreSQL của AppointmentApi nằm ở đây, thay cho các List trong RAM
// và lock (bookingLock) của tuần 2–4. Khóa trong RAM chỉ bảo vệ được một tiến trình;
// giao dịch + câu lệnh có điều kiện của PostgreSQL bảo vệ cả khi có nhiều tiến trình
// (AppointmentApi, QueueWorker từ tuần 6) cùng ghi một cơ sở dữ liệu.
sealed class ClinicStore(NpgsqlDataSource dataSource)
{
    // Cột chung khi đọc một lịch hẹn, kèm tên bệnh nhân từ bảng patients.
    private const string AppointmentColumns =
        """
        a.id, p.full_name, a.doctor_id, a.slot_id, a.visit_date, a.status,
        a.queue_number, a.created_at, a.updated_at
        """;

    public async Task<IReadOnlyList<DoctorDto>> GetDoctorsAsync(string? keyword, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT id, full_name, specialty FROM doctors
            WHERE @keyword IS NULL OR full_name ILIKE '%' || @keyword || '%'
            ORDER BY id
            """);
        // Kiểu tham số phải nêu rõ vì giá trị có thể null.
        command.Parameters.Add(new NpgsqlParameter<string?>("keyword", keyword));

        var result = new List<DoctorDto>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new DoctorDto(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }
        return result;
    }

    public async Task<DoctorDto?> GetDoctorAsync(int id, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id, full_name, specialty FROM doctors WHERE id = @id");
        command.Parameters.AddWithValue("id", id);

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new DoctorDto(reader.GetInt32(0), reader.GetString(1), reader.GetString(2))
            : null;
    }

    public async Task<IReadOnlyList<SlotDto>> GetOpenSlotsAsync(int doctorId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT id, doctor_id, start_time, end_time, remaining_seats FROM slots
            WHERE doctor_id = @doctorId AND remaining_seats > 0
            ORDER BY start_time
            """);
        command.Parameters.AddWithValue("doctorId", doctorId);

        var result = new List<SlotDto>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new SlotDto(
                reader.GetInt32(0),
                reader.GetInt32(1),
                ToVietnamTime(reader.GetFieldValue<DateTimeOffset>(2)),
                ToVietnamTime(reader.GetFieldValue<DateTimeOffset>(3)),
                reader.GetInt32(4)));
        }
        return result;
    }

    // Đặt lịch theo P01, trong một giao dịch: giữ chỗ bằng một câu UPDATE có điều kiện,
    // rồi tạo bệnh nhân và lịch hẹn PendingNumber. Lỗi ở bất kỳ bước nào thì rollback, không mất chỗ.
    // Tuần 6: cùng giao dịch đó ghi thêm job cấp số vào outbox (numbering_requests).
    public async Task<StoreResult<CreatedBooking>> CreateAppointmentAsync(
        string patientName, int doctorId, int slotId, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await using var reserve = new NpgsqlCommand(
            """
            UPDATE slots SET remaining_seats = remaining_seats - 1
            WHERE id = @slotId AND doctor_id = @doctorId AND remaining_seats > 0
            RETURNING start_time
            """, connection, transaction);
        reserve.Parameters.AddWithValue("slotId", slotId);
        reserve.Parameters.AddWithValue("doctorId", doctorId);

        // PostgreSQL khóa dòng slot trong lúc UPDATE: hai yêu cầu tranh chỗ cuối thì yêu cầu sau
        // chờ, rồi thấy remaining_seats = 0 và không cập nhật được dòng nào.
        // Npgsql đọc timestamptz thành DateTime (Kind = Utc).
        if (await reserve.ExecuteScalarAsync(ct) is not DateTime startTime)
        {
            await transaction.RollbackAsync(ct);
            var failure = await ExplainReserveFailureAsync(connection, doctorId, slotId, ct);
            return new StoreResult<CreatedBooking>(null, failure.StatusCode, failure.Error);
        }

        var patientId = Guid.NewGuid();
        await using (var insertPatient = new NpgsqlCommand(
            "INSERT INTO patients (id, full_name) VALUES (@id, @name)", connection, transaction))
        {
            insertPatient.Parameters.AddWithValue("id", patientId);
            insertPatient.Parameters.AddWithValue("name", patientName);
            await insertPatient.ExecuteNonQueryAsync(ct);
        }

        var appointmentId = Guid.NewGuid();
        await using (var insertAppointment = new NpgsqlCommand(
            """
            INSERT INTO appointments (id, patient_id, doctor_id, slot_id, visit_date, status)
            VALUES (@id, @patientId, @doctorId, @slotId,
                    (@startTime AT TIME ZONE 'Asia/Ho_Chi_Minh')::date, 'PendingNumber')
            """, connection, transaction))
        {
            insertAppointment.Parameters.AddWithValue("id", appointmentId);
            insertAppointment.Parameters.AddWithValue("patientId", patientId);
            insertAppointment.Parameters.AddWithValue("doctorId", doctorId);
            insertAppointment.Parameters.AddWithValue("slotId", slotId);
            insertAppointment.Parameters.AddWithValue("startTime", startTime);
            await insertAppointment.ExecuteNonQueryAsync(ct);
        }

        var jobId = Guid.NewGuid();
        await using (var insertJob = new NpgsqlCommand(
            "INSERT INTO numbering_requests (appointment_id, job_id) VALUES (@appointmentId, @jobId)",
            connection, transaction))
        {
            insertJob.Parameters.AddWithValue("appointmentId", appointmentId);
            insertJob.Parameters.AddWithValue("jobId", jobId);
            await insertJob.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);

        var created = await GetAppointmentAsync(appointmentId, ct);
        return StoreResult<CreatedBooking>.Ok(new CreatedBooking(created!, jobId));
    }

    // Câu UPDATE không cho biết vì sao 0 dòng; đọc lại slot để trả đúng mã lỗi như tuần 2.
    private static async Task<StoreResult<AppointmentDto>> ExplainReserveFailureAsync(
        NpgsqlConnection connection, int doctorId, int slotId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT doctor_id FROM slots WHERE id = @slotId", connection);
        command.Parameters.AddWithValue("slotId", slotId);

        return await command.ExecuteScalarAsync(ct) switch
        {
            null => StoreResult<AppointmentDto>.Fail(404, "SLOT_NOT_FOUND", "Khong tim thay khung gio."),
            int owner when owner != doctorId => StoreResult<AppointmentDto>.Fail(
                400, "SLOT_DOCTOR_MISMATCH", "Khung gio khong thuoc bac si da chon."),
            _ => StoreResult<AppointmentDto>.Fail(409, "SLOT_FULL", "Khung gio da het cho.")
        };
    }

    public async Task<AppointmentDto?> GetAppointmentAsync(Guid id, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT {AppointmentColumns}
            FROM appointments a JOIN patients p ON p.id = a.patient_id
            WHERE a.id = @id
            """);
        command.Parameters.AddWithValue("id", id);

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAppointment(reader) : null;
    }

    // Hủy lịch theo P03: chỉ khi PendingNumber hoặc Queued; trả lại chỗ cho slot (P01);
    // số đã cấp giữ nguyên trong bản ghi và không cấp lại cho ai khác.
    public async Task<StoreResult<AppointmentDto>> CancelAppointmentAsync(Guid id, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // FOR UPDATE: nếu QueueWorker đang cấp số cho đúng lịch này, câu lệnh chờ nó xong
        // rồi mới đọc trạng thái mới, nên không có chuyện vừa hủy vừa nhận số.
        await using var select = new NpgsqlCommand(
            "SELECT status, slot_id FROM appointments WHERE id = @id FOR UPDATE",
            connection, transaction);
        select.Parameters.AddWithValue("id", id);

        string status;
        int slotId;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return StoreResult<AppointmentDto>.Fail(404, "APPOINTMENT_NOT_FOUND", "Khong tim thay lich hen.");
            }
            status = reader.GetString(0);
            slotId = reader.GetInt32(1);
        }

        if (status == AppointmentStatuses.Cancelled)
        {
            return StoreResult<AppointmentDto>.Fail(409, "APPOINTMENT_ALREADY_CANCELLED", "Lich hen da duoc huy truoc do.");
        }

        if (status is not (AppointmentStatuses.PendingNumber or AppointmentStatuses.Queued))
        {
            return StoreResult<AppointmentDto>.Fail(
                409, "APPOINTMENT_CANNOT_CANCEL", $"Lich hen dang o trang thai {status}, khong the huy.");
        }

        await using (var cancel = new NpgsqlCommand(
            """
            UPDATE appointments
            SET status = 'Cancelled', cancelled_at = now(), updated_at = now()
            WHERE id = @id
            """, connection, transaction))
        {
            cancel.Parameters.AddWithValue("id", id);
            await cancel.ExecuteNonQueryAsync(ct);
        }

        await using (var release = new NpgsqlCommand(
            "UPDATE slots SET remaining_seats = remaining_seats + 1 WHERE id = @slotId",
            connection, transaction))
        {
            release.Parameters.AddWithValue("slotId", slotId);
            await release.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);

        var cancelled = await GetAppointmentAsync(id, ct);
        return StoreResult<AppointmentDto>.Ok(cancelled!);
    }

    // ---- Tuần 6: outbox job cấp số ----

    // Tạo job cho lịch PendingNumber chưa có job (lịch còn sót từ tuần 5). Trả về số job vừa tạo.
    public async Task<int> BackfillNumberingRequestsAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO numbering_requests (appointment_id, job_id)
            SELECT a.id, gen_random_uuid() FROM appointments a
            WHERE a.status = 'PendingNumber'
              AND NOT EXISTS (SELECT 1 FROM numbering_requests r WHERE r.appointment_id = a.id)
            """);
        return await command.ExecuteNonQueryAsync(ct);
    }

    // Job cần gửi: chưa gửi lần nào (quá 3 giây, để không tranh với POST đang tự gửi),
    // hoặc đã gửi từ lâu mà lịch vẫn PendingNumber (job có thể đã bị loại bỏ).
    public async Task<IReadOnlyList<PendingNumberingRequest>> GetNumberingRequestsToPublishAsync(
        TimeSpan republishAfter, int limit, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT r.appointment_id, r.job_id FROM numbering_requests r
            JOIN appointments a ON a.id = r.appointment_id
            WHERE a.status = 'PendingNumber'
              AND ((r.published_at IS NULL AND r.created_at < now() - interval '3 seconds')
                   OR r.published_at < now() - @republishAfter)
            ORDER BY r.created_at
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("republishAfter", republishAfter);
        command.Parameters.AddWithValue("limit", limit);

        var result = new List<PendingNumberingRequest>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new PendingNumberingRequest(reader.GetGuid(0), reader.GetGuid(1)));
        }
        return result;
    }

    public async Task MarkNumberingPublishedAsync(Guid appointmentId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE numbering_requests
            SET published_at = now(), publish_attempts = publish_attempts + 1, last_error = NULL
            WHERE appointment_id = @id
            """);
        command.Parameters.AddWithValue("id", appointmentId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkNumberingPublishFailedAsync(Guid appointmentId, string error, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE numbering_requests
            SET publish_attempts = publish_attempts + 1, last_error = left(@error, 500)
            WHERE appointment_id = @id
            """);
        command.Parameters.AddWithValue("id", appointmentId);
        command.Parameters.AddWithValue("error", error);
        await command.ExecuteNonQueryAsync(ct);
    }

    // Ngày mặc định cho GET /queues/{doctorId}: ngày khám sớm nhất còn lịch đang hoạt động,
    // nếu không có thì hôm nay theo giờ Việt Nam.
    public async Task<DateOnly> GetDefaultQueueDateAsync(int doctorId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT COALESCE(
                (SELECT min(visit_date) FROM appointments
                 WHERE doctor_id = @doctorId AND status IN ('PendingNumber', 'Queued', 'InService')),
                (now() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date)
            """);
        command.Parameters.AddWithValue("doctorId", doctorId);
        return (DateOnly)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<QueueDto> GetQueueAsync(DoctorDto doctor, DateOnly visitDate, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);

        int? servingNumber = null;
        int lastNumber = 0;
        await using (var counter = new NpgsqlCommand(
            """
            SELECT serving_number, last_number FROM queue_counters
            WHERE doctor_id = @doctorId AND visit_date = @visitDate
            """, connection))
        {
            counter.Parameters.AddWithValue("doctorId", doctor.Id);
            counter.Parameters.AddWithValue("visitDate", visitDate);
            await using var reader = await counter.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                servingNumber = reader.IsDBNull(0) ? null : reader.GetInt32(0);
                lastNumber = reader.GetInt32(1);
            }
        }

        // Chỉ lấy lịch còn hiệu lực; lịch hủy/đã khám không nằm trong hàng đợi.
        // Hàng đợi công khai nên không trả tên bệnh nhân, chỉ trả số và mã lịch.
        var entries = new List<QueueEntryDto>();
        await using (var command = new NpgsqlCommand(
            """
            SELECT id, queue_number, status, slot_id FROM appointments
            WHERE doctor_id = @doctorId AND visit_date = @visitDate
              AND status IN ('PendingNumber', 'Queued', 'InService')
            ORDER BY queue_number NULLS LAST, created_at
            """, connection))
        {
            command.Parameters.AddWithValue("doctorId", doctor.Id);
            command.Parameters.AddWithValue("visitDate", visitDate);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                entries.Add(new QueueEntryDto(
                    reader.GetGuid(0),
                    reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    reader.GetString(2),
                    reader.GetInt32(3)));
            }
        }

        return new QueueDto(
            doctor.Id,
            doctor.Name,
            visitDate,
            servingNumber,
            lastNumber,
            entries.Count(e => e.Status == AppointmentStatuses.Queued),
            entries.Count(e => e.Status == AppointmentStatuses.PendingNumber),
            entries);
    }

    // Dữ liệu cho GraphQL (tuần 4): một câu SQL tính đủ các trường tổng hợp của mọi bác sĩ.
    public async Task<IReadOnlyList<DoctorQueueSummary>> GetDoctorQueueSummariesAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT d.id, d.full_name, d.specialty,
                   (SELECT count(*) FROM slots s WHERE s.doctor_id = d.id AND s.remaining_seats > 0),
                   (SELECT COALESCE(sum(s.remaining_seats), 0) FROM slots s WHERE s.doctor_id = d.id),
                   (SELECT count(*) FROM appointments a WHERE a.doctor_id = d.id AND a.status = 'PendingNumber'),
                   (SELECT count(*) FROM appointments a WHERE a.doctor_id = d.id AND a.status = 'Queued'),
                   (SELECT max(a.queue_number) FROM appointments a WHERE a.doctor_id = d.id)
            FROM doctors d
            ORDER BY d.id
            """);

        var result = new List<DoctorQueueSummary>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new DoctorQueueSummary(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                (int)reader.GetInt64(3),
                (int)reader.GetInt64(4),
                (int)reader.GetInt64(5),
                (int)reader.GetInt64(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7)));
        }
        return result;
    }

    private static AppointmentDto ReadAppointment(NpgsqlDataReader reader) => new(
        Id: reader.GetGuid(0),
        PatientName: reader.GetString(1),
        DoctorId: reader.GetInt32(2),
        SlotId: reader.GetInt32(3),
        VisitDate: reader.GetFieldValue<DateOnly>(4),
        Status: reader.GetString(5),
        QueueNumber: reader.IsDBNull(6) ? null : reader.GetInt32(6),
        CreatedAt: ToVietnamTime(reader.GetFieldValue<DateTimeOffset>(7)),
        UpdatedAt: ToVietnamTime(reader.GetFieldValue<DateTimeOffset>(8)));

    // Npgsql trả timestamptz theo UTC; đổi sang +07:00 để JSON giống dữ liệu RAM các tuần trước.
    private static DateTimeOffset ToVietnamTime(DateTimeOffset value) => value.ToOffset(TimeSpan.FromHours(7));
}

// Tuần 6: kết quả đặt lịch kèm mã job cấp số đã ghi vào outbox.
sealed record CreatedBooking(AppointmentDto Appointment, Guid JobId);
sealed record PendingNumberingRequest(Guid AppointmentId, Guid JobId);

// Kết quả thao tác ghi: hoặc có giá trị, hoặc có mã HTTP + lỗi để endpoint trả về.
sealed record StoreResult<T>(T? Value, int StatusCode, ApiError? Error)
{
    public static StoreResult<T> Ok(T value) => new(value, 200, null);
    public static StoreResult<T> Fail(int statusCode, string code, string message) =>
        new(default, statusCode, new ApiError(code, message));
}
