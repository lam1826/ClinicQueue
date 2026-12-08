// Kiểm thử tích hợp tuần 5 (gRPC + PostgreSQL). Không cần package ngoài, trừ ca SignalR tùy chọn.
//   node scripts/verify-week05.mjs <mode> [apiBase] [signalrPkgDir]
// mode:
//   main          Cơ sở dữ liệu vừa đặt lại (db/03-dat-lai-demo.sql); AppointmentApi + NumberingService đang chạy.
//   restart       Sau "main": tắt rồi bật lại AppointmentApi + NumberingService; dữ liệu phải còn nguyên.
//   numbering-off NumberingService đã tắt; AppointmentApi vẫn chạy. Cần slot 1 còn chỗ (đặt lại dữ liệu trước).
//   numbering-slow NumberingService chạy với Numbering__SimulatedDelayMs lớn hơn deadline của API (3 giây).
// signalrPkgDir: thư mục có node_modules/@microsoft/signalr (npm install @microsoft/signalr --prefix <thư-mục>),
// dùng cho ca hủy lịch được đẩy qua SignalR. Bỏ trống thì bỏ qua ca đó.
import { readFile, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import { createRequire } from "node:module";

const [mode = "main", apiBase = "http://localhost:5100", pkgDir] = process.argv.slice(2);
const stateFile = path.join(tmpdir(), "clinicqueue-week05-state.json");

const results = [];
const check = (id, name, expected, actual, pass) => results.push({ id, name, expected, actual, pass: Boolean(pass) });

async function call(method, url, body) {
    const started = performance.now();
    const res = await fetch(`${apiBase}${url}`, {
        method,
        headers: body ? { "Content-Type": "application/json" } : {},
        body: body ? JSON.stringify(body) : undefined
    });
    const text = await res.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch { data = text; }
    return { status: res.status, location: res.headers.get("location"), data, ms: Math.round(performance.now() - started) };
}
const book = (patientName, doctorId, slotId) => call("POST", "/appointments", { patientName, doctorId, slotId });
const brief = r => `${r.status}; ${r.data?.status ?? r.data?.code ?? ""}${r.data?.queueNumber != null ? ` số ${r.data.queueNumber}` : ""}`;
const seatsOf = async slotId => {
    const r = await call("GET", "/doctors/1/slots");
    return r.data.find(s => s.id === slotId)?.remainingSeats ?? 0;
};

if (mode === "main") {
    const root = await call("GET", "/");
    check("N1", "GET / cho biết địa chỉ NumberingService", "200; http://localhost:5101",
        `${root.status}; ${root.data?.numberingService}`, root.status === 200 && root.data?.numberingService);

    const doctors = await call("GET", "/doctors");
    check("N2", "GET /doctors đọc từ PostgreSQL", "200; 4 bác sĩ", `${doctors.status}; ${doctors.data?.length} bác sĩ`,
        doctors.status === 200 && doctors.data.length === 4);

    // Đặt lịch: lưu PendingNumber trong PostgreSQL, rồi gRPC cấp số ngay trong cùng yêu cầu.
    const first = await book("Benh nhan A", 1, 1);
    check("N3", "POST lịch bác sĩ 1 → gRPC cấp số đồng bộ", "201; Location; Queued số 1",
        `${brief(first)}; Location=${first.location}; ${first.ms} ms`,
        first.status === 201 && first.location === `/appointments/${first.data.id}`
        && first.data.status === "Queued" && first.data.queueNumber === 1);

    const reread = await call("GET", first.location);
    check("N4", "GET Location đọc lại từ PostgreSQL", "200; Queued số 1; visitDate 2026-11-11",
        `${brief(reread)}; visitDate ${reread.data?.visitDate}`,
        reread.status === 200 && reread.data.queueNumber === 1 && reread.data.visitDate === "2026-11-11");

    const second = await book("Benh nhan B", 1, 1);
    check("N5", "Lịch thứ hai cùng bác sĩ, cùng ngày", "201; Queued số 2", brief(second),
        second.status === 201 && second.data.queueNumber === 2);

    // P01 + P02: slot 3 còn 2 chỗ, 5 yêu cầu gửi cùng lúc.
    const race = await Promise.all([1, 2, 3, 4, 5].map(i => book(`Tranh cho ${i}`, 2, 3)));
    const won = race.filter(r => r.status === 201);
    const full = race.filter(r => r.status === 409 && r.data.code === "SLOT_FULL");
    const numbers = won.map(r => r.data.queueNumber).sort();
    check("N6", "5 yêu cầu đồng thời tranh 2 chỗ của slot 3 (P01, P02)", "2 × 201 số {1,2}; 3 × 409 SLOT_FULL",
        `${won.length} × 201 số {${numbers}}; ${full.length} × 409`,
        won.length === 2 && full.length === 3 && numbers.join() === "1,2");

    const cases = [
        ["N7", "Slot 2 đã hết chỗ", ["Benh nhan C", 1, 2], 409, "SLOT_FULL"],
        ["N8", "Slot không thuộc bác sĩ", ["Benh nhan C", 2, 1], 400, "SLOT_DOCTOR_MISMATCH"],
        ["N9", "Slot không tồn tại", ["Benh nhan C", 1, 99], 404, "SLOT_NOT_FOUND"],
        ["N10", "Bác sĩ không tồn tại", ["Benh nhan C", 99, 1], 404, "DOCTOR_NOT_FOUND"],
        ["N11", "Thiếu tên bệnh nhân", ["  ", 1, 1], 400, "INVALID_APPOINTMENT"]
    ];
    for (const [id, name, args, status, code] of cases) {
        const r = await book(...args);
        check(id, name, `${status} ${code}`, `${r.status} ${r.data?.code}`, r.status === status && r.data?.code === code);
    }

    const queue = await call("GET", "/queues/1");
    check("N12", "GET /queues/1 (ngày mặc định)", "200; 2026-11-11; số 1,2 Queued; lastIssuedNumber 2",
        `${queue.status}; ${queue.data?.visitDate}; số ${queue.data?.entries?.map(e => e.queueNumber)}; last ${queue.data?.lastIssuedNumber}`,
        queue.status === 200 && queue.data.visitDate === "2026-11-11"
        && queue.data.entries.map(e => e.queueNumber).join() === "1,2" && queue.data.lastIssuedNumber === 2);

    // Ca SignalR tùy chọn: một kết nối theo dõi lịch A phải nhận trạng thái Cancelled khi hủy.
    let watcher;
    if (pkgDir) {
        const signalR = createRequire(path.join(pkgDir, "package.json"))("@microsoft/signalr");
        const conn = new signalR.HubConnectionBuilder()
            .withUrl(`${apiBase}/hubs/appointments`).configureLogging(signalR.LogLevel.None).build();
        const received = [];
        conn.on("AppointmentStatusChanged", m => received.push(m));
        await conn.start();
        await conn.invoke("WatchAppointment", first.data.id);
        watcher = { conn, received };
    }

    const seatsBefore = await seatsOf(1);
    const cancel = await call("DELETE", first.location);
    const seatsAfter = await seatsOf(1);
    check("N13", "DELETE lịch A (P03): Cancelled, giữ số cũ, trả lại chỗ", "200; Cancelled số 1; slot 1 tăng 1 chỗ",
        `${brief(cancel)}; slot 1: ${seatsBefore} → ${seatsAfter}`,
        cancel.status === 200 && cancel.data.status === "Cancelled" && cancel.data.queueNumber === 1
        && seatsAfter === seatsBefore + 1);

    if (watcher) {
        await new Promise(r => setTimeout(r, 500));
        const msg = watcher.received.at(-1);
        check("N14", "SignalR đẩy Cancelled tới nhóm của lịch A", "1 bản tin; status Cancelled",
            `${watcher.received.length} bản tin; ${msg?.status}`, watcher.received.length === 1 && msg?.status === "Cancelled");
        await watcher.conn.stop();
    }

    const again = await call("DELETE", first.location);
    check("N15", "Hủy lần hai", "409 APPOINTMENT_ALREADY_CANCELLED", `${again.status} ${again.data?.code}`,
        again.status === 409 && again.data.code === "APPOINTMENT_ALREADY_CANCELLED");
    const missing = await call("DELETE", "/appointments/00000000-0000-0000-0000-000000000000");
    check("N16", "Hủy lịch không tồn tại", "404 APPOINTMENT_NOT_FOUND", `${missing.status} ${missing.data?.code}`,
        missing.status === 404 && missing.data.code === "APPOINTMENT_NOT_FOUND");

    const third = await book("Benh nhan D", 1, 1);
    check("N17", "Lịch mới sau khi hủy không dùng lại số 1 (P03)", "201; Queued số 3", brief(third),
        third.status === 201 && third.data.queueNumber === 3);

    const queueAfter = await call("GET", "/queues/1?date=2026-11-11");
    check("N18", "Hàng đợi bỏ lịch đã hủy", "số 2,3; queuedCount 2; lastIssuedNumber 3",
        `số ${queueAfter.data?.entries?.map(e => e.queueNumber)}; queued ${queueAfter.data?.queuedCount}; last ${queueAfter.data?.lastIssuedNumber}`,
        queueAfter.data.entries.map(e => e.queueNumber).join() === "2,3" && queueAfter.data.queuedCount === 2
        && queueAfter.data.lastIssuedNumber === 3);

    const badDate = await call("GET", "/queues/1?date=11-11-2026");
    const noDoctor = await call("GET", "/queues/99");
    check("N19", "GET /queues lỗi tham số và bác sĩ", "400 INVALID_DATE; 404 DOCTOR_NOT_FOUND",
        `${badDate.status} ${badDate.data?.code}; ${noDoctor.status} ${noDoctor.data?.code}`,
        badDate.status === 400 && badDate.data.code === "INVALID_DATE" && noDoctor.status === 404);

    const gql = await call("POST", "/graphql", { query: "{ doctors { id remainingSeats pendingCount queuedCount lastQueueNumber } }" });
    const d1 = gql.data?.data?.doctors?.find(d => d.id === 1);
    check("N20", "GraphQL tuần 4 đọc PostgreSQL", "bác sĩ 1: remainingSeats 1, pending 0, queued 2, lastQueueNumber 3",
        JSON.stringify(d1), gql.status === 200 && d1.remainingSeats === 1 && d1.pendingCount === 0
        && d1.queuedCount === 2 && d1.lastQueueNumber === 3);

    await writeFile(stateFile, JSON.stringify({ cancelledId: first.data.id, keptId: second.data.id }));
}

if (mode === "restart") {
    const state = JSON.parse(await readFile(stateFile, "utf8"));
    const kept = await call("GET", `/appointments/${state.keptId}`);
    const cancelled = await call("GET", `/appointments/${state.cancelledId}`);
    check("R1", "Sau khi khởi động lại hai dịch vụ, lịch vẫn còn (N05)", "200 Queued số 2; 200 Cancelled số 1",
        `${brief(kept)}; ${brief(cancelled)}`,
        kept.data?.queueNumber === 2 && kept.data?.status === "Queued" && cancelled.data?.status === "Cancelled");
    const next = await book("Benh nhan E", 1, 1);
    check("R2", "Số tiếp theo nối dãy cũ, không bắt đầu lại từ 1", "201; Queued số 4", brief(next),
        next.status === 201 && next.data.queueNumber === 4);
}

if (mode === "numbering-off" || mode === "numbering-slow") {
    const expectedGrpc = mode === "numbering-off" ? "Unavailable" : "DeadlineExceeded";
    const r = await book("Benh nhan F", 1, 1);
    const id = mode === "numbering-off" ? "F1" : "F2";
    check(id, `POST khi NumberingService ${mode === "numbering-off" ? "tắt" : "chậm hơn deadline"}`,
        `503 NUMBERING_UNAVAILABLE (${expectedGrpc}); lịch PendingNumber vẫn được lưu`,
        `${r.status} ${r.data?.code} (${r.data?.grpcStatus}); ${r.data?.appointment?.status}; ${r.ms} ms`,
        r.status === 503 && r.data?.code === "NUMBERING_UNAVAILABLE" && r.data.grpcStatus === expectedGrpc
        && r.data.appointment?.status === "PendingNumber");
    if (r.data?.location) {
        const reread = await call("GET", r.data.location);
        check(`${id}b`, "Đọc lại lịch vừa lỗi cấp số", "200 PendingNumber, chưa có số", brief(reread),
            reread.status === 200 && reread.data.status === "PendingNumber" && reread.data.queueNumber === null);
        const cancel = await call("DELETE", r.data.location);
        check(`${id}c`, "Lịch PendingNumber vẫn hủy được để trả chỗ", "200 Cancelled", brief(cancel),
            cancel.status === 200 && cancel.data.status === "Cancelled");
    }
}

for (const r of results) console.log(`${r.pass ? "PASS" : "FAIL"} ${r.id} ${r.name}: ${r.actual}`);
console.log(JSON.stringify({ mode, passed: results.filter(r => r.pass).length, total: results.length, results }, null, 2));
process.exitCode = results.every(r => r.pass) ? 0 : 1;
