namespace ClinicQueue.Contracts;

// Tuần 7 (GT07 §7.3): SỰ KIỆN, khác LỆNH của tuần 6. Lệnh nói "hãy làm việc này" và có đúng một
// bên xử lý (một queue). Sự kiện nói "việc này đã xảy ra"; bên phát không biết ai nghe, mỗi bên nghe
// có queue riêng gắn vào exchange (GT07 tr. 3, 9, 21).
public static class EventExchanges
{
    // Topic exchange bền vững cho mọi sự kiện hàng đợi.
    public const string Events = "clinicqueue.events";
}

// Routing key dạng <đối tượng>.<việc>. Subscriber chọn bằng mẫu, ví dụ "appointment.*" hoặc "#".
public static class EventRoutingKeys
{
    public const string AppointmentNumbered = "appointment.numbered";   // PendingNumber -> Queued
    public const string AppointmentCalled = "appointment.called";       // Queued -> InService
    public const string AppointmentCompleted = "appointment.completed"; // InService -> Completed
    public const string AppointmentCancelled = "appointment.cancelled"; // -> Cancelled
    public const string QueueServingChanged = "queue.serving-changed";  // lượt đang phục vụ đổi

    public const string AllAppointments = "appointment.*";
    public const string AllQueues = "queue.*";

    public static string ForStatus(string status) => status switch
    {
        "Queued" => AppointmentNumbered,
        "InService" => AppointmentCalled,
        "Completed" => AppointmentCompleted,
        "Cancelled" => AppointmentCancelled,
        _ => "appointment.changed"
    };
}

// Hàng đợi của NotificationService: durable, exclusive = false, autoDelete = false (GT07 tr. 19).
// NotificationService tắt thì sự kiện vẫn tích lại đây, bật lên là nhận tiếp.
public static class NotificationQueues
{
    public const string Events = "clinicqueue.notification.events";
}

// Trạng thái một lịch hẹn vừa đổi. EventId dùng để khử trùng; Version để về sau thêm trường
// mà không làm hỏng subscriber cũ (GT07 tr. 8, 12). Subscriber bỏ qua trường lạ.
public sealed record AppointmentStatusChangedEvent(
    Guid EventId,
    string EventType,
    int Version,
    DateTimeOffset OccurredAt,
    Guid AppointmentId,
    int DoctorId,
    DateOnly VisitDate,
    string Status,
    int? QueueNumber,
    DateTimeOffset UpdatedAt)
{
    public const string TypeName = "AppointmentStatusChanged";

    // API (hủy lịch) và QueueWorker (cấp số, gọi lượt) tạo sự kiện ở cùng một chỗ nên không lệch nhau.
    public static AppointmentStatusChangedEvent Create(
        Guid appointmentId, int doctorId, DateOnly visitDate, string status, int? queueNumber, DateTimeOffset updatedAt) =>
        new(EventIds.ForAppointment(appointmentId, status, updatedAt), TypeName, 1, updatedAt,
            appointmentId, doctorId, visitDate, status, queueNumber, updatedAt);
}

// Lượt đang phục vụ của một bác sĩ trong ngày vừa đổi (F07).
public sealed record QueueServingChangedEvent(
    Guid EventId,
    string EventType,
    int Version,
    DateTimeOffset OccurredAt,
    int DoctorId,
    DateOnly VisitDate,
    int? ServingNumber,
    int QueuedCount)
{
    public const string TypeName = "QueueServingChanged";

    public static QueueServingChangedEvent Create(
        Guid commandId, int doctorId, DateOnly visitDate, int? servingNumber, int queuedCount) =>
        new(EventIds.ForServing(commandId), TypeName, 1, DateTimeOffset.UtcNow,
            doctorId, visitDate, servingNumber, queuedCount);
}
