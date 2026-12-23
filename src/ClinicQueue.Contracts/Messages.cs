namespace ClinicQueue.Contracts;

// Các message tuần 6 đều là LỆNH (command): yêu cầu QueueWorker làm một việc.
// Sự kiện ("việc đã xảy ra") của tuần 7 nằm ở Events.cs.

// Job cấp số. JobId dùng làm MessageId; nếu message bị giao lại (at-least-once),
// worker vẫn chỉ cấp một số vì kiểm tra trạng thái lịch trong giao dịch (P02, P04).
public sealed record AssignNumberJob(
    Guid JobId,
    Guid AppointmentId,
    DateTimeOffset RequestedAt);

// Lệnh gọi lượt tiếp theo: lượt đang khám (InService) chuyển Completed,
// số nhỏ nhất còn Queued chuyển InService. CommandId được ghi lại để lệnh giao lại không gọi thêm một lượt.
// CheckServing/ExpectedServing: lượt mà người bấm đang nhìn thấy (null = chưa phục vụ ai). Hai lần bấm là hai
// CommandId khác nhau, nên CommandId không chặn được; worker so lượt và bỏ lệnh cũ để không gọi qua hai người.
public sealed record CallNextCommand(
    Guid CommandId,
    int DoctorId,
    DateOnly VisitDate,
    DateTimeOffset RequestedAt,
    bool CheckServing = false,
    int? ExpectedServing = null);
