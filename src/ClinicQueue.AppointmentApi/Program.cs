using ClinicQueue.Contracts;
using Microsoft.AspNetCore.SignalR;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// Cho phép Web client (origin khác cổng) gọi REST và kết nối SignalR.
// Tuần 3: trình duyệt gửi bước negotiate kèm cookie (withCredentials mặc định true)
// và hai header riêng của SignalR, nên CORS phải cho phép credentials và các header này.
// DELETE dùng cho kiểu truyền Long Polling khi dọn kết nối (tài liệu SignalR security).
var webOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? throw new InvalidOperationException("Thieu cau hinh Cors:AllowedOrigins.");
builder.Services.AddCors(options =>
{
    options.AddPolicy("WebClient", policy => policy
        .WithOrigins(webOrigins)
        .WithMethods("GET", "POST", "DELETE")
        .WithHeaders("Content-Type", "X-Requested-With", "X-SignalR-User-Agent")
        .WithExposedHeaders("Location")
        .AllowCredentials());
});

// GT03 §3.2.1 bước 1: đăng ký dịch vụ SignalR vào container DI.
builder.Services.AddSignalR();

// Tuần 5: dữ liệu chuyển từ RAM sang PostgreSQL. Chuỗi kết nối không chứa mật khẩu;
// Npgsql đọc mật khẩu từ biến môi trường PGPASSWORD (hoặc tệp pgpass), không ghi vào Git.
var connectionString = builder.Configuration.GetConnectionString("ClinicQueue")
    ?? throw new InvalidOperationException("Thieu cau hinh ConnectionStrings:ClinicQueue.");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<ClinicStore>();

// Tuần 6 (GT06 §6.3): thay lời gọi gRPC đồng bộ tới NumberingService bằng job RabbitMQ.
// API chỉ tiếp nhận và gửi lệnh; QueueWorker cấp số và gọi lượt. Cấu hình ở mục "RabbitMq".
builder.Services.Configure<RabbitMqSettings>(builder.Configuration.GetSection(RabbitMqSettings.SectionName));
builder.Services.AddSingleton<RabbitMqPublisher>();
builder.Services.AddHostedService<NumberingOutboxRelay>();
var publishTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("RabbitMq:PublishTimeoutSeconds", 3.0));

builder.Services.AddSingleton<SimpleGraphqlExecutor>();

var app = builder.Build();
app.UseRouting();
app.UseCors("WebClient");

app.MapGet("/", () => Results.Ok(new
{
    service = "ClinicQueue.AppointmentApi",
    status = "running",
    graphqlEndpoint = "/graphql",
    numberingQueue = QueueNames.NumberingJobs,
    commandQueue = QueueNames.QueueCommands
}));

// keyword là query tùy chọn; thiếu/rỗng vẫn trả toàn bộ danh sách.
app.MapGet("/doctors", async (string? keyword, ClinicStore store, CancellationToken ct) =>
{
    var term = keyword?.Trim();
    return Results.Ok(await store.GetDoctorsAsync(string.IsNullOrEmpty(term) ? null : term, ct));
});

app.MapGet("/doctors/{id:int}", async (int id, ClinicStore store, CancellationToken ct) =>
{
    var doctor = await store.GetDoctorAsync(id, ct);
    return doctor is null
        ? Results.NotFound(new ApiError("DOCTOR_NOT_FOUND", "Khong tim thay bac si."))
        : Results.Ok(doctor);
});

app.MapGet("/doctors/{id:int}/slots", async (int id, ClinicStore store, CancellationToken ct) =>
{
    if (await store.GetDoctorAsync(id, ct) is null)
    {
        return Results.NotFound(new ApiError("DOCTOR_NOT_FOUND", "Khong tim thay bac si."));
    }

    return Results.Ok(await store.GetOpenSlotsAsync(id, ct));
});

