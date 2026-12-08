using ClinicQueue.NumberingService.Services;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// Chuỗi kết nối không chứa mật khẩu; Npgsql đọc mật khẩu từ biến môi trường PGPASSWORD
// (hoặc tệp pgpass). Xem README, mục "Chuẩn bị PostgreSQL".
var connectionString = builder.Configuration.GetConnectionString("ClinicQueue")
    ?? throw new InvalidOperationException("Thieu cau hinh ConnectionStrings:ClinicQueue.");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));

// GT05 Listing 5.3: đăng ký dịch vụ lõi của gRPC.
builder.Services.AddGrpc();

var app = builder.Build();

// Tuyến do package + service trong numbering.proto quyết định.
app.MapGrpcService<NumberingGrpcService>();

// Kestrel ở cổng này chỉ nói HTTP/2 không mã hóa (h2c), nên trình duyệt mở "/" sẽ không xem được.
// Kiểm tra dịch vụ bằng AppointmentApi hoặc grpcurl, không bằng trình duyệt.
app.MapGet("/", () => "ClinicQueue.NumberingService (gRPC noi bo). Chi AppointmentApi goi dich vu nay.");

app.Run();
