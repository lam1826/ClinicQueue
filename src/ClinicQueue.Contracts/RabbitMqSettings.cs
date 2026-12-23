namespace ClinicQueue.Contracts;

// Cấu hình kết nối broker, đọc từ mục "RabbitMq" của appsettings hoặc biến môi trường
// RabbitMq__HostName, RabbitMq__Password... (GT06 tr. 10–11: cấu hình qua env, không ghi cứng).
public sealed class RabbitMqSettings
{
    public const string SectionName = "RabbitMq";

    public string HostName { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string UserName { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";
}