// Tuần 6 (GT06 §6.3, tr. 13): API tiếp nhận rồi trả 202 Accepted ngay, không chờ cấp số.
// Bước 1 (một giao dịch): giữ chỗ (P01), lưu lịch PendingNumber và ghi job vào outbox.
// Bước 2: gửi job vào queue bền vững clinicqueue.numbering.jobs. Gửi lỗi (RabbitMQ tắt) vẫn trả 202
// vì job đã nằm trong outbox; NumberingOutboxRelay sẽ gửi lại khi broker sống lại.
app.MapPost("/appointments", async (
    CreateAppointmentRequest request,
    ClinicStore store,
    RabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken requestAborted) =>
{
    if (string.IsNullOrWhiteSpace(request.PatientName)
        || request.DoctorId <= 0
        || request.SlotId <= 0)
    {
        return Results.BadRequest(new ApiError(
            "INVALID_APPOINTMENT",
            "Ten benh nhan va cac ma bac si, khung gio phai hop le."));
    }

    if (await store.GetDoctorAsync(request.DoctorId, requestAborted) is null)
    {
        return Results.NotFound(new ApiError("DOCTOR_NOT_FOUND", "Khong tim thay bac si."));
    }

    var booking = await store.CreateAppointmentAsync(
        request.PatientName.Trim(), request.DoctorId, request.SlotId, requestAborted);
    if (booking.Error is not null)
    {
        return Results.Json(booking.Error, statusCode: booking.StatusCode);
    }

    var (appointment, jobId) = booking.Value!;
    var location = $"/appointments/{appointment.Id}";

    try
    {
        // Không dùng requestAborted: lịch đã lưu, trình duyệt bỏ đi thì vẫn nên gửi job.
        using var timeout = new CancellationTokenSource(publishTimeout);
        var job = new AssignNumberJob(jobId, appointment.Id, DateTimeOffset.UtcNow);
        await publisher.PublishAsync(QueueNames.NumberingJobs, MessageTypes.AssignNumber, jobId, job, timeout.Token);
        await store.MarkNumberingPublishedAsync(appointment.Id, CancellationToken.None);
    }
    catch (Exception exception)
    {
        logger.LogWarning(
            "Chua gui duoc job cap so cho lich {AppointmentId} ({Error}); job nam trong outbox, se gui lai",
            appointment.Id, exception.Message);
        await store.MarkNumberingPublishFailedAsync(appointment.Id, exception.Message, CancellationToken.None);
    }

    // 202: yêu cầu đã được nhận, kết quả (số thứ tự) có sau. Location là nơi đọc trạng thái (GT06 tr. 13).
    return Results.Accepted(location, appointment);
});

app.MapGet("/appointments/{id:guid}", async (Guid id, ClinicStore store, CancellationToken ct) =>
{
    var appointment = await store.GetAppointmentAsync(id, ct);
    return appointment is null
        ? Results.NotFound(new ApiError("APPOINTMENT_NOT_FOUND", "Khong tim thay lich hen."))
        : Results.Ok(appointment);
});

// Tuần 5: hủy lịch theo P03. Trả 200 kèm lịch đã hủy để client hiển thị ngay trạng thái mới.
app.MapDelete("/appointments/{id:guid}", async (
    Guid id, ClinicStore store, IHubContext<AppointmentHub> hubContext, CancellationToken ct) =>
{
    var result = await store.CancelAppointmentAsync(id, ct);
    if (result.Error is not null)
    {
        return Results.Json(result.Error, statusCode: result.StatusCode);
    }

    await NotifyStatusChangedAsync(result.Value!, hubContext);
    return Results.Ok(result.Value);
});

