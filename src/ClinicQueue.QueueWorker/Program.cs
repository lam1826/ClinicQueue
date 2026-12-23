using ClinicQueue.Contracts;
using ClinicQueue.QueueWorker;
using Npgsql;

// Tuần 6: QueueWorker là consumer của hai queue bền vững (GT06 §6.3):
//   clinicqueue.numbering.jobs  -> cấp số thứ tự (F04), thay NumberingService gRPC của tuần 5
//   clinicqueue.queue.commands  -> gọi lượt tiếp theo (F05, F06)
// Tuần 7: xử lý xong thì phát sự kiện lên topic exchange clinicqueue.events (F07).
// Không có HTTP endpoint (GT08 tr. 8): quan sát worker qua log và giao diện quản trị RabbitMQ.
var builder = Host.CreateApplicationBuilder(args);

// Mật khẩu PostgreSQL lấy từ biến môi trường PGPASSWORD, như AppointmentApi.
var connectionString = builder.Configuration.GetConnectionString("ClinicQueue")
    ?? throw new InvalidOperationException("Thieu cau hinh ConnectionStrings:ClinicQueue.");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<QueueDatabase>();

builder.Services.Configure<RabbitMqSettings>(builder.Configuration.GetSection(RabbitMqSettings.SectionName));
builder.Services.Configure<WorkerSettings>(builder.Configuration.GetSection(WorkerSettings.SectionName));
builder.Services.AddHostedService<QueueConsumerService>();

var host = builder.Build();
host.Run();
