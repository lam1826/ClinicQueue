using ClinicQueue.Contracts;

// Tuần 6: tiến trình nền gửi lại các job cấp số còn nằm trong outbox (bảng numbering_requests).
// Ba trường hợp được xử lý chung một cách:
//   1. RabbitMQ tắt lúc đặt lịch: POST vẫn trả 202, job chờ ở đây và được gửi khi broker sống lại.
//   2. API tắt ngay sau khi lưu lịch, trước khi kịp publish.
//   3. Lịch PendingNumber còn sót từ tuần 5 (gRPC lỗi/chậm): lúc khởi động, relay tạo job cho chúng.
sealed class NumberingOutboxRelay(
    ClinicStore store,
    RabbitMqPublisher publisher,
    IConfiguration configuration,
    ILogger<NumberingOutboxRelay> logger) : BackgroundService
{
    private readonly TimeSpan interval = TimeSpan.FromSeconds(configuration.GetValue("Outbox:IntervalSeconds", 5.0));
    // Job đã gửi nhưng lịch vẫn PendingNumber sau khoảng này thì gửi lại (worker xử lý idempotent).
    private readonly TimeSpan republishAfter = TimeSpan.FromSeconds(configuration.GetValue("Outbox:RepublishAfterSeconds", 120.0));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backfilled = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!backfilled)
                {
                    var created = await store.BackfillNumberingRequestsAsync(stoppingToken);
                    backfilled = true;
                    if (created > 0)
                    {
                        logger.LogInformation("Tao job cap so cho {Count} lich PendingNumber con sot lai", created);
                    }
                }

                foreach (var pending in await store.GetNumberingRequestsToPublishAsync(republishAfter, 50, stoppingToken))
                {
                    var job = new AssignNumberJob(pending.JobId, pending.AppointmentId, DateTimeOffset.UtcNow);
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        await publisher.PublishAsync(QueueNames.NumberingJobs, MessageTypes.AssignNumber, job.JobId, job, timeout.Token);
                        await store.MarkNumberingPublishedAsync(pending.AppointmentId, stoppingToken);
                        logger.LogInformation("Outbox: da gui job cap so cho lich {AppointmentId}", pending.AppointmentId);
                    }
                    catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                    {
                        await store.MarkNumberingPublishFailedAsync(pending.AppointmentId, exception.Message, stoppingToken);
                        logger.LogWarning("Outbox: chua gui duoc job (RabbitMQ: {Error}); thu lai sau {Seconds} giay",
                            exception.Message, interval.TotalSeconds);
                        break; // broker đang lỗi: thôi lượt này, chờ chu kỳ sau
                    }
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // Ví dụ PostgreSQL tạm mất kết nối: ghi log rồi thử lại ở chu kỳ sau, không làm sập API.
                logger.LogWarning("Outbox: loi khi doc/ghi CSDL: {Error}", exception.Message);
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
