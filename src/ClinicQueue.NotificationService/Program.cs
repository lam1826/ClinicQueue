using ClinicQueue.Contracts;
using ClinicQueue.NotificationService;

// Tuần 7 (GT07 §7.3): NotificationService là tiến trình riêng, nghe sự kiện từ RabbitMQ
// và chuyển tiếp tới trình duyệt qua SignalR. Hub /hubs/appointments của AppointmentApi (tuần 3–6)
// được chuyển sang đây thành /hubs/queue. Dịch vụ này không đọc hay ghi PostgreSQL.
var builder = WebApplication.CreateBuilder(args);

// Tuần 3: trình duyệt gửi bước negotiate kèm cookie (withCredentials mặc định true) và hai header riêng
// của SignalR, nên CORS phải cho phép credentials và các header này.
// DELETE dùng cho kiểu truyền Long Polling khi dọn kết nối (tài liệu SignalR security).
var webOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? throw new InvalidOperationException("Thieu cau hinh Cors:AllowedOrigins.");
builder.Services.AddCors(options => options.AddPolicy("WebClient", policy => policy
    .WithOrigins(webOrigins)
    .WithMethods("GET", "POST", "DELETE")
    .WithHeaders("Content-Type", "X-Requested-With", "X-SignalR-User-Agent")
    .AllowCredentials()));

builder.Services.AddSignalR();
builder.Services.Configure<RabbitMqSettings>(builder.Configuration.GetSection(RabbitMqSettings.SectionName));
builder.Services.AddSingleton<RecentEventIds>();
builder.Services.AddSingleton<SubscriberStatus>();
builder.Services.AddHostedService<QueueEventSubscriber>();

var app = builder.Build();
app.UseRouting();
app.UseCors("WebClient");

app.MapGet("/", (SubscriberStatus status) => Results.Ok(new
{
    service = "ClinicQueue.NotificationService",
    hub = "/hubs/queue",
    exchange = EventExchanges.Events,
    queue = NotificationQueues.Events,
    subscriber = status.Snapshot()
}));

app.MapHub<QueueHub>("/hubs/queue");

app.Run();
