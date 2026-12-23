using ClinicQueue.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ClinicQueue.NotificationService;

// GT07 §7.3 (tr. 19–20): subscriber nghiệp vụ dùng queue BỀN VỮNG riêng (durable, exclusive = false,
// autoDelete = false) gắn vào topic exchange. NotificationService tắt thì sự kiện tích lại trong queue;
// bật lên là nhận tiếp (khác queue tạm exclusive/autoDelete của mẫu §7.2 và TH07).
// Mỗi sự kiện: giải mã -> bỏ qua nếu trùng EventId -> đẩy SignalR tới nhóm -> ACK.
public sealed class QueueEventSubscriber(
    IOptions<RabbitMqSettings> options,
    IHubContext<QueueHub> hub,
    RecentEventIds recent,
    SubscriberStatus status,
    ILogger<QueueEventSubscriber> logger) : BackgroundService
{
    private enum Outcome { Forwarded, Duplicate, Invalid }

    private readonly RabbitMqSettings rabbit = options.Value;
    private IConnection? connection;
    private IChannel? channel;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Broker chưa sẵn sàng lúc khởi động: thử lại, thời gian chờ tăng dần tới 30 giây (như QueueWorker).
        var delay = TimeSpan.FromSeconds(2);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConnectAsync(stoppingToken);
                break;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Chua ket noi duoc RabbitMQ {Host}:{Port} ({Error}); thu lai sau {Seconds} giay",
                    rabbit.HostName, rabbit.Port, exception.Message, delay.TotalSeconds);
                await CloseAsync();
                await Task.Delay(delay, stoppingToken);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
        await Task.Delay(Timeout.Infinite, stoppingToken).ContinueWith(_ => { });
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            HostName = rabbit.HostName,
            Port = rabbit.Port,
            UserName = rabbit.UserName,
            Password = rabbit.Password,
            VirtualHost = rabbit.VirtualHost,
            ClientProvidedName = "ClinicQueue.NotificationService",
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
        };
        connection = await factory.CreateConnectionAsync(ct);
        connection.ConnectionShutdownAsync += (_, _) => { status.Connected = false; return Task.CompletedTask; };
        connection.RecoverySucceededAsync += (_, _) => { status.Connected = true; return Task.CompletedTask; };
        channel = await connection.CreateChannelAsync(cancellationToken: ct);

        // Queue và binding phải có TRƯỚC khi worker phát sự kiện: worker phát với mandatory: false,
        // sự kiện phát ra khi chưa có binding thì mất (TH07 tr. 2).
        await channel.ExchangeDeclareAsync(EventExchanges.Events, ExchangeType.Topic, durable: true,
            autoDelete: false, arguments: null, cancellationToken: ct);
        await channel.QueueDeclareAsync(NotificationQueues.Events, durable: true, exclusive: false, autoDelete: false,
            arguments: null, cancellationToken: ct);
        foreach (var pattern in new[] { EventRoutingKeys.AllAppointments, EventRoutingKeys.AllQueues })
        {
            await channel.QueueBindAsync(NotificationQueues.Events, EventExchanges.Events, pattern,
                arguments: null, cancellationToken: ct);
        }
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 20, global: false, ct);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => HandleAsync(delivery, ct);
        await channel.BasicConsumeAsync(NotificationQueues.Events, autoAck: false, consumer, ct);
        status.Connected = true;

        logger.LogInformation("NotificationService nghe {Queue} <- {Exchange} ({Patterns})",
            NotificationQueues.Events, EventExchanges.Events, $"{EventRoutingKeys.AllAppointments}, {EventRoutingKeys.AllQueues}");
    }

    private async Task HandleAsync(BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        var activeChannel = channel!;
        status.Received();
        try
        {
            var outcome = delivery.BasicProperties.Type switch
            {
                AppointmentStatusChangedEvent.TypeName =>
                    await ForwardAsync(ContractJson.TryDeserialize<AppointmentStatusChangedEvent>(delivery.Body.Span), ct),
                QueueServingChangedEvent.TypeName =>
                    await ForwardAsync(ContractJson.TryDeserialize<QueueServingChangedEvent>(delivery.Body.Span), ct),
                _ => Outcome.Invalid
            };

            if (outcome == Outcome.Invalid)
            {
                // Gửi lại bao nhiêu lần cũng hỏng: loại bỏ để queue không kẹt (TH07 tr. 3).
                status.Rejected();
                logger.LogError("Loai bo su kien khong doc duoc ({Type}, {RoutingKey}): {Body}",
                    delivery.BasicProperties.Type, delivery.RoutingKey, ContractJson.Preview(delivery.Body.Span));
                await activeChannel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, ct);
                return;
            }

            await activeChannel.BasicAckAsync(delivery.DeliveryTag, multiple: false, ct);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            // Lỗi bất thường khi đẩy hoặc ACK: trả sự kiện về queue một lần; lần giao lại vẫn lỗi thì bỏ.
            logger.LogWarning("Loi khi chuyen tiep su kien {MessageId}: {Error}",
                delivery.BasicProperties.MessageId, exception.Message);
            try
            {
                await activeChannel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: !delivery.Redelivered, ct);
            }
            catch (Exception nackError)
            {
                // Mất kết nối RabbitMQ: sự kiện chưa ACK tự quay về queue.
                logger.LogWarning("Khong NACK duoc ({Error}); broker se tu giao lai su kien", nackError.Message);
            }
        }
    }

    private async Task<Outcome> ForwardAsync(AppointmentStatusChangedEvent? evt, CancellationToken ct)
    {
        if (evt is null || evt.EventId == Guid.Empty || evt.AppointmentId == Guid.Empty
            || evt.DoctorId <= 0 || string.IsNullOrWhiteSpace(evt.Status)) return Outcome.Invalid;
        if (IsDuplicate(evt.EventId)) return Outcome.Duplicate;

        // Bản tin cho trang bệnh nhân giữ đúng dạng của tuần 3 để app.js không phải đổi cách đọc.
        await hub.Clients.Group(HubGroups.ForAppointment(evt.AppointmentId)).SendAsync(
            HubMethods.AppointmentStatusChanged,
            new AppointmentStatusMessage(evt.AppointmentId, evt.Status, evt.QueueNumber, evt.UpdatedAt), ct);
        // Màn hình gọi lượt của bác sĩ đó cũng cần biết có người mới có số, vừa hủy hoặc vừa khám xong.
        await SendQueueChangedAsync(new QueueChangedMessage(
            evt.DoctorId, evt.VisitDate, evt.EventType, evt.AppointmentId, evt.Status, evt.QueueNumber, null, null), ct);

        Done(evt.EventId, evt.EventType, $"lich {evt.AppointmentId} -> {evt.Status}");
        return Outcome.Forwarded;
    }

    private async Task<Outcome> ForwardAsync(QueueServingChangedEvent? evt, CancellationToken ct)
    {
        if (evt is null || evt.EventId == Guid.Empty || evt.DoctorId <= 0) return Outcome.Invalid;
        if (IsDuplicate(evt.EventId)) return Outcome.Duplicate;

        await SendQueueChangedAsync(new QueueChangedMessage(
            evt.DoctorId, evt.VisitDate, evt.EventType, null, null, null, evt.ServingNumber, evt.QueuedCount), ct);

        Done(evt.EventId, evt.EventType, $"bac si {evt.DoctorId} dang phuc vu so {evt.ServingNumber?.ToString() ?? "-"}");
        return Outcome.Forwarded;
    }

    private Task SendQueueChangedAsync(QueueChangedMessage message, CancellationToken ct) =>
        hub.Clients
            .Groups(HubGroups.ForQueue(message.DoctorId, message.VisitDate), HubGroups.ForAnyDate(message.DoctorId))
            .SendAsync(HubMethods.QueueChanged, message, ct);

    private bool IsDuplicate(Guid eventId)
    {
        if (!recent.Seen(eventId)) return false;
        status.Duplicate();
        logger.LogInformation("Bo qua su kien trung {EventId}", eventId);
        return true;
    }

    private void Done(Guid eventId, string type, string summary)
    {
        recent.Remember(eventId);
        status.Forwarded();
        logger.LogInformation("Day SignalR {Type}: {Summary}", type, summary);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await CloseAsync();
    }

    private async Task CloseAsync()
    {
        try
        {
            // Đóng kết nối là đóng luôn channel; sự kiện chưa ACK quay về queue bền vững.
            if (connection is not null) await connection.DisposeAsync();
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Bo qua loi khi dong ket noi RabbitMQ");
        }
        connection = null;
    }
}

public sealed record AppointmentStatusMessage(Guid AppointmentId, string Status, int? QueueNumber, DateTimeOffset UpdatedAt);

// Một bản tin chung cho màn hình hàng đợi: hoặc một lịch đổi trạng thái, hoặc lượt đang phục vụ đổi.
public sealed record QueueChangedMessage(
    int DoctorId,
    DateOnly VisitDate,
    string Reason,
    Guid? AppointmentId,
    string? Status,
    int? QueueNumber,
    int? ServingNumber,
    int? QueuedCount);
