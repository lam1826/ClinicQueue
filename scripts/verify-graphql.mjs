// Kiểm thử tích hợp tuần 4 (GraphQL): node scripts/verify-graphql.mjs [apiBase] [webOrigin]
// Cần API vừa khởi động (dữ liệu RAM sạch) với độ trễ cấp số mặc định 2 giây. Không cần package ngoài.
const [apiBase = "http://localhost:15100", webOrigin = "http://localhost:15200"] = process.argv.slice(2);

const results = [];
const check = (id, name, expected, actual, pass) => results.push({ id, name, expected, actual, pass: Boolean(pass) });
const sleep = ms => new Promise(r => setTimeout(r, ms));

async function graphql(query, rawBody) {
    const res = await fetch(`${apiBase}/graphql`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: rawBody ?? JSON.stringify({ query })
    });
    const text = await res.text();
    let body = null;
    try { body = text ? JSON.parse(text) : null; } catch { body = text; }
    return { status: res.status, body, bytes: Buffer.byteLength(text) };
}

const keysOf = res => res.body?.data?.doctors?.map(d => Object.keys(d).join(",")) ?? [];
const doctor = (res, id) => res.body?.data?.doctors?.find(d => d.id === id);

// G1 GET / công bố địa chỉ GraphQL
{
    const res = await fetch(`${apiBase}/`);
    const data = await res.json();
    check("G1", "GET / có graphqlEndpoint", "200; /graphql", `${res.status}; ${data.graphqlEndpoint}`,
        res.status === 200 && data.graphqlEndpoint === "/graphql");
}

// G2 truy vấn gọn
const compact = await graphql("query { doctors { id name } }");
check("G2", "Truy vấn gọn chỉ trả id, name", "200; 4 bác sĩ; mỗi bác sĩ đúng 2 khóa id,name",
    `${compact.status}; ${compact.body?.data?.doctors?.length} bác sĩ; ${[...new Set(keysOf(compact))].join(" | ")}; ${compact.bytes} byte`,
    compact.status === 200 && compact.body.data.doctors.length === 4 && keysOf(compact).every(k => k === "id,name"));

// G3 truy vấn đầy đủ, nhiều dòng như client gửi
const fullQuery = `query {
  doctors {
    id
    name
    specialty
    openSlotCount
    remainingSeats
    pendingCount
    queuedCount
    lastQueueNumber
  }
}`;
const full0 = await graphql(fullQuery);
const d1 = doctor(full0, 1);
check("G3", "Truy vấn đầy đủ 8 trường, số liệu ban đầu bác sĩ 1", "200; 8 khóa; openSlotCount 1, remainingSeats 3, pending 0, queued 0, lastQueueNumber null",
    `${full0.status}; ${Object.keys(d1 ?? {}).length} khóa; ${JSON.stringify(d1)}; ${full0.bytes} byte`,
    full0.status === 200 && Object.keys(d1).length === 8 && d1.openSlotCount === 1 && d1.remainingSeats === 3
    && d1.pendingCount === 0 && d1.queuedCount === 0 && d1.lastQueueNumber === null);
check("G4", "Cùng endpoint, truy vấn gọn nhỏ hơn truy vấn đầy đủ", "byte gọn < byte đầy đủ",
    `${compact.bytes} < ${full0.bytes}`, compact.bytes < full0.bytes);

// G5 số liệu đổi theo đặt lịch và cấp số
const post = await fetch(`${apiBase}/appointments`, {
    method: "POST", headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ patientName: "Benh nhan GraphQL", doctorId: 1, slotId: 1 })
});
const afterPost = doctor(await graphql("query { doctors { id remainingSeats pendingCount queuedCount lastQueueNumber } }"), 1);
check("G5", "Ngay sau POST: chỗ giảm, 1 lịch chờ cấp số", "remainingSeats 2, pending 1, queued 0",
    `POST ${post.status}; ${JSON.stringify(afterPost)}`,
    post.status === 201 && afterPost.remainingSeats === 2 && afterPost.pendingCount === 1 && afterPost.queuedCount === 0);
await sleep(3000);
const afterNumber = doctor(await graphql("query { doctors { id pendingCount queuedCount lastQueueNumber } }"), 1);
check("G6", "Sau cấp số mô phỏng: chuyển sang đã có số", "pending 0, queued 1, lastQueueNumber 1",
    JSON.stringify(afterNumber), afterNumber.pendingCount === 0 && afterNumber.queuedCount === 1 && afterNumber.lastQueueNumber === 1);

// G7..G11 nhánh lỗi
const invalid = await graphql("query { doctors { id price } }");
check("G7", "Trường không hỗ trợ (price)", "400; data null; errors nêu price",
    `${invalid.status}; data=${invalid.body?.data}; ${invalid.body?.errors?.[0]}`,
    invalid.status === 400 && invalid.body.data === null && /price/.test(invalid.body.errors[0]));
const empty = await graphql("   ");
check("G8", "Truy vấn rỗng", "400; không được rỗng", `${empty.status}; ${empty.body?.errors?.[0]}`,
    empty.status === 400 && /rong/.test(empty.body.errors[0]));
const wrongRoot = await graphql("query { books { id title } }");
check("G9", "Không có khối doctors", "400; hướng dẫn dạng truy vấn", `${wrongRoot.status}; ${wrongRoot.body?.errors?.[0]}`,
    wrongRoot.status === 400 && /doctors/.test(wrongRoot.body.errors[0]));
const upper = await graphql("query { doctors { id Name } }");
check("G10", "Viết hoa tên trường (Name) bị từ chối vì GraphQL phân biệt hoa thường", "400; Truong khong ho tro: Name",
    `${upper.status}; ${upper.body?.errors?.[0]?.slice(0, 40)}`, upper.status === 400 && /Name/.test(upper.body.errors[0]));
const dup = await graphql("{ DOCTORS { id id name } }");
check("G11", "Trùng trường bị gộp; từ khóa gốc không phân biệt hoa thường; không cần chữ query", "200; khóa id,name",
    `${dup.status}; ${[...new Set(keysOf(dup))].join(" | ")}`, dup.status === 200 && keysOf(dup).every(k => k === "id,name"));
const badJson = await graphql(null, "{ khong phai json");
check("G12", "Thân yêu cầu không phải JSON", "400 (ASP.NET Core từ chối trước khi vào bộ thực thi)", `${badJson.status}`, badJson.status === 400);

// G13 CORS cho trang tổng quan
{
    const res = await fetch(`${apiBase}/graphql`, {
        method: "OPTIONS",
        headers: { Origin: webOrigin, "Access-Control-Request-Method": "POST", "Access-Control-Request-Headers": "content-type" }
    });
    check("G13", "Preflight POST /graphql từ Web origin", "204; origin khớp",
        `${res.status}; ${res.headers.get("access-control-allow-origin")}`,
        res.status === 204 && res.headers.get("access-control-allow-origin") === webOrigin);
}

// G14 REST không đổi
{
    const res = await fetch(`${apiBase}/doctors`);
    const data = await res.json();
    check("G14", "REST GET /doctors vẫn trả DTO cố định", "200; 4 bác sĩ; khóa id,name,specialty",
        `${res.status}; ${data.length}; ${Object.keys(data[0]).join(",")}`,
        res.status === 200 && data.length === 4 && Object.keys(data[0]).join(",") === "id,name,specialty");
}

console.log(JSON.stringify(results, null, 2));
const failed = results.filter(r => !r.pass);
console.log(`\n${results.length - failed.length}/${results.length} PASS`);
process.exit(failed.length ? 1 : 0);
