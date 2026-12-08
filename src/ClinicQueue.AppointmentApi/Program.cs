using ClinicQueue.Numbering.Grpc;
using Grpc.Core;
using Grpc.Net.Client;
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

// Tuần 5 (GT05 §5.3.2): kênh gRPC nội bộ tới NumberingService. Địa chỉ lấy từ cấu hình
// thay vì ghi cứng như Listing 5.7. Kênh tạo một lần, dùng lại cho mọi yêu cầu (GT05 §5.2.4).
var numberingAddress = builder.Configuration["Numbering:GrpcAddress"]
    ?? throw new InvalidOperationException("Thieu cau hinh Numbering:GrpcAddress.");
var numberingDeadline = TimeSpan.FromSeconds(
    builder.Configuration.GetValue("Numbering:DeadlineSeconds", 3.0));
builder.Services.AddSingleton(_ => GrpcChannel.ForAddress(numberingAddress));
builder.Services.AddSingleton(provider =>
    new QueueNumbering.QueueNumberingClient(provider.GetRequiredService<GrpcChannel>()));

builder.Services.AddSingleton<SimpleGraphqlExecutor>();

var app = builder.Build();
app.UseRouting();
app.UseCors("WebClient");

app.MapGet("/", () => Results.Ok(new
{
    service = "ClinicQueue.AppointmentApi",
    status = "running",
    graphqlEndpoint = "/graphql",
    numberingService = numberingAddress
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

// REST ở biên, gRPC ở trong (GT05 §5.3): trình duyệt gửi JSON tới đây; API lưu lịch vào PostgreSQL
// rồi gọi NumberingService qua gRPC để cấp số, chờ kết quả (đồng bộ) và trả về cho trình duyệt.
app.MapPost("/appointments", async (
    CreateAppointmentRequest request,
    ClinicStore store,
    QueueNumbering.QueueNumberingClient numberingClient,
    IHubContext<AppointmentHub> hubContext,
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

    // Bước 1: lưu lịch PendingNumber và giữ chỗ trong một giao dịch (P01).
    var booking = await store.CreateAppointmentAsync(
        request.PatientName.Trim(), request.DoctorId, request.SlotId, requestAborted);
    if (booking.Error is not null)
    {
        return Results.Json(booking.Error, statusCode: booking.StatusCode);
    }

    var appointment = booking.Value!;
    var location = $"/appointments/{appointment.Id}";

    // Bước 2: gọi gRPC nội bộ. Có deadline (GT05 §5.2.5) và truyền token của yêu cầu HTTP:
    // trình duyệt bỏ đi thì lời gọi gRPC cũng dừng.
    try
    {
        var reply = await numberingClient.AssignNumberAsync(
            new AssignNumberRequest { AppointmentId = appointment.Id.ToString() },
            deadline: DateTime.UtcNow.Add(numberingDeadline),
            cancellationToken: requestAborted);

        appointment = appointment with
        {
            Status = reply.Status,
            QueueNumber = reply.QueueNumber,
            UpdatedAt = reply.UpdatedAt.ToDateTimeOffset().ToOffset(TimeSpan.FromHours(7))
        };
    }
    catch (RpcException exception)
    {
        // Lịch đã được lưu (bước 1 đã commit) nhưng chưa có số. Không xóa lịch để che lỗi:
        // trả 503 kèm lịch PendingNumber để người dùng giữ mã và đọc lại sau.
        // Đây chính là điểm yếu của gọi đồng bộ mà tuần 6 (RabbitMQ) sẽ xử lý.
        logger.LogWarning(
            "Goi NumberingService that bai cho lich {AppointmentId}: {StatusCode} {Detail}",
            appointment.Id, exception.StatusCode, exception.Status.Detail);

        return Results.Json(
            new NumberingFailedError(
                "NUMBERING_UNAVAILABLE",
                $"Da luu lich hen nhung chua cap duoc so thu tu (gRPC {exception.StatusCode}). " +
                "Lich van giu cho o trang thai PendingNumber; hay giu ma lich va doc lai sau.",
                exception.StatusCode.ToString(),
                location,
                appointment),
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    // Bước 3: SignalR vẫn đẩy thay đổi tới nhóm của lịch (các tab khác đang theo dõi lịch này).
    await NotifyStatusChangedAsync(appointment, hubContext);

    return Results.Created(location, appointment);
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

// 503 khi gọi NumberingService thất bại: vẫn có code/message như ApiError để client cũ đọc được,
// kèm mã lỗi gRPC, địa chỉ đọc lại và lịch hẹn đã lưu ở trạng thái PendingNumber.
record NumberingFailedError(
    string Code,
    string Message,
    string GrpcStatus,
    string Location,
    AppointmentDto Appointment);

// GET /queues/{doctorId}: hàng đợi của một bác sĩ trong một ngày khám.
record QueueDto(
    int DoctorId,
    string DoctorName,
    DateOnly VisitDate,
    int? ServingNumber,   // lượt đang khám; null cho tới khi có chức năng gọi lượt (F06)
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
