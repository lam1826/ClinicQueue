namespace ClinicQueue.NotificationService;

// Khử trùng EventId trong RAM, có giới hạn kích thước (GT07 tr. 10–12 dùng ConcurrentDictionary không giới hạn).
// Chỉ nhớ 2000 sự kiện gần nhất: đủ cho việc giao lại ngay sau sự cố; khởi động lại thì quên hết.
// Quên cũng không sao: đẩy lại một trạng thái đã đẩy chỉ khiến trình duyệt vẽ lại cùng dữ liệu.
public sealed class RecentEventIds
{
    private const int Capacity = 2000;
    private readonly HashSet<Guid> seen = [];
    private readonly Queue<Guid> order = new();
    private readonly Lock gate = new();

    public bool Seen(Guid eventId)
    {
        lock (gate) return seen.Contains(eventId);
    }

    // Chỉ ghi nhớ SAU khi đã đẩy SignalR thành công: đẩy lỗi thì sự kiện được giao lại và không bị coi là trùng.
    public void Remember(Guid eventId)
    {
        lock (gate)
        {
            if (!seen.Add(eventId)) return;
            order.Enqueue(eventId);
            if (order.Count > Capacity) seen.Remove(order.Dequeue());
        }
    }
}

// Số liệu đơn giản để xem qua GET / (và healthcheck tuần 8).
public sealed class SubscriberStatus
{
    private long received, forwarded, duplicates, rejected;
    public volatile bool Connected;

    public void Received() => Interlocked.Increment(ref received);
    public void Forwarded() => Interlocked.Increment(ref forwarded);
    public void Duplicate() => Interlocked.Increment(ref duplicates);
    public void Rejected() => Interlocked.Increment(ref rejected);

    public object Snapshot() => new
    {
        connected = Connected,
        received = Interlocked.Read(ref received),
        forwarded = Interlocked.Read(ref forwarded),
        duplicates = Interlocked.Read(ref duplicates),
        rejected = Interlocked.Read(ref rejected)
    };
}
