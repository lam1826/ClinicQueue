using System.Text.RegularExpressions;

// GT04 §4.3: bộ thực thi GraphQL tối giản cho màn hình tổng quan hàng đợi.
// Chỉ hỗ trợ một dạng truy vấn phẳng: query { doctors { <danh sách trường> } }.
// Đây là phiên bản học tập để thấy cơ chế "máy khách chọn trường"; hệ thống thật nên dùng
// thư viện như Hot Chocolate hoặc GraphQL.NET (có parser chuẩn, kiểm tra kiểu, giới hạn độ sâu).
//
// Lược đồ tương ứng (SDL), xem thêm docs/weekly/week-04.md:
//   type DoctorQueue {
//     id: ID!            name: String!       specialty: String!
//     openSlotCount: Int!  remainingSeats: Int!
//     pendingCount: Int!   queuedCount: Int!   lastQueueNumber: Int
//   }
//   type Query { doctors: [DoctorQueue!]! }
sealed class SimpleGraphqlExecutor(
    IReadOnlyList<DoctorDto> doctors,
    List<SlotDto> slots,
    List<AppointmentDto> appointments,
    object bookingLock)
{
    // Đóng vai trò một phần nhỏ của lược đồ: máy khách chỉ được hỏi các trường này.
    public static readonly string[] SupportedDoctorFields =
    [
        "id",
        "name",
        "specialty",
        "openSlotCount",
        "remainingSeats",
        "pendingCount",
        "queuedCount",
        "lastQueueNumber"
    ];

    public GraphqlResponse Execute(string? query)
    {
        // Bước 1: truy vấn phải có và đúng dạng mà bộ thực thi này hỗ trợ.
        if (string.IsNullOrWhiteSpace(query))
        {
            return GraphqlResponse.FromError("Truy van GraphQL khong duoc rong.");
        }

        var requestedFields = ParseDoctorFields(query);
        if (requestedFields.Count == 0)
        {
            return GraphqlResponse.FromError(
                "Truy van can co dang: query { doctors { id name pendingCount } }.");
        }

        // Bước 2: so với danh sách trường được phép (so khớp phân biệt hoa thường như GraphQL).
        var unsupportedFields = requestedFields
            .Except(SupportedDoctorFields, StringComparer.Ordinal)
            .ToArray();

        if (unsupportedFields.Length > 0)
        {
            return GraphqlResponse.FromError(
                $"Truong khong ho tro: {string.Join(", ", unsupportedFields)}. " +
                $"Cac truong ho tro: {string.Join(", ", SupportedDoctorFields)}.");
        }

        // Bước 3: tạo kết quả chỉ với các trường được yêu cầu.
        // Đọc trong cùng khóa với đặt lịch và cấp số để các con số nhất quán với nhau.
        lock (bookingLock)
        {
            var result = doctors
                .Select(doctor => ShapeDoctor(doctor, requestedFields))
                .ToArray();

            return GraphqlResponse.FromData(new Dictionary<string, object?>
            {
                ["doctors"] = result
            });
        }
    }

    // Lấy danh sách tên trường trong khối doctors { ... }. Regex chỉ đủ cho truy vấn phẳng:
    // chưa hỗ trợ alias, fragment, truy vấn lồng, argument hay variable (TH04 bước 6, 13).
    private static IReadOnlyList<string> ParseDoctorFields(string query)
    {
        var normalized = Regex.Replace(query, @"\s+", " ");
        var match = Regex.Match(
            normalized,
            @"\bdoctors\s*\{\s*(?<fields>[A-Za-z\s]+?)\s*\}",
            RegexOptions.IgnoreCase);

        if (!match.Success)
        {
            return [];
        }

        return match.Groups["fields"].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    // Mỗi nhánh switch là "bộ phân giải" của một trường. Trường tính toán chỉ chạy khi được hỏi:
    // truy vấn chỉ cần id, name thì không phải đếm lịch hẹn.
    private Dictionary<string, object?> ShapeDoctor(DoctorDto doctor, IReadOnlyList<string> requestedFields)
    {
        var shaped = new Dictionary<string, object?>();

        foreach (var field in requestedFields)
        {
            shaped[field] = field switch
            {
                "id" => doctor.Id,
                "name" => doctor.Name,
                "specialty" => doctor.Specialty,
                "openSlotCount" => slots.Count(s => s.DoctorId == doctor.Id && s.RemainingSeats > 0),
                "remainingSeats" => slots.Where(s => s.DoctorId == doctor.Id).Sum(s => s.RemainingSeats),
                "pendingCount" => appointments.Count(a =>
                    a.DoctorId == doctor.Id && a.Status == AppointmentStatuses.PendingNumber),
                "queuedCount" => appointments.Count(a =>
                    a.DoctorId == doctor.Id && a.Status == AppointmentStatuses.Queued),
                "lastQueueNumber" => appointments
                    .Where(a => a.DoctorId == doctor.Id)
                    .Max(a => a.QueueNumber),
                _ => null
            };
        }

        return shaped;
    }
}

// Yêu cầu GraphQL: thân JSON có trường query (GT04 §4.2.4).
record GraphqlRequest(string? Query);

// Phản hồi GraphQL: data khi thành công, errors khi thất bại (GT04 §4.2.4).
sealed record GraphqlResponse(
    Dictionary<string, object?>? Data,
    string[]? Errors)
{
    public bool HasErrors => Errors is { Length: > 0 };

    public static GraphqlResponse FromData(Dictionary<string, object?> data) => new(data, null);

    public static GraphqlResponse FromError(string message) => new(null, [message]);
}