// Tuần 5: hàng đợi hiện tại của một bác sĩ (T09 §3). date dạng yyyy-MM-dd, tùy chọn.
app.MapGet("/queues/{doctorId:int}", async (int doctorId, string? date, ClinicStore store, CancellationToken ct) =>
{
    var doctor = await store.GetDoctorAsync(doctorId, ct);
    if (doctor is null)
    {
        return Results.NotFound(new ApiError("DOCTOR_NOT_FOUND", "Khong tim thay bac si."));
    }

    DateOnly visitDate;
    if (string.IsNullOrWhiteSpace(date))
    {
        visitDate = await store.GetDefaultQueueDateAsync(doctorId, ct);
    }
    else if (!DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", out visitDate))
    {
        return Results.BadRequest(new ApiError("INVALID_DATE", "Tham so date phai co dang yyyy-MM-dd."));
    }

    return Results.Ok(await store.GetQueueAsync(doctor, visitDate, ct));
});

// Tuần 6, F06: nhân viên/bác sĩ gọi lượt tiếp theo. API không tự đổi lượt mà gửi lệnh vào queue;
// QueueWorker là nơi duy nhất đổi InService/Completed và lượt đang phục vụ. Trả 202 kèm địa chỉ đọc hàng đợi.
// Lệnh là thao tác của người dùng nên không đưa vào outbox: gửi lỗi thì trả 503 để người dùng bấm lại.
// expectedServing (tùy chọn): lượt người bấm đang thấy, là một số hoặc "none"; worker bỏ lệnh nếu lượt đã đổi.
app.MapPost("/queues/{doctorId:int}/call-next", async (
    int doctorId, string? date, string? expectedServing, ClinicStore store, RabbitMqPublisher publisher, ILogger<Program> logger, CancellationToken ct) =>
{
    if (await store.GetDoctorAsync(doctorId, ct) is null)
    {
        return Results.NotFound(new ApiError("DOCTOR_NOT_FOUND", "Khong tim thay bac si."));
    }

    DateOnly visitDate;
    if (string.IsNullOrWhiteSpace(date))
    {
        visitDate = await store.GetDefaultQueueDateAsync(doctorId, ct);
    }
    else if (!DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", out visitDate))
    {
        return Results.BadRequest(new ApiError("INVALID_DATE", "Tham so date phai co dang yyyy-MM-dd."));
    }

    var checkServing = !string.IsNullOrWhiteSpace(expectedServing);
    int? expected = null;
    if (checkServing && expectedServing != "none")
    {
        if (!int.TryParse(expectedServing, out var number) || number <= 0)
        {
            return Results.BadRequest(new ApiError("INVALID_EXPECTED_SERVING", "Tham so expectedServing phai la so duong hoac none."));
        }
        expected = number;
    }

    var command = new CallNextCommand(Guid.NewGuid(), doctorId, visitDate, DateTimeOffset.UtcNow, checkServing, expected);
    try
    {
        using var timeout = new CancellationTokenSource(publishTimeout);
        await publisher.PublishAsync(QueueNames.QueueCommands, MessageTypes.CallNext, command.CommandId, command, timeout.Token);
    }
    catch (Exception exception)
    {
        logger.LogWarning("Khong gui duoc lenh goi luot bac si {DoctorId}: {Error}", doctorId, exception.Message);
        return Results.Json(
            new ApiError("QUEUE_BROKER_UNAVAILABLE", "Chua gui duoc lenh goi luot (RabbitMQ khong san sang). Hay thu lai."),
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var queueUrl = $"/queues/{doctorId}?date={visitDate:yyyy-MM-dd}";
    return Results.Accepted(queueUrl, new CallNextAccepted(command.CommandId, doctorId, visitDate, queueUrl));
});

// GT04 §4.3.1: một điểm cuối GraphQL duy nhất cho màn hình tổng quan hàng đợi.
// REST vẫn dùng cho đặt lịch và tra cứu; GraphQL chỉ đọc, chưa có mutation.
// Truy vấn sai trả 400 kèm errors (lựa chọn của ví dụ học tập, TH04 bước 9).
app.MapPost("/graphql", async (GraphqlRequest request, SimpleGraphqlExecutor executor, CancellationToken ct) =>
{
    var response = await executor.ExecuteAsync(request.Query, ct);
    return response.HasErrors
        ? Results.BadRequest(response)
        : Results.Ok(response);
});

// GT03 §3.2.1 bước 2: ánh xạ hub vào một tuyến. Đặt sau UseCors để hub dùng chính sách WebClient.
app.MapHub<AppointmentHub>("/hubs/appointments");

app.Run();

// Cầu nối giữa dữ liệu và kênh thời gian thực (vai trò của UpdateStatusAsync trong GT03 §3.3.1):
// chỉ gửi tới nhóm của đúng lịch hẹn, không gửi Clients.All.
static Task NotifyStatusChangedAsync(AppointmentDto appointment, IHubContext<AppointmentHub> hubContext)
{
    var message = new AppointmentStatusMessage(
        appointment.Id,
        appointment.Status,
        appointment.QueueNumber,
        appointment.UpdatedAt);

    return hubContext.Clients
        .Group(AppointmentGroups.ForAppointment(appointment.Id))
        .SendAsync(AppointmentEvents.StatusChanged, message);
}

// Hub chỉ quản lý việc client đăng ký theo dõi; nghiệp vụ đặt lịch nằm ở REST (GT03 §3.3.1).
sealed class AppointmentHub(ILogger<AppointmentHub> logger) : Hub
{
    // Tham số Guid: mã sai định dạng bị từ chối ngay, mã hợp lệ luôn được chuẩn hóa
    // nên tên nhóm khớp với tên nhóm phía gửi.
    public async Task WatchAppointment(Guid appointmentId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, AppointmentGroups.ForAppointment(appointmentId));
        logger.LogInformation(
            "Ket noi {ConnectionId} theo doi lich {AppointmentId}",
            Context.ConnectionId[..8], appointmentId);
    }

    // GT03 §3.2.5: vòng đời kết nối phía máy chủ; ở đây chỉ ghi nhật ký.
    public override Task OnConnectedAsync()
    {
        logger.LogInformation("Ket noi SignalR moi {ConnectionId}", Context.ConnectionId[..8]);
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        logger.LogInformation(
            "Ngat ket noi SignalR {ConnectionId} (loi: {Error})",
            Context.ConnectionId[..8], exception?.Message ?? "khong");
        return base.OnDisconnectedAsync(exception);
    }
}

// Tạo tên nhóm ở một chỗ để phía tham gia nhóm và phía gửi không bao giờ lệch nhau.
static class AppointmentGroups
{
    public static string ForAppointment(Guid appointmentId) => $"appointment:{appointmentId}";
}

// Tên sự kiện phải khớp chính xác với tên client đăng ký bằng connection.on(...) (GT03 §3.2.2).
static class AppointmentEvents
{
    public const string StatusChanged = "AppointmentStatusChanged";
}

static class AppointmentStatuses
{
    public const string PendingNumber = "PendingNumber";
    public const string Queued = "Queued";
    public const string InService = "InService";
    public const string Completed = "Completed";
    public const string Cancelled = "Cancelled";
}

//DTO
record DoctorDto(int Id, string Name, string Specialty);
record SlotDto(int Id, int DoctorId, DateTimeOffset StartTime, DateTimeOffset EndTime, int RemainingSeats);
record ApiError(string Code, string Message);
record CreateAppointmentRequest(string? PatientName, int DoctorId, int SlotId);
record AppointmentDto(
    Guid Id,
    string PatientName,
    int DoctorId,
    int SlotId,
    DateOnly VisitDate,
    string Status,
    int? QueueNumber,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

// Bản tin SignalR chỉ chứa dữ liệu tối thiểu để client cập nhật giao diện.
record AppointmentStatusMessage(
    Guid AppointmentId,
    string Status,
    int? QueueNumber,
    DateTimeOffset UpdatedAt);

// 202 của POST /queues/{doctorId}/call-next: lệnh đã vào queue, chưa chắc đã xử lý xong.
record CallNextAccepted(Guid CommandId, int DoctorId, DateOnly VisitDate, string QueueUrl);

// GET /queues/{doctorId}: hàng đợi của một bác sĩ trong một ngày khám.
record QueueDto(
    int DoctorId,
    string DoctorName,
    DateOnly VisitDate,
    int? ServingNumber,   // lượt đang khám (F06, QueueWorker cập nhật); null khi chưa gọi ai
    int LastIssuedNumber, // số lớn nhất đã cấp trong ngày (kể cả số của lịch đã hủy)
    int QueuedCount,
    int PendingCount,
    IReadOnlyList<QueueEntryDto> Entries);

record QueueEntryDto(Guid AppointmentId, int? QueueNumber, string Status, int SlotId);

// Một dòng của màn hình tổng quan GraphQL, tính sẵn bằng SQL.
record DoctorQueueSummary(
    int Id,
    string Name,
    string Specialty,
    int OpenSlotCount,
    int RemainingSeats,
    int PendingCount,
    int QueuedCount,
    int? LastQueueNumber);
