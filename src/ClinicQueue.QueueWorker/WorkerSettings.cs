namespace ClinicQueue.QueueWorker;

public sealed class WorkerSettings
{
    public const string SectionName = "Worker";

    // Số message tối đa worker giữ mà chưa ACK (BasicQos). 1: xử lý xong mới nhận cái tiếp theo,
    // nên nhiều worker chạy cùng lúc chia việc đều (competing consumers, GT06 tr. 17).
    public ushort PrefetchCount { get; set; } = 1;

    // Độ trễ giả lập trước khi ACK, để kịp tắt worker giữa chừng và quan sát Unacked/redelivery (TH06 tr. 4).
    public int ProcessingDelayMs { get; set; }

    // Tuần 7: độ trễ giả lập giữa lúc commit PostgreSQL và lúc phát sự kiện, để kịp giết worker đúng khe hở đó
    // và quan sát lệnh được giao lại, sự kiện được phát lại.
    public int PublishDelayMs { get; set; }

    // Lỗi tạm thời (mất kết nối PostgreSQL): chờ chừng này rồi NACK requeue, tránh vòng lặp quay nhanh.
    public int TransientRetryDelaySeconds { get; set; } = 5;
}
