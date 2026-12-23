using ClinicQueue.Contracts;
using Microsoft.Extensions.Options;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ClinicQueue.QueueWorker;

// GT06 §6.3 (Listing worker tr. 16), TH06 bước 3–4: consumer với manual ACK.
// Thứ tự cho mỗi message: đọc JSON -> xử lý trong giao dịch PostgreSQL -> commit -> ACK.
// ACK sau commit nghĩa là worker chết giữa chừng thì RabbitMQ giao lại message (at-least-once);
// QueueDatabase xử lý idempotent nên giao lại không tạo số thứ hai hay gọi thêm lượt.
public sealed class QueueConsumerService(
    IOptions<RabbitMqSettings> rabbitOptions,
    IOptions<WorkerSettings> workerOptions,
    QueueDatabase database,
    ILogger<QueueConsumerService> logger) : BackgroundService
{
    private readonly RabbitMqSettings rabbit = rabbitOptions.Value;
    private readonly WorkerSettings settings = workerOptions.Value;
    private IConnection? connection;
    private IChannel? channel;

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

    // Khung xử lý chung cho mọi message: giải mã, kiểm tra, xử lý, rồi ACK/NACK đúng một lần.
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
            // Lỗi tạm thời (PostgreSQL tắt...): chờ rồi đưa message về queue để thử lại sau.
            logger.LogWarning("Loi tam thoi khi xu ly {MessageId}: {Error}. Requeue sau {Seconds} giay",
                delivery.BasicProperties.MessageId, exception.Message, settings.TransientRetryDelaySeconds);
            await Task.Delay(TimeSpan.FromSeconds(settings.TransientRetryDelaySeconds), ct);
            await activeChannel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, ct);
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
                break;
            case NumberingResult.AlreadyNumbered:
                logger.LogInformation("Lich {AppointmentId} da co so {Number} ({Status}); bo qua job lap",
                    outcome.AppointmentId, outcome.QueueNumber, outcome.Status);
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
        if (outcome.Result == CallNextResult.Duplicate)
        {
            logger.LogInformation("Lenh goi luot {CommandId} da xu ly truoc do; bo qua", command.CommandId);
            return;
        }
        if (outcome.Result == CallNextResult.Stale)
        {
            logger.LogInformation("Lenh goi luot {CommandId} da cu: nguoi bam thay luot {Expected}, hien la {Serving}; bo qua",
                command.CommandId, command.ExpectedServing?.ToString() ?? "-", outcome.ServingNumber?.ToString() ?? "-");
            return;
        }

        logger.LogInformation(
            "Goi luot bac si {DoctorId} ngay {VisitDate}: xong so {Completed}, goi so {Called}, con {Remaining} nguoi cho",
            outcome.DoctorId, outcome.VisitDate,
            outcome.Completed?.QueueNumber.ToString() ?? "-",
            outcome.Called?.QueueNumber.ToString() ?? "-",
            outcome.RemainingQueued);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // GT08 tr. 12: dừng êm. Đóng channel trước: message chưa ACK được trả về queue.
        await base.StopAsync(cancellationToken);
        try
        {
            if (channel is not null) await channel.CloseAsync(cancellationToken);
            if (connection is not null) await connection.CloseAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Bo qua loi khi dong ket noi RabbitMQ");
        }
        logger.LogInformation("QueueWorker da dung");
    }
}
