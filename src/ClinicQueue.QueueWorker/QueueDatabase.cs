using Npgsql;

namespace ClinicQueue.QueueWorker;

// Mọi thay đổi số thứ tự và lượt khám nằm ở đây. Chỉ QueueWorker ghi các thay đổi này
// (plan.md: "chỉ worker sinh số và chuyển lượt"); AppointmentApi chỉ đặt/hủy lịch.
public sealed class QueueDatabase(NpgsqlDataSource dataSource)
{
    // Cấp số theo P02/P04, chuyển từ NumberingGrpcService (tuần 5) sang.
    // Idempotent: job bị giao lại (at-least-once) cho lịch đã có số thì trả lại số cũ, không cấp số thứ hai.
    public async Task<NumberingOutcome> AssignNumberAsync(Guid appointmentId, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Khóa dòng lịch hẹn: DELETE /appointments/{id} cũng khóa dòng này, nên không thể
        // vừa hủy vừa nhận số (P04).
        await using var select = new NpgsqlCommand(
            """
            SELECT doctor_id, visit_date, status, queue_number, updated_at
            FROM appointments WHERE id = @id FOR UPDATE
            """, connection, transaction);
        select.Parameters.AddWithValue("id", appointmentId);

        int doctorId;
        DateOnly visitDate;
        string status;
        int? number;
        DateTimeOffset updatedAt;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return NumberingOutcome.NotFound(appointmentId);
            }
            doctorId = reader.GetInt32(0);
            visitDate = reader.GetFieldValue<DateOnly>(1);
            status = reader.GetString(2);
            number = reader.IsDBNull(3) ? null : reader.GetInt32(3);
            updatedAt = reader.GetFieldValue<DateTimeOffset>(4);
        }

        if (status != "PendingNumber")
        {
            // Đã hủy (P04) hoặc đã có số: không làm gì thêm.
            await transaction.CommitAsync(ct);
            var kind = status == "Cancelled" ? NumberingResult.Cancelled : NumberingResult.AlreadyNumbered;
            return new NumberingOutcome(kind, appointmentId, doctorId, visitDate, status, number, updatedAt);
        }

        // Lấy số mới nguyên tử qua bảng đếm theo bác sĩ + ngày (P02).
        await using var counter = new NpgsqlCommand(
            """
            INSERT INTO queue_counters (doctor_id, visit_date, last_number)
            VALUES (@doctorId, @visitDate, 1)
            ON CONFLICT (doctor_id, visit_date)
            DO UPDATE SET last_number = queue_counters.last_number + 1
            RETURNING last_number
            """, connection, transaction);
        counter.Parameters.AddWithValue("doctorId", doctorId);
        counter.Parameters.AddWithValue("visitDate", visitDate);
        var newNumber = (int)(await counter.ExecuteScalarAsync(ct))!;

        await using var update = new NpgsqlCommand(
            """
            UPDATE appointments SET status = 'Queued', queue_number = @number, updated_at = now()
            WHERE id = @id RETURNING updated_at
            """, connection, transaction);
        update.Parameters.AddWithValue("number", newNumber);
        update.Parameters.AddWithValue("id", appointmentId);
        // Npgsql trả timestamptz dạng DateTime (Kind = Utc).
        updatedAt = new DateTimeOffset((DateTime)(await update.ExecuteScalarAsync(ct))!);

        await transaction.CommitAsync(ct);
        return new NumberingOutcome(NumberingResult.Assigned, appointmentId, doctorId, visitDate, "Queued", newNumber, updatedAt);
    }

    // F06 gọi lượt: lượt đang khám -> Completed; số nhỏ nhất còn Queued -> InService (bỏ qua số đã hủy, P03);
    // cập nhật queue_counters.serving_number. CommandId ghi cùng giao dịch để lệnh giao lại không gọi thêm lượt.
    public async Task<CallNextOutcome> CallNextAsync(
        Guid commandId, int doctorId, DateOnly visitDate, bool checkServing, int? expectedServing, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Khóa dòng đếm của bác sĩ + ngày: hai lệnh gọi lượt (kể cả từ hai worker) chạy lần lượt.
        int? currentServing;
        await using (var ensure = new NpgsqlCommand(
            """
            INSERT INTO queue_counters (doctor_id, visit_date) VALUES (@doctorId, @visitDate)
            ON CONFLICT (doctor_id, visit_date) DO NOTHING;
            SELECT serving_number FROM queue_counters
            WHERE doctor_id = @doctorId AND visit_date = @visitDate FOR UPDATE;
            """, connection, transaction))
        {
            ensure.Parameters.AddWithValue("doctorId", doctorId);
            ensure.Parameters.AddWithValue("visitDate", visitDate);
            currentServing = await ensure.ExecuteScalarAsync(ct) as int?;
        }

        await using (var remember = new NpgsqlCommand(
            """
            INSERT INTO processed_commands (command_id, command_type) VALUES (@id, 'CallNext')
            ON CONFLICT (command_id) DO NOTHING
            """, connection, transaction))
        {
            remember.Parameters.AddWithValue("id", commandId);
            if (await remember.ExecuteNonQueryAsync(ct) == 0)
            {
                // Lệnh bị giao lại: không đổi gì nữa, chỉ đọc lại kết quả lần trước để phát lại sự kiện (tuần 7).
                var earlier = await ReadEarlierResultAsync(
                    connection, transaction, commandId, doctorId, visitDate, currentServing, ct);
                await transaction.RollbackAsync(ct);
                return earlier;
            }
        }

        // Người bấm nhìn thấy một lượt khác với lượt hiện tại: lệnh trước đã được xử lý rồi. Bỏ qua lệnh này,
        // nếu không bệnh nhân vừa được gọi sẽ bị chuyển Completed ngay (ví dụ bấm hai lần lúc worker đang tắt).
        if (checkServing && currentServing != expectedServing)
        {
            await transaction.RollbackAsync(ct);
            return new CallNextOutcome(CallNextResult.Stale, doctorId, visitDate, null, null, currentServing, 0);
        }

        // Bước 1: kết thúc lượt đang khám (nếu có).
        QueueTurn? completed = null;
        await using (var finish = new NpgsqlCommand(
            """
            UPDATE appointments SET status = 'Completed', updated_at = now()
            WHERE doctor_id = @doctorId AND visit_date = @visitDate AND status = 'InService'
            RETURNING id, queue_number, updated_at
            """, connection, transaction))
        {
            finish.Parameters.AddWithValue("doctorId", doctorId);
            finish.Parameters.AddWithValue("visitDate", visitDate);
            await using var reader = await finish.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                completed = new QueueTurn(reader.GetGuid(0), reader.GetInt32(1), "Completed", reader.GetFieldValue<DateTimeOffset>(2));
            }
        }

        // Bước 2: gọi số nhỏ nhất còn Queued. Điều kiện status = 'Queued' nằm ngay trong UPDATE nên
        // lịch vừa bị hủy song song không bị gọi; khi đó thử số kế tiếp.
        QueueTurn? called = null;
        for (var attempt = 0; attempt < 5 && called is null; attempt++)
        {
            await using var call = new NpgsqlCommand(
                """
                UPDATE appointments SET status = 'InService', updated_at = now()
                WHERE id = (SELECT id FROM appointments
                            WHERE doctor_id = @doctorId AND visit_date = @visitDate AND status = 'Queued'
                            ORDER BY queue_number LIMIT 1)
                  AND status = 'Queued'
                RETURNING id, queue_number, updated_at
                """, connection, transaction);
            call.Parameters.AddWithValue("doctorId", doctorId);
            call.Parameters.AddWithValue("visitDate", visitDate);
            await using var reader = await call.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                called = new QueueTurn(reader.GetGuid(0), reader.GetInt32(1), "InService", reader.GetFieldValue<DateTimeOffset>(2));
            }
            else
            {
                await reader.CloseAsync();
                if (!await AnyQueuedAsync(connection, transaction, doctorId, visitDate, ct)) break;
            }
        }

        // Bước 3: lượt đang phục vụ = số vừa gọi, hoặc null khi không còn ai chờ.
        await using (var serving = new NpgsqlCommand(
            """
            UPDATE queue_counters SET serving_number = @serving
            WHERE doctor_id = @doctorId AND visit_date = @visitDate
            """, connection, transaction))
        {
            serving.Parameters.Add(new NpgsqlParameter<int?>("serving", called?.QueueNumber));
            serving.Parameters.AddWithValue("doctorId", doctorId);
            serving.Parameters.AddWithValue("visitDate", visitDate);
            await serving.ExecuteNonQueryAsync(ct);
        }

        var remaining = await CountQueuedAsync(connection, transaction, doctorId, visitDate, ct);

        await transaction.CommitAsync(ct);
        return new CallNextOutcome(CallNextResult.Done, doctorId, visitDate, completed, called, called?.QueueNumber, remaining);
    }

    // Tuần 7: dựng lại kết quả của một lệnh đã xử lý, dùng khi worker chết sau commit mà chưa phát xong sự kiện.
    // Không cần bảng mới: trong PostgreSQL, now() đứng yên suốt một giao dịch, nên lịch do chính lệnh đó đổi có
    // updated_at bằng đúng processed_at của lệnh. Lịch đã bị lệnh sau đổi tiếp thì không khớp nữa và được bỏ qua,
    // vì lệnh sau tự phát sự kiện của nó.
    private static async Task<CallNextOutcome> ReadEarlierResultAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid commandId, int doctorId, DateOnly visitDate, int? currentServing, CancellationToken ct)
    {
        QueueTurn? completed = null, called = null;
        await using (var select = new NpgsqlCommand(
            """
            SELECT a.id, a.queue_number, a.status, a.updated_at
            FROM processed_commands c
            JOIN appointments a ON a.updated_at = c.processed_at
            WHERE c.command_id = @id AND a.doctor_id = @doctorId AND a.visit_date = @visitDate
              AND a.status IN ('InService', 'Completed')
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("id", commandId);
            select.Parameters.AddWithValue("doctorId", doctorId);
            select.Parameters.AddWithValue("visitDate", visitDate);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var turn = new QueueTurn(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3));
                if (turn.Status == "Completed") completed = turn;
                else called = turn;
            }
        }

        var remaining = await CountQueuedAsync(connection, transaction, doctorId, visitDate, ct);
        return new CallNextOutcome(CallNextResult.Duplicate, doctorId, visitDate, completed, called, currentServing, remaining);
    }

    private static async Task<int> CountQueuedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int doctorId, DateOnly visitDate, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM appointments WHERE doctor_id = @d AND visit_date = @v AND status = 'Queued'",
            connection, transaction);
        command.Parameters.AddWithValue("d", doctorId);
        command.Parameters.AddWithValue("v", visitDate);
        return (int)(long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task<bool> AnyQueuedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int doctorId, DateOnly visitDate, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM appointments WHERE doctor_id = @d AND visit_date = @v AND status = 'Queued')",
            connection, transaction);
        command.Parameters.AddWithValue("d", doctorId);
        command.Parameters.AddWithValue("v", visitDate);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }
}

public enum NumberingResult { Assigned, AlreadyNumbered, Cancelled, NotFound }

public sealed record NumberingOutcome(
    NumberingResult Result,
    Guid AppointmentId,
    int DoctorId,
    DateOnly VisitDate,
    string Status,
    int? QueueNumber,
    DateTimeOffset UpdatedAt)
{
    public static NumberingOutcome NotFound(Guid id) =>
        new(NumberingResult.NotFound, id, 0, default, "NotFound", null, DateTimeOffset.UtcNow);
}

public sealed record QueueTurn(Guid AppointmentId, int QueueNumber, string Status, DateTimeOffset UpdatedAt);

public enum CallNextResult { Done, Duplicate, Stale }

public sealed record CallNextOutcome(
    CallNextResult Result,
    int DoctorId,
    DateOnly VisitDate,
    QueueTurn? Completed,
    QueueTurn? Called,
    int? ServingNumber,
    int RemainingQueued);
