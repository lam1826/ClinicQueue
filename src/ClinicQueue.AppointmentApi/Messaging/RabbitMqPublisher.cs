using ClinicQueue.Contracts;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

// Tuần 6 (GT06 §6.3, TH06 bước 2): producer của AppointmentApi.
// Khác mẫu GT06 tr. 14 (mỗi lần gửi mở một connection mới), ở đây giữ MỘT connection và MỘT channel
// cho cả tiến trình (GT06 tr. 10–11 khuyên dùng lại connection), mở lười ở lần gửi đầu tiên.
// Nhờ mở lười, API vẫn khởi động và vẫn nhận đặt lịch khi RabbitMQ đang tắt: job nằm trong outbox chờ gửi lại.
sealed class RabbitMqPublisher(IOptions<RabbitMqSettings> options, ILogger<RabbitMqPublisher> logger) : IAsyncDisposable
{
    private readonly RabbitMqSettings settings = options.Value;
    // IChannel không nên dùng đồng thời từ nhiều luồng; khóa này xếp hàng các lần gửi.
    private readonly SemaphoreSlim gate = new(1, 1);
    private IConnection? connection;
    private IChannel? channel;

    // Gửi LỆNH vào một queue qua default exchange (tuần 6): routing key = tên queue.
    // mandatory: true + publisher confirm: nếu broker không định tuyến được hoặc không nhận,
    // lời gọi ném lỗi thay vì "gửi vào hư không" (khác mandatory: false của mẫu GT06 tr. 15).
    public Task PublishAsync<T>(string queueName, string messageType, Guid messageId, T message, CancellationToken ct) =>
        SendAsync(string.Empty, queueName, mandatory: true, messageType, messageId, message, ct);

    // Tuần 7: phát SỰ KIỆN lên topic exchange clinicqueue.events (API phát appointment.cancelled khi hủy lịch).
    // mandatory: false: chưa có subscriber nào thì sự kiện bị bỏ, không phải lỗi của API (GT07 tr. 9, 17).
    public Task PublishEventAsync<T>(string routingKey, string eventType, Guid eventId, T evt, CancellationToken ct) =>
        SendAsync(EventExchanges.Events, routingKey, mandatory: false, eventType, eventId, evt, ct);

    private async Task SendAsync<T>(
        string exchange, string routingKey, bool mandatory, string messageType, Guid messageId, T message, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var activeChannel = await EnsureChannelAsync(ct);

            var properties = new BasicProperties
            {
                Persistent = true,                     // message được ghi đĩa trong queue durable (GT06 tr. 8)
                MessageId = messageId.ToString(),       // để consumer nhận diện message giao lại
                ContentType = ContractJson.ContentType,
                Type = messageType,
                Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            };

            await activeChannel.BasicPublishAsync(
                exchange: exchange,
                routingKey: routingKey,
                mandatory: mandatory,
                basicProperties: properties,
                body: ContractJson.Serialize(message),
                cancellationToken: ct);
        }
        catch
        {
            // Kênh/kết nối có thể đã hỏng: bỏ đi để lần sau mở lại từ đầu.
            await ResetAsync();
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IChannel> EnsureChannelAsync(CancellationToken ct)
    {
        if (channel is { IsOpen: true })
        {
            return channel;
        }

        await ResetAsync();

        var factory = new ConnectionFactory
        {
            HostName = settings.HostName,
            Port = settings.Port,
            UserName = settings.UserName,
            Password = settings.Password,
            VirtualHost = settings.VirtualHost,
            ClientProvidedName = "ClinicQueue.AppointmentApi",
            AutomaticRecoveryEnabled = true,                     // GT06 tr. 11
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
            RequestedConnectionTimeout = TimeSpan.FromSeconds(3) // broker tắt thì báo lỗi nhanh
        };

        connection = await factory.CreateConnectionAsync(ct);
        // Bật publisher confirm: BasicPublishAsync chỉ hoàn tất khi broker xác nhận đã nhận message.
        channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            ct);

        // Khai báo idempotent, cùng cấu hình với QueueWorker (GT06 tr. 7).
        foreach (var queue in new[] { QueueNames.NumberingJobs, QueueNames.QueueCommands })
        {
            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
                arguments: null, cancellationToken: ct);
        }
        await channel.ExchangeDeclareAsync(EventExchanges.Events, ExchangeType.Topic, durable: true,
            autoDelete: false, arguments: null, cancellationToken: ct);

        logger.LogInformation("Da ket noi RabbitMQ {Host}:{Port}", settings.HostName, settings.Port);
        return channel;
    }

    private async Task ResetAsync()
    {
        try
        {
            if (channel is not null) await channel.DisposeAsync();
            if (connection is not null) await connection.DisposeAsync();
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Bo qua loi khi dong ket noi RabbitMQ cu");
        }
        channel = null;
        connection = null;
    }

    public async ValueTask DisposeAsync()
    {
        await ResetAsync();
        gate.Dispose();
    }
}
