namespace ClinicQueue.Contracts;

// Tên queue đặt ở một chỗ để producer (AppointmentApi) và consumer (QueueWorker) không lệch nhau
// (GT06 tr. 8, QueueNames). Cả hai queue đều durable, exclusive = false, autoDelete = false.
public static class QueueNames
{
    // Lệnh "hãy cấp số cho lịch hẹn này" (F03, F04).
    public const string NumberingJobs = "clinicqueue.numbering.jobs";

    // Lệnh "gọi lượt tiếp theo của bác sĩ" (F05, F06).
    public const string QueueCommands = "clinicqueue.queue.commands";
}

// Giá trị của thuộc tính Type trong BasicProperties, giúp đọc log/giao diện quản trị RabbitMQ dễ hơn.
public static class MessageTypes
{
    public const string AssignNumber = "AssignNumberJob";
    public const string CallNext = "CallNextCommand";
}
