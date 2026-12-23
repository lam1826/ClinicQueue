using System.Text;
using System.Text.Json;

namespace ClinicQueue.Contracts;

// Mọi bên dùng cùng một cách tuần tự hóa: JSON camelCase, mã hóa UTF-8 (GT06 tr. 7).
public static class ContractJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public const string ContentType = "application/json";

    public static byte[] Serialize<T>(T message) =>
        JsonSerializer.SerializeToUtf8Bytes(message, Options);

    // Trả null khi thân message không phải JSON hợp lệ hoặc thiếu dữ liệu;
    // consumer sẽ NACK không requeue thay vì để message lỗi quay vòng mãi (TH06 tr. 3).
    public static T? TryDeserialize<T>(ReadOnlySpan<byte> body) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Preview(ReadOnlySpan<byte> body, int max = 120)
    {
        var text = Encoding.UTF8.GetString(body);
        return text.Length <= max ? text : text[..max] + "...";
    }
}
