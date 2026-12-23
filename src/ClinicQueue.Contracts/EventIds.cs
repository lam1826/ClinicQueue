using System.Security.Cryptography;
using System.Text;

namespace ClinicQueue.Contracts;

// EventId tất định: cùng một thay đổi trạng thái luôn cho cùng một EventId.
// Worker phát lại sự kiện khi message bị giao lại (at-least-once) thì subscriber nhận ra bản trùng
// nhờ EventId, thay vì mỗi lần phát lại là một Guid mới.
public static class EventIds
{
    public static Guid From(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x50); // đánh dấu phiên bản 5 (dựa trên tên) cho dễ nhận
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    public static Guid ForAppointment(Guid appointmentId, string status, DateTimeOffset updatedAt) =>
        From($"appointment:{appointmentId}:{status}:{updatedAt.UtcTicks}");

    public static Guid ForServing(Guid commandId) => From($"serving:{commandId}");
}
