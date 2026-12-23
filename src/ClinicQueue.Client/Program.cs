var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// Client chỉ phục vụ giao diện và hai địa chỉ công khai: REST API và (tuần 7) hub của NotificationService.
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/client-config", () => Results.Ok(new
{
    apiBaseUrl = builder.Configuration["Api:BaseUrl"]
        ?? throw new InvalidOperationException("Thieu cau hinh Api:BaseUrl."),
    notificationHubUrl = builder.Configuration["Notification:HubUrl"]
        ?? throw new InvalidOperationException("Thieu cau hinh Notification:HubUrl.")
}));

app.Run();
