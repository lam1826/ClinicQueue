using ClinicQueue.Contracts;
using Microsoft.Extensions.Options;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace ClinicQueue.QueueWorker;

// GT06 §6.3 (Listing worker tr. 16), TH06 bước 3–4: consumer với manual ACK.
// Thứ tự cho mỗi message: đọc JSON -> xử lý trong giao dịch PostgreSQL -> commit -> ACK.
// ACK sau commit nghĩa là worker chết giữa chừng thì RabbitMQ giao lại message (at-least-once);
// QueueDatabase xử lý idempotent nên giao lại không tạo số thứ hai hay gọi thêm lượt.
// Tuần 7 (GT07 tr. 16–18): thêm một bước giữa commit và ACK là phát SỰ KIỆN lên topic exchange clinicqueue.events.
// Thứ tự commit -> phát -> ACK: worker chết trước ACK thì message được giao lại, worker thấy việc đã làm xong
// và PHÁT LẠI sự kiện, không bỏ qua chỉ vì số hay lượt đã có.
public sealed class QueueConsumerService(
    IOptions<RabbitMqSettings> rabbitOptions,
    IOptions<WorkerSettings> workerOptions,
    QueueDatabase database,
    ILogger<QueueConsumerService> logger) : BackgroundService
{
    private readonly RabbitMqSettings rabbit = rabbitOptions.Value;
    private readonly WorkerSettings settings = workerOptions.Value;
    private IConnection? connection;
    private IConnection? eventConnection;
    private IChannel? channel;
    private IChannel? eventChannel;
    // Không publish đồng thời trên một channel: sau khi nối lại RabbitMQ, lần xử lý cũ có thể còn chạy
    // song song với message vừa được giao lại.
    private readonly SemaphoreSlim publishGate = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Broker có thể chưa sẵn sàng lúc worker khởi động (đặc biệt trong Docker, GT08 tr. 17):
        // thử lại có giới hạn thời gian chờ, tăng dần tới 30 giây, thay vì thoát ngay.
        var delay = TimeSpan.FromSeconds(2);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConnectAndConsumeAsync(stoppingToken);
                break;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Chua ket noi duoc RabbitMQ {Host}:{Port} ({Error}); thu lai sau {Seconds} giay",
                    rabbit.HostName, rabbit.Port, exception.Message, delay.TotalSeconds);
                await CloseAsync(); // lỗi ở bước khai báo thì kết nối đã mở; đóng lại trước khi thử tiếp
                await Task.Delay(delay, stoppingToken);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }

        // Đã đăng ký consumer; từ đây message đến qua callback. Chờ tới khi host dừng.
        await Task.Delay(Timeout.Infinite, stoppingToken).ContinueWith(_ => { });
    }

    private async Task ConnectAndConsumeAsync(CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            HostName = rabbit.HostName,
            Port = rabbit.Port,
            UserName = rabbit.UserName,
            Password = rabbit.Password,
            VirtualHost = rabbit.VirtualHost,
            ClientProvidedName = "ClinicQueue.QueueWorker",
            // Mất kết nối khi đang chạy: thư viện tự nối lại và đăng ký lại consumer (GT06 tr. 11).
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
        };

        connection = await factory.CreateConnectionAsync(ct);
        channel = await connection.CreateChannelAsync(cancellationToken: ct);

        // Cùng cấu hình với AppointmentApi; khai báo ở cả hai phía nên bên nào chạy trước cũng được.
        foreach (var queue in new[] { QueueNames.NumberingJobs, QueueNames.QueueCommands })
        {
            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
                arguments: null, cancellationToken: ct);
        }

        // Phát sự kiện trên KẾT NỐI RIÊNG. Nếu dùng chung kết nối với consumer mà RabbitMQ chết đột ngột: thư viện đợi
        // hàm xử lý chạy xong mới báo đóng channel phát, còn hàm xử lý lại đang đợi xác nhận trên chính channel đó,
        // nên worker treo mãi (gặp khi kiểm thử, ca G4–G5). Kết nối riêng thì lần phát lỗi ngay và message được giao lại.
        eventConnection = await factory.CreateConnectionAsync("ClinicQueue.QueueWorker (su kien)", ct);
        // Publisher confirm: chỉ ACK message khi broker đã nhận sự kiện.
        eventChannel = await eventConnection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        await eventChannel.ExchangeDeclareAsync(EventExchanges.Events, ExchangeType.Topic, durable: true,
            autoDelete: false, arguments: null, cancellationToken: ct);

        // prefetch: số message chưa ACK tối đa cho mỗi consumer trên channel này.
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: settings.PrefetchCount, global: false, ct);

        var numberingConsumer = new AsyncEventingBasicConsumer(channel);
        numberingConsumer.ReceivedAsync += (_, delivery) =>
            HandleAsync<AssignNumberJob>(delivery, QueueNames.NumberingJobs, IsValid, ProcessAssignNumberAsync, ct);
        await channel.BasicConsumeAsync(QueueNames.NumberingJobs, autoAck: false, numberingConsumer, ct);

        var commandConsumer = new AsyncEventingBasicConsumer(channel);
        commandConsumer.ReceivedAsync += (_, delivery) =>
            HandleAsync<CallNextCommand>(delivery, QueueNames.QueueCommands, IsValid, ProcessCallNextAsync, ct);
        await channel.BasicConsumeAsync(QueueNames.QueueCommands, autoAck: false, commandConsumer, ct);

        logger.LogInformation("QueueWorker dang nghe {Jobs} va {Commands} (prefetch {Prefetch})",
            QueueNames.NumberingJobs, QueueNames.QueueCommands, settings.PrefetchCount);
    }

    // Khung xử lý chung cho mọi message: giải mã, kiểm tra, xử lý (gồm phát sự kiện), rồi ACK/NACK đúng một lần.
    private async Task HandleAsync<T>(
        BasicDeliverEventArgs delivery,
        string queue,
        Func<T, bool> isValid,
        Func<T, BasicDeliverEventArgs, CancellationToken, Task> process,
        CancellationToken ct) where T : class
    {
        var activeChannel = channel!;
        var message = ContractJson.TryDeserialize<T>(delivery.Body.Span);
        if (message is null || !isValid(message))
        {
            // Message hỏng thì gửi lại bao nhiêu lần cũng hỏng: NACK không requeue để loại bỏ
            // (chưa có dead-letter exchange nên message bị bỏ; ghi log để còn dấu vết). TH06 tr. 3.
            logger.LogError("Loai bo message khong hop le tren {Queue} (MessageId {MessageId}): {Body}",
                queue, delivery.BasicProperties.MessageId, ContractJson.Preview(delivery.Body.Span));
            await activeChannel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, ct);
            return;
        }

        try
        {
            if (delivery.Redelivered)
            {
                logger.LogInformation("Nhan lai message {MessageId} (redelivered) tren {Queue}",
                    delivery.BasicProperties.MessageId, queue);
            }

            if (settings.ProcessingDelayMs > 0)
            {
                await Task.Delay(settings.ProcessingDelayMs, ct);
            }

            await process(message, delivery, ct);
            await activeChannel.BasicAckAsync(delivery.DeliveryTag, multiple: false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Worker đang dừng: không ACK. Message còn Unacked sẽ được RabbitMQ trả về queue khi channel đóng.
            logger.LogInformation("Dung worker khi dang xu ly {MessageId}; message se duoc giao lai",
                delivery.BasicProperties.MessageId);
        }
        catch (Exception exception) when (IsTransient(exception))
        {
            // Lỗi tạm thời (PostgreSQL tắt, chưa phát được sự kiện...): chờ rồi đưa message về queue để thử lại sau.
            logger.LogWarning("Loi tam thoi khi xu ly {MessageId}: {Error}. Requeue sau {Seconds} giay",
                delivery.BasicProperties.MessageId, exception.Message, settings.TransientRetryDelaySeconds);
            await Task.Delay(TimeSpan.FromSeconds(settings.TransientRetryDelaySeconds), ct);
            try
            {
                await activeChannel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, ct);
            }
            catch (RabbitMQClientException nackError)
            {
                // Mất kết nối RabbitMQ: message chưa ACK tự quay về queue, không cần NACK nữa.
                logger.LogWarning("Khong NACK duoc ({Error}); broker se tu giao lai message", nackError.Message);
            }
        }
        catch (Exception exception)
        {
            // Lỗi không lường trước: không requeue vô hạn (plan.md, rủi ro thông điệp độc hại).
            logger.LogError(exception, "Loi khong xu ly duoc message {MessageId}; loai bo", delivery.BasicProperties.MessageId);
            await activeChannel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, ct);
        }
    }

    private static bool IsValid(AssignNumberJob job) => job.AppointmentId != Guid.Empty;

    private static bool IsValid(CallNextCommand command) =>
        command.CommandId != Guid.Empty && command.DoctorId > 0 && command.VisitDate != default;

    private static bool IsTransient(Exception exception) => exception switch
    {
        NpgsqlException npgsql => npgsql.IsTransient || npgsql.InnerException is System.Net.Sockets.SocketException,
        TimeoutException => true,
        System.Net.Sockets.SocketException => true,
        // Tuần 7: đã commit nhưng chưa phát/ACK được (broker mất kết nối, không xác nhận) thì phải giữ message lại.
        RabbitMQClientException or IOException => true,
        _ => false
    };

    private async Task ProcessAssignNumberAsync(AssignNumberJob job, BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        var outcome = await database.AssignNumberAsync(job.AppointmentId, ct);
        switch (outcome.Result)
        {
            case NumberingResult.Assigned:
                logger.LogInformation("Cap so {Number} cho lich {AppointmentId} (bac si {DoctorId}, ngay {VisitDate})",
                    outcome.QueueNumber, outcome.AppointmentId, outcome.DoctorId, outcome.VisitDate);
                await PublishStatusAsync(outcome.AppointmentId, outcome.DoctorId, outcome.VisitDate,
                    outcome.Status, outcome.QueueNumber, outcome.UpdatedAt, ct);
                break;
            case NumberingResult.AlreadyNumbered:
                // Lần trước có thể đã commit mà chưa kịp phát sự kiện: phát lại trạng thái hiện tại.
                // EventId tất định nên NotificationService nhận ra nếu đây là bản trùng.
                logger.LogInformation("Lich {AppointmentId} da co so {Number} ({Status}); khong cap lai, chi phat lai su kien",
                    outcome.AppointmentId, outcome.QueueNumber, outcome.Status);
                await PublishStatusAsync(outcome.AppointmentId, outcome.DoctorId, outcome.VisitDate,
                    outcome.Status, outcome.QueueNumber, outcome.UpdatedAt, ct);
                break;
            case NumberingResult.Cancelled:
                logger.LogInformation("Lich {AppointmentId} da huy; khong cap so (P04)", outcome.AppointmentId);
                break;
            case NumberingResult.NotFound:
                logger.LogWarning("Khong tim thay lich {AppointmentId}; bo job", outcome.AppointmentId);
                break;
        }
    }

    private async Task ProcessCallNextAsync(CallNextCommand command, BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        var outcome = await database.CallNextAsync(
            command.CommandId, command.DoctorId, command.VisitDate, command.CheckServing, command.ExpectedServing, ct);
        if (outcome.Result == CallNextResult.Stale)
        {
            logger.LogInformation("Lenh goi luot {CommandId} da cu: nguoi bam thay luot {Expected}, hien la {Serving}; bo qua",
                command.CommandId, command.ExpectedServing?.ToString() ?? "-", outcome.ServingNumber?.ToString() ?? "-");
            return;
        }
        if (outcome.Result == CallNextResult.Duplicate)
        {
            // Lệnh bị giao lại: không gọi thêm lượt, chỉ phát lại đủ các sự kiện của lần trước. Nếu chỉ phát lại
            // lượt đang phục vụ thì màn hình nhân viên đúng nhưng bệnh nhân vừa được gọi không bao giờ hay biết.
            logger.LogInformation("Lenh goi luot {CommandId} da xu ly truoc do; khong goi them, chi phat lai su kien",
                command.CommandId);
        }
        else
        {
            logger.LogInformation(
                "Goi luot bac si {DoctorId} ngay {VisitDate}: xong so {Completed}, goi so {Called}, con {Remaining} nguoi cho",
                outcome.DoctorId, outcome.VisitDate,
                outcome.Completed?.QueueNumber.ToString() ?? "-",
                outcome.Called?.QueueNumber.ToString() ?? "-",
                outcome.RemainingQueued);
        }

        foreach (var turn in new[] { outcome.Completed, outcome.Called })
        {
            if (turn is null) continue;
            await PublishStatusAsync(turn.AppointmentId, outcome.DoctorId, outcome.VisitDate,
                turn.Status, turn.QueueNumber, turn.UpdatedAt, ct);
        }
        var serving = QueueServingChangedEvent.Create(
            command.CommandId, outcome.DoctorId, outcome.VisitDate, outcome.ServingNumber, outcome.RemainingQueued);
        await PublishEventAsync(EventRoutingKeys.QueueServingChanged, serving.EventId, serving.EventType, serving, ct);
    }

    private Task PublishStatusAsync(
        Guid appointmentId, int doctorId, DateOnly visitDate, string status, int? number, DateTimeOffset updatedAt, CancellationToken ct)
    {
        var evt = AppointmentStatusChangedEvent.Create(appointmentId, doctorId, visitDate, status, number, updatedAt);
        return PublishEventAsync(EventRoutingKeys.ForStatus(status), evt.EventId, evt.EventType, evt, ct);
    }

    // GT07 tr. 9, 17: phát lên topic exchange, persistent, MessageId = EventId, Type = EventType.
    // mandatory: false như giáo trình: chưa có queue nào gắn vào exchange thì sự kiện bị bỏ, không phải lỗi của
    // worker. Vì vậy NotificationService phải tạo queue và binding TRƯỚC khi có sự kiện đầu tiên.
    private async Task PublishEventAsync<T>(string routingKey, Guid eventId, string eventType, T evt, CancellationToken ct)
    {
        if (settings.PublishDelayMs > 0)
        {
            await Task.Delay(settings.PublishDelayMs, ct);
        }

        await publishGate.WaitAsync(ct);
        try
        {
            var properties = new BasicProperties
            {
                Persistent = true,
                MessageId = eventId.ToString(),
                Type = eventType,
                ContentType = ContractJson.ContentType,
                Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            };
            await eventChannel!.BasicPublishAsync(EventExchanges.Events, routingKey, mandatory: false,
                properties, ContractJson.Serialize(evt), ct);
            logger.LogInformation("Phat su kien {RoutingKey} ({EventId})", routingKey, eventId);
        }
        finally
        {
            publishGate.Release();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // GT08 tr. 12: dừng êm. Đóng kết nối thì message chưa ACK được trả về queue.
        await base.StopAsync(cancellationToken);
        await CloseAsync();
        logger.LogInformation("QueueWorker da dung");
    }

    private async Task CloseAsync()
    {
        try
        {
            // Đóng kết nối là đóng luôn các channel bên trong.
            if (connection is not null) await connection.DisposeAsync();
            if (eventConnection is not null) await eventConnection.DisposeAsync();
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Bo qua loi khi dong ket noi RabbitMQ");
        }
        connection = eventConnection = null;
    }
}
