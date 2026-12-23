using Microsoft.AspNetCore.SignalR;

namespace ClinicQueue.NotificationService;

// Hub chỉ quản lý việc client đăng ký theo dõi; dữ liệu gốc lấy bằng REST từ AppointmentApi.
// Hai loại nhóm: một lịch hẹn (bệnh nhân) và một hàng đợi bác sĩ + ngày (màn hình gọi lượt).
public sealed class QueueHub(ILogger<QueueHub> logger) : Hub
{
    // Tham số Guid: mã sai định dạng bị từ chối ngay, mã hợp lệ luôn được chuẩn hóa
    // nên tên nhóm khớp với tên nhóm phía gửi (giữ từ tuần 3).
    public async Task WatchAppointment(Guid appointmentId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, HubGroups.ForAppointment(appointmentId));
        logger.LogInformation("Ket noi {ConnectionId} theo doi lich {AppointmentId}",
            Context.ConnectionId[..8], appointmentId);
    }

    // visitDate dạng yyyy-MM-dd. Để trống: theo dõi mọi ngày của bác sĩ. Trang gọi lượt dùng cách này khi
    // hàng đang trống, vì chưa biết lịch đầu tiên sẽ rơi vào ngày nào.
    public async Task WatchDoctorQueue(int doctorId, string? visitDate)
    {
        var group = QueueGroup(doctorId, visitDate);
        await Groups.AddToGroupAsync(Context.ConnectionId, group);
        logger.LogInformation("Ket noi {ConnectionId} theo doi {Group}", Context.ConnectionId[..8], group);
    }

    public Task UnwatchDoctorQueue(int doctorId, string? visitDate) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, QueueGroup(doctorId, visitDate));

    // GT03 §3.2.5: vòng đời kết nối phía máy chủ; ở đây chỉ ghi nhật ký.
    public override Task OnConnectedAsync()
    {
        logger.LogInformation("Ket noi SignalR moi {ConnectionId}", Context.ConnectionId[..8]);
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        logger.LogInformation("Ngat ket noi SignalR {ConnectionId} (loi: {Error})",
            Context.ConnectionId[..8], exception?.Message ?? "khong");
        return base.OnDisconnectedAsync(exception);
    }

    private static string QueueGroup(int doctorId, string? visitDate)
    {
        if (doctorId > 0 && string.IsNullOrWhiteSpace(visitDate))
        {
            return HubGroups.ForAnyDate(doctorId);
        }
        if (doctorId > 0 && DateOnly.TryParseExact(visitDate, "yyyy-MM-dd", out var date))
        {
            return HubGroups.ForQueue(doctorId, date);
        }
        throw new HubException("doctorId hoac visitDate (yyyy-MM-dd) khong hop le.");
    }
}

// Tạo tên nhóm ở một chỗ để phía tham gia nhóm và phía gửi không bao giờ lệch nhau.
public static class HubGroups
{
    public static string ForAppointment(Guid appointmentId) => $"appointment:{appointmentId}";
    public static string ForQueue(int doctorId, DateOnly date) => $"queue:{doctorId}:{date:yyyy-MM-dd}";
    public static string ForAnyDate(int doctorId) => $"queue:{doctorId}:any";
}

// Tên phương thức client đăng ký bằng connection.on(...). Giữ "AppointmentStatusChanged" như tuần 3.
public static class HubMethods
{
    public const string AppointmentStatusChanged = "AppointmentStatusChanged";
    public const string QueueChanged = "QueueChanged";
}
