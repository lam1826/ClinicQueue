using ClinicQueue.Numbering.Grpc;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Npgsql;

namespace ClinicQueue.NumberingService.Services;

// GT05 §5.3.1 (Listing 5.6): kế thừa lớp cơ sở QueueNumbering.QueueNumberingBase do Grpc.Tools sinh từ numbering.proto.
// Dịch vụ này chỉ làm một việc: cấp số thứ tự trong PostgreSQL theo P02/P04 của data-model.md.
public sealed class NumberingGrpcService(
    NpgsqlDataSource dataSource,
    IConfiguration configuration,
    ILogger<NumberingGrpcService> logger) : QueueNumbering.QueueNumberingBase
{
    // Độ trễ giả lập (mặc định 0) để thử deadline của AppointmentApi, như TH05 thử "server chậm".
    private readonly int simulatedDelayMs = configuration.GetValue("Numbering:SimulatedDelayMs", 0);

    public override async Task<AssignNumberReply> AssignNumber(AssignNumberRequest request, ServerCallContext context)
    {
        // Lỗi do tham số: InvalidArgument (giống Divide chia 0 trong CalcGrpc).
        if (!Guid.TryParse(request.AppointmentId, out var appointmentId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "appointment_id khong phai Guid hop le."));
        }

        // Token này bị hủy khi API hết deadline hoặc ngắt kết nối: dừng chờ, rollback, không làm việc thừa.
        var cancellationToken = context.CancellationToken;

        if (simulatedDelayMs > 0)
        {
            await Task.Delay(simulatedDelayMs, cancellationToken);
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Bước 1: khóa dòng lịch hẹn. Đồng thời hủy lịch (DELETE) cũng phải chờ khóa này,
        // nên lịch vừa bị hủy không thể quay lại hàng chờ (P04).
        await using var select = new NpgsqlCommand(
            """
            SELECT doctor_id, visit_date, status, queue_number, updated_at
            FROM appointments
            WHERE id = @id
            FOR UPDATE
            """, connection, transaction);
        select.Parameters.AddWithValue("id", appointmentId);

        int doctorId;
        DateOnly visitDate;
        string status;
        int? existingNumber;
        DateTimeOffset updatedAt;

        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new RpcException(new Status(StatusCode.NotFound, "Khong tim thay lich hen."));
            }

            doctorId = reader.GetInt32(0);
            visitDate = reader.GetFieldValue<DateOnly>(1);
            status = reader.GetString(2);
            existingNumber = reader.IsDBNull(3) ? null : reader.GetInt32(3);
            updatedAt = reader.GetFieldValue<DateTimeOffset>(4);
        }

        if (status == "Cancelled")
        {
            // Trạng thái không cho phép thao tác: FailedPrecondition, không phải lỗi hệ thống.
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Lich hen da huy, khong cap so."));
        }

        if (existingNumber is not null)
        {
            // Gọi lặp (ví dụ API thử lại sau khi mất phản hồi): trả lại số cũ, không cấp số thứ hai (P02).
            await transaction.CommitAsync(cancellationToken);
            logger.LogInformation("Lich {AppointmentId} da co so {Number}, tra lai so cu", appointmentId, existingNumber);
            return BuildReply(appointmentId, existingNumber.Value, status, updatedAt, visitDate, newlyAssigned: false);
        }

        // Bước 2: lấy số mới một cách nguyên tử qua bảng đếm theo bác sĩ + ngày (P02).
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
        var number = (int)(await counter.ExecuteScalarAsync(cancellationToken))!;

        // Bước 3: gắn số vào lịch và chuyển PendingNumber -> Queued.
        await using var update = new NpgsqlCommand(
            """
            UPDATE appointments
            SET status = 'Queued', queue_number = @number, updated_at = now()
            WHERE id = @id
            RETURNING updated_at
            """, connection, transaction);
        update.Parameters.AddWithValue("number", number);
        update.Parameters.AddWithValue("id", appointmentId);
        // Npgsql trả timestamptz dạng DateTime (Kind = Utc).
        updatedAt = new DateTimeOffset((DateTime)(await update.ExecuteScalarAsync(cancellationToken))!);

        await transaction.CommitAsync(cancellationToken);

        logger.LogInformation(
            "Cap so {Number} cho lich {AppointmentId} (bac si {DoctorId}, ngay {VisitDate})",
            number, appointmentId, doctorId, visitDate);

        return BuildReply(appointmentId, number, "Queued", updatedAt, visitDate, newlyAssigned: true);
    }

    private static AssignNumberReply BuildReply(
        Guid appointmentId, int number, string status, DateTimeOffset updatedAt, DateOnly visitDate, bool newlyAssigned) =>
        new()
        {
            AppointmentId = appointmentId.ToString(),
            QueueNumber = number,
            Status = status,
            UpdatedAt = Timestamp.FromDateTimeOffset(updatedAt),
            NewlyAssigned = newlyAssigned,
            VisitDate = visitDate.ToString("yyyy-MM-dd")
        };
}
