// Kiểm thử tích hợp tuần 7 (sự kiện RabbitMQ + NotificationService + SignalR).
//   node scripts/verify-week07.mjs <mode> <signalrPkgDir> [apiBase] [hubUrl] [rabbitMgmtBase]
// signalrPkgDir: thư mục có node_modules/@microsoft/signalr (npm install @microsoft/signalr --prefix <thư-mục>).
// mode, chạy theo thứ tự; khi thấy dòng ">>>" thì làm đúng việc nó yêu cầu rồi chờ, script tự đi tiếp:
//   first-run             Tùy chọn. RabbitMQ mới tinh, CHƯA từng chạy NotificationService; API + worker chạy.
//   main                  CSDL vừa đặt lại (db/03-dat-lai-demo.sql); API, worker, NotificationService đều chạy.
//   broker-crash          Sau main. Worker chạy với $env:Worker__PublishDelayMs = '8000' (commit xong 8 giây mới phát);
//                         script nhờ giết đột ngột RabbitMQ (docker kill) rồi bật lại.
//   worker-crash          Sau main. Worker vẫn chạy với độ trễ trên; script nhờ tắt worker rồi bật lại bình thường.
//   notification-restart  Sau main. Cả ba chạy bình thường; script nhờ tắt rồi bật NotificationService.
//   broker-restart        Sau main. Cả ba chạy bình thường; script nhờ tắt rồi bật RabbitMQ.
import path from "node:path";
import { createRequire } from "node:module";

const [mode = "main", pkgDir, apiBase = "http://localhost:5100", hubUrl = "http://localhost:5102/hubs/queue",
    mgmtBase = "http://localhost:15672"] = process.argv.slice(2);
if (!pkgDir) throw new Error("Thieu signalrPkgDir");
const signalR = createRequire(path.join(path.resolve(pkgDir), "package.json"))("@microsoft/signalr");
const notifyBase = new URL(hubUrl).origin;
const DATE = "2026-11-11";
const EVENTS_QUEUE = "clinicqueue.notification.events";
const COMMANDS_QUEUE = "clinicqueue.queue.commands";

const results = [];
const check = (id, name, expected, actual, pass) => results.push({ id, name, expected, actual, pass: Boolean(pass) });
const sleep = ms => new Promise(r => setTimeout(r, ms));
const ask = text => console.log(`>>> ${text}`);
async function waitUntil(predicate, ms = 5000) {
    const until = Date.now() + ms;
    while (Date.now() < until) { if (await predicate()) return true; await sleep(100); }
    return Boolean(await predicate());
}

async function http(method, url, body) {
    try {
        const res = await fetch(url, {
            method, headers: body ? { "Content-Type": "application/json" } : {},
            body: body ? JSON.stringify(body) : undefined, signal: AbortSignal.timeout(20000)
        });
        const text = await res.text();
        let data = null;
        try { data = text ? JSON.parse(text) : null; } catch { data = text; }
        return { status: res.status, location: res.headers.get("location"), data };
    } catch { return { status: 0, data: null }; } // dịch vụ đang tắt
}
const api = (method, url, body) => http(method, `${apiBase}${url}`, body);
const book = (name, doctorId, slotId) => api("POST", "/appointments", { patientName: name, doctorId, slotId });
const queueOf = async doctorId => (await api("GET", `/queues/${doctorId}?date=${DATE}`)).data;
const callNext = (doctorId, expectedServing) =>
    api("POST", `/queues/${doctorId}/call-next?date=${DATE}&expectedServing=${expectedServing ?? "none"}`);
const numbered = (location, ms = 5000) => waitUntil(async () => (await api("GET", location)).data?.status === "Queued", ms);
const fmtQueue = q => `serving ${q?.servingNumber ?? "null"}; ${q?.entries?.map(e => `${e.queueNumber}:${e.status}`).join(",")}`;

// API quản trị RabbitMQ: đọc trạng thái queue và gửi message thô để thử lỗi.
const auth = "Basic " + Buffer.from("guest:guest").toString("base64");
async function mgmt(method, url, body) {
    try {
        const res = await fetch(`${mgmtBase}/api${url}`, {
            method, headers: { Authorization: auth, "Content-Type": "application/json" },
            body: body ? JSON.stringify(body) : undefined, signal: AbortSignal.timeout(5000)
        });
        return res.ok ? await res.json() : { error: res.status };
    } catch { return { error: 0 }; }
}
async function depthOf(name) {
    const q = await mgmt("GET", `/queues/%2F/${name}`);
    return { ready: q.messages_ready ?? 0, unacked: q.messages_unacknowledged ?? 0, consumers: q.consumers ?? 0, error: q.error };
}
// Số liệu quản trị chậm vài giây so với thực tế: đọc lặp tới khi đạt điều kiện.
async function waitDepth(name, predicate, ms = 20000) {
    let depth = await depthOf(name);
    await waitUntil(async () => predicate(depth = await depthOf(name)), ms);
    return depth;
}
const publishRaw = (exchange, routingKey, payload, type, messageId) => mgmt("POST", `/exchanges/%2F/${exchange}/publish`, {
    routing_key: routingKey, payload: typeof payload === "string" ? payload : JSON.stringify(payload), payload_encoding: "string",
    properties: { delivery_mode: 2, content_type: "application/json", type, message_id: messageId ?? crypto.randomUUID() }
});
const publishEvent = (routingKey, payload, type = "AppointmentStatusChanged") =>
    publishRaw("clinicqueue.events", routingKey, payload, type, payload.eventId);
const publishCommand = (queue, payload, type) => publishRaw("amq.default", queue, payload, type);

// GET / của NotificationService: connected, received, forwarded, duplicates, rejected.
const stats = async () => (await http("GET", `${notifyBase}/`)).data?.subscriber ?? {};
// Đợi các sự kiện đang bay được xử lý hết rồi mới đọc số liệu.
async function settled() {
    let last = await stats();
    for (;;) {
        await sleep(500);
        const now = await stats();
        if (now.received === last.received) return now;
        last = now;
    }
}
async function measure(action) {
    const before = await settled();
    await action();
    await sleep(700);
    const after = await settled();
    const delta = {};
    for (const key of ["received", "forwarded", "duplicates", "rejected"]) delta[key] = after[key] - before[key];
    return delta;
}
const fmtDelta = d => `received +${d.received}; forwarded +${d.forwarded}; duplicates +${d.duplicates}; rejected +${d.rejected}`;

// Một "trình duyệt" giả: kết nối hub và ghi lại mọi bản tin nhận được.
const open = [];
async function client() {
    const conn = new signalR.HubConnectionBuilder().withUrl(hubUrl)
        .withAutomaticReconnect([0, 1000, 1000, 2000, 2000, 5000, 5000, 5000, 5000, 5000, 5000, 5000])
        .configureLogging(signalR.LogLevel.None).build();
    const status = [], queue = [];
    conn.on("AppointmentStatusChanged", m => status.push(m));
    conn.on("QueueChanged", m => queue.push(m));
    await conn.start();
    open.push(conn);
    return { conn, status, queue };
}
async function watchAppointment(id) { const c = await client(); await c.conn.invoke("WatchAppointment", id); return c; }
async function watchQueue(doctorId, date) { const c = await client(); await c.conn.invoke("WatchDoctorQueue", doctorId, date); return c; }
const saw = (list, status) => list.some(m => m.status === status);
const statuses = list => list.map(m => m.status).join(",") || "không có tin";

async function firstRun() {
    const before = await depthOf(EVENTS_QUEUE);
    const a = await book("Benh nhan 0", 2, 3);
    const ok = await numbered(a.location);
    await sleep(1000);
    check("N1", "Chưa có NotificationService: worker vẫn cấp số, sự kiện không có queue nhận nên bị bỏ",
        "queue sự kiện chưa tồn tại (404); lịch Queued", `queue: HTTP ${before.error ?? 200}; ${ok ? "Queued" : "chưa có số"}`,
        before.error === 404 && ok);
    ask("BAT NotificationService lan dau tien");
    await waitUntil(async () => (await stats()).connected === true, 120000);
    const s = await settled();
    const read = await api("GET", a.location);
    check("N2", "Bật NotificationService sau: không nhận được sự kiện cũ, đọc REST vẫn đúng", "received 0; Queued số 1",
        `received ${s.received}; ${read.data?.status} số ${read.data?.queueNumber}`, s.received === 0 && read.data?.queueNumber === 1);
}

async function main() {
    const root = await http("GET", `${notifyBase}/`);
    const bindings = await mgmt("GET", `/bindings/%2F/e/clinicqueue.events/q/${EVENTS_QUEUE}`);
    const keys = Array.isArray(bindings) ? bindings.map(b => b.routing_key).sort().join(",") : "?";
    const q = await mgmt("GET", `/queues/%2F/${EVENTS_QUEUE}`);
    check("E1", "Queue riêng của NotificationService: bền vững, gắn hai mẫu vào topic exchange",
        "connected; durable, không exclusive/autoDelete; appointment.*,queue.*",
        `connected ${root.data?.subscriber?.connected}; durable ${q.durable}, exclusive ${q.exclusive}, autoDelete ${q.auto_delete}; ${keys}`,
        root.data?.subscriber?.connected === true && q.durable && !q.exclusive && !q.auto_delete && keys === "appointment.*,queue.*");

    // Ba màn hình nhân viên: đúng hàng đợi, bác sĩ khác, và cùng bác sĩ nhưng khác ngày.
    const staff = await watchQueue(3, DATE);
    const otherDoctor = await watchQueue(1, DATE);
    const otherDate = await watchQueue(3, "2026-11-12");

    // Như app.js: đặt lịch, vào nhóm, rồi GET. Số cấp trước lúc vào nhóm thì GET thấy, cấp sau thì được đẩy tới.
    const a = await book("Benh nhan A", 3, 4);
    const patientA = await watchAppointment(a.data.id);
    const firstRead = await api("GET", a.location);
    const pushed = firstRead.data?.status === "Queued" || await waitUntil(() => saw(patientA.status, "Queued"));
    check("E2", "Bệnh nhân A biết số của mình: vào nhóm rồi GET, không lỡ tin", "Queued số 1",
        `${firstRead.data?.status === "Queued" ? "GET" : "SignalR"}: số ${firstRead.data?.queueNumber ?? patientA.status[0]?.queueNumber}`, pushed);
    const staffGot = await waitUntil(() => staff.queue.some(m => m.appointmentId === a.data.id && m.status === "Queued" && m.queueNumber === 1));
    check("E3", "Màn hình gọi lượt được đẩy tin khi A có số", "QueueChanged: Queued số 1",
        `${staff.queue[0]?.reason}: ${staff.queue[0]?.status} số ${staff.queue[0]?.queueNumber}`, staffGot);

    const rest = [];
    for (const name of ["B", "C", "D", "E", "F"]) rest.push(await book(`Benh nhan ${name}`, 3, 4));
    const [b, c, d] = rest;
    await numbered(rest.at(-1).location);
    const patientB = await watchAppointment(b.data.id);
    const patientC = await watchAppointment(c.data.id);
    await settled();

    staff.queue.length = 0; patientA.status.length = 0;
    const call1 = await callNext(3, null);
    const called = await waitUntil(() => saw(patientA.status, "InService") && staff.queue.some(m => m.servingNumber === 1));
    check("E4", "Gọi lượt: A được báo đang khám, nhân viên được báo lượt đang phục vụ", "202; A InService; servingNumber 1",
        `${call1.status}; A ${statuses(patientA.status)}; servingNumber ${staff.queue.find(m => m.reason === "QueueServingChanged")?.servingNumber}`,
        call1.status === 202 && called);

    const stale = await measure(() => callNext(3, null));
    check("E5", "Bấm lại khi lượt đã đổi (expectedServing cũ): không đổi lượt, không phát sự kiện", "received +0; serving 1",
        `${fmtDelta(stale)}; serving ${(await queueOf(3)).servingNumber}`, stale.received === 0 && (await queueOf(3)).servingNumber === 1);

    staff.queue.length = 0;
    const cancel = await api("DELETE", b.location);
    const cancelled = await waitUntil(() => saw(patientB.status, "Cancelled") && saw(staff.queue, "Cancelled"));
    check("E6", "Hủy B: API phát appointment.cancelled, cả B và nhân viên nhận được", "200; Cancelled; Cancelled",
        `${cancel.status}; B ${statuses(patientB.status)}; nhân viên ${statuses(staff.queue)}`, cancel.status === 200 && cancelled);

    // Cùng một lệnh tới hai lần (at-least-once): lần hai không gọi thêm lượt nhưng phải phát lại ĐỦ ba sự kiện.
    patientA.status.length = 0;
    const command = { commandId: crypto.randomUUID(), doctorId: 3, visitDate: DATE, requestedAt: new Date().toISOString() };
    const first = await measure(() => publishCommand(COMMANDS_QUEUE, command, "CallNextCommand"));
    const again = await measure(() => publishCommand(COMMANDS_QUEUE, command, "CallNextCommand"));
    const afterDup = await queueOf(3);
    check("E7", "Lệnh gọi lượt bị giao lại: không gọi thêm ai, phát lại đủ sự kiện và bị khử trùng theo EventId",
        "lần 1: forwarded +3; lần 2: duplicates +3; serving 3; A Completed một lần, C InService một lần",
        `lần 1: ${fmtDelta(first)}; lần 2: ${fmtDelta(again)}; serving ${afterDup.servingNumber}; A ${statuses(patientA.status)}; C ${statuses(patientC.status)}`,
        first.forwarded === 3 && again.duplicates === 3 && again.forwarded === 0 && afterDup.servingNumber === 3
        && statuses(patientA.status) === "Completed" && statuses(patientC.status) === "InService");

    const job = await measure(() => publishCommand("clinicqueue.numbering.jobs",
        { jobId: crypto.randomUUID(), appointmentId: d.data.id, requestedAt: new Date().toISOString() }, "AssignNumberJob"));
    check("E8", "Job cấp số bị giao lại: không cấp số mới, phát lại sự kiện và bị khử trùng", "duplicates +1; forwarded +0; vẫn số 4",
        `${fmtDelta(job)}; D số ${(await api("GET", d.location)).data?.queueNumber}`,
        job.duplicates === 1 && job.forwarded === 0 && (await api("GET", d.location)).data?.queueNumber === 4);

    // Hợp đồng có phiên bản: subscriber cũ bỏ qua trường lạ (GT07 tr. 12, TH07 bước 12).
    const event = () => ({ eventId: crypto.randomUUID(), eventType: "AppointmentStatusChanged", version: 1, occurredAt: new Date().toISOString(),
        appointmentId: c.data.id, doctorId: 3, visitDate: DATE, status: "InService", queueNumber: 3, updatedAt: new Date().toISOString() });
    patientC.status.length = 0;
    const v2 = await measure(() => publishEvent("appointment.called", { ...event(), version: 2, priority: "cao" }));
    check("E9", "Sự kiện version 2 có thêm trường priority: subscriber cũ vẫn đọc được", "forwarded +1; C nhận 1 tin",
        `${fmtDelta(v2)}; C nhận ${patientC.status.length} tin`, v2.forwarded === 1 && patientC.status.length === 1);

    patientC.status.length = 0;
    const same = event();
    const twice = await measure(async () => { await publishEvent("appointment.called", same); await publishEvent("appointment.called", same); });
    check("E10", "Cùng EventId phát hai lần: chỉ đẩy một lần", "forwarded +1; duplicates +1; C nhận 1 tin",
        `${fmtDelta(twice)}; C nhận ${patientC.status.length} tin`, twice.forwarded === 1 && twice.duplicates === 1 && patientC.status.length === 1);

    const broken = await measure(async () => {
        await publishEvent("appointment.called", "{ khong-phai-json");
        await publishEvent("appointment.called", { eventId: crypto.randomUUID() });
        await publishEvent("queue.serving-changed", event(), "LoaiLa");
    });
    const depth = await waitDepth(EVENTS_QUEUE, x => x.ready === 0 && x.unacked === 0);
    check("E11", "Sự kiện hỏng, thiếu trường, kiểu lạ: bị loại, queue không kẹt", "rejected +3; Ready 0, Unacked 0",
        `${fmtDelta(broken)}; Ready ${depth.ready}, Unacked ${depth.unacked}`, broken.rejected === 3 && depth.ready === 0 && depth.unacked === 0);

    let routed;
    const unbound = await measure(async () => { routed = (await publishEvent("payment.done", event())).routed; });
    check("E12", "Routing key không khớp mẫu nào: RabbitMQ bỏ sự kiện", "routed false; received +0",
        `routed ${routed}; ${fmtDelta(unbound)}`, routed === false && unbound.received === 0);

    // Hàng trống thì trang chưa biết lịch sẽ rơi vào ngày nào: theo dõi mọi ngày của bác sĩ.
    const anyDate = await watchQueue(2, null);
    await book("Benh nhan G", 2, 3);
    const gotAny = await waitUntil(() => anyDate.queue.some(m => m.visitDate === DATE && m.status === "Queued"));
    check("E13", "Theo dõi bác sĩ 2 không kèm ngày: vẫn được báo khi có lịch mới", `QueueChanged ngày ${DATE}`,
        `ngày ${anyDate.queue[0]?.visitDate}: ${anyDate.queue[0]?.status}`, gotAny);
    check("E14", "Nhóm khác không nhận nhầm: bác sĩ khác, và cùng bác sĩ khác ngày", "0 tin; 0 tin",
        `${otherDoctor.queue.length} tin; ${otherDate.queue.length} tin`, otherDoctor.queue.length === 0 && otherDate.queue.length === 0);

    const refused = [];
    for (const args of [["WatchDoctorQueue", 3, "11-11-2026"], ["WatchDoctorQueue", 0, DATE], ["WatchAppointment", "khong-phai-guid"]]) {
        refused.push(await staff.conn.invoke(...args).then(() => "nhận", () => "từ chối"));
    }
    const oldHub = await api("POST", "/hubs/appointments/negotiate?negotiateVersion=1");
    check("E15", "Hub từ chối tham số sai; hub cũ ở AppointmentApi không còn", "từ chối ×3; 404", `${refused.join(", ")}; ${oldHub.status}`,
        refused.every(r => r === "từ chối") && oldHub.status === 404);
}

// Hai bệnh nhân đang khám và kế tiếp của bác sĩ 3, do mode main để lại.
async function currentAndNext() {
    const q = await queueOf(3);
    const current = q?.entries?.find(e => e.status === "InService"), next = q?.entries?.find(e => e.status === "Queued");
    if (!current || !next) throw new Error("Bac si 3 can mot nguoi dang kham va mot nguoi dang cho: chay mode main truoc.");
    return { current, next };
}

async function brokerCrash() {
    const p = await book("Benh nhan L", 3, 4);
    const patient = await watchAppointment(p.data.id);
    const ok = await numbered(p.location);
    ask("GIET NGAY RabbitMQ: docker kill <ten container> (trong 8 giay)");
    const dead = await waitUntil(async () => (await mgmt("GET", "/overview")).error === 0, 60000);
    await sleep(10000); // qua 8 giây chờ của worker: lần phát này gặp RabbitMQ đang tắt
    const read = await api("GET", p.location);
    check("G4", "RabbitMQ chết sau commit, trước khi phát sự kiện: số đã có trong CSDL nhưng chưa ai được báo", "Queued; bệnh nhân chưa có tin",
        `${read.data?.status} số ${read.data?.queueNumber}; ${statuses(patient.status)}`, ok && dead && read.data?.status === "Queued" && patient.status.length === 0);
    ask("BAT LAI RabbitMQ: docker start <ten container>");
    const told = await waitUntil(() => saw(patient.status, "Queued"), 90000);
    const after = await api("GET", p.location);
    check("G5", "RabbitMQ chạy lại: worker nhận lại job, không cấp số mới, phát bù sự kiện", `Queued số ${read.data?.queueNumber}`,
        `${statuses(patient.status)}; CSDL vẫn số ${after.data?.queueNumber}`, told && after.data?.queueNumber === read.data?.queueNumber);
}

async function workerCrash() {
    const { current, next } = await currentAndNext();
    const leaving = await watchAppointment(current.appointmentId);
    const entering = await watchAppointment(next.appointmentId);
    await callNext(3, current.queueNumber);
    const committed = await waitUntil(async () => (await queueOf(3)).servingNumber === next.queueNumber, 10000);
    ask("TAT NGAY QueueWorker (trong 8 giay)");
    const dead = await waitDepth(COMMANDS_QUEUE, x => x.consumers === 0, 60000);
    check("R1", "Worker chết sau commit, trước khi phát sự kiện: CSDL đã đổi lượt nhưng chưa ai được báo",
        `serving ${next.queueNumber}; consumers 0; hai bệnh nhân chưa có tin`,
        `serving ${committed ? next.queueNumber : "chưa đổi"}; consumers ${dead.consumers}; ${statuses(leaving.status)}; ${statuses(entering.status)}`,
        committed && dead.consumers === 0 && leaving.status.length === 0 && entering.status.length === 0);
    ask("BAT LAI QueueWorker binh thuong (bo Worker__PublishDelayMs)");
    const told = await waitUntil(() => saw(entering.status, "InService") && saw(leaving.status, "Completed"), 120000);
    check("R2", "Worker chạy lại, nhận lệnh giao lại và phát bù đủ sự kiện cho cả hai bệnh nhân",
        `số ${current.queueNumber} Completed; số ${next.queueNumber} InService`,
        `số ${current.queueNumber} ${statuses(leaving.status)}; số ${next.queueNumber} ${statuses(entering.status)}`, told);
    await sleep(1000);
    const q = await queueOf(3);
    check("R3", "Lệnh giao lại không gọi thêm một lượt", `serving ${next.queueNumber}`, fmtQueue(q), q.servingNumber === next.queueNumber);
}

async function notificationRestart() {
    const { current, next } = await currentAndNext();
    // Như app.js: nối lại xong thì vào lại nhóm rồi đọc trạng thái gốc bằng REST.
    const patient = await watchAppointment(next.appointmentId);
    const url = `/appointments/${next.appointmentId}`;
    let snapshot = null;
    patient.conn.onreconnected(async () => {
        await patient.conn.invoke("WatchAppointment", next.appointmentId);
        snapshot = (await api("GET", url)).data;
    });

    ask("TAT NotificationService");
    await waitUntil(async () => (await stats()).connected === undefined, 120000);
    const extra = await book("Benh nhan H", 3, 4);
    const okNumber = await numbered(extra.location);
    const call = await callNext(3, current.queueNumber);
    const moved = await waitUntil(async () => (await queueOf(3)).servingNumber === next.queueNumber);
    check("F1", "NotificationService tắt: đặt lịch, cấp số, gọi lượt vẫn chạy", `202 và Queued; 202 và serving ${next.queueNumber}`,
        `${extra.status} và ${okNumber ? "Queued" : "chưa có số"}; ${call.status} và serving ${moved ? next.queueNumber : "chưa đổi"}`,
        extra.status === 202 && okNumber && call.status === 202 && moved);
    const waiting = await waitDepth(EVENTS_QUEUE, x => x.ready >= 4 && x.consumers === 0);
    check("F2", "Sự kiện nằm chờ trong queue bền vững", "Ready 4; consumers 0; bệnh nhân chưa có tin",
        `Ready ${waiting.ready}; consumers ${waiting.consumers}; ${statuses(patient.status)}`,
        waiting.ready === 4 && waiting.consumers === 0 && patient.status.length === 0);

    ask("BAT LAI NotificationService");
    await waitUntil(async () => (await stats()).connected === true, 120000);
    const s = await settled();
    const drained = await waitDepth(EVENTS_QUEUE, x => x.ready === 0 && x.unacked === 0);
    check("F3", "Bật lại: nhận đủ các sự kiện đã chờ", "received 4; Ready 0", `received ${s.received}; Ready ${drained.ready}`,
        s.received === 4 && drained.ready === 0);
    const resynced = await waitUntil(() => snapshot !== null, 60000);
    check("F4", "Trình duyệt tự nối lại, vào lại nhóm và GET: thấy đúng trạng thái đã lỡ", "InService",
        `${resynced ? snapshot.status : "chưa nối lại"}`, snapshot?.status === "InService");

    patient.status.length = 0;
    await callNext(3, next.queueNumber);
    const live = await waitUntil(() => saw(patient.status, "Completed"));
    check("F5", "Sau khi nối lại, tin mới lại được đẩy tới", "Completed", statuses(patient.status), live);
}

async function brokerRestart() {
    const extra = await book("Benh nhan I", 3, 4);
    await numbered(extra.location);
    const staff = await watchQueue(3, DATE);
    await settled();

    ask("TAT RabbitMQ");
    await waitUntil(async () => (await mgmt("GET", "/overview")).error === 0 && (await stats()).connected === false, 120000);
    const started = Date.now();
    const cancel = await api("DELETE", extra.location);
    const ms = Date.now() - started;
    const read = await api("GET", extra.location);
    check("G1", "RabbitMQ tắt: hủy lịch vẫn được, đọc REST vẫn đúng", "200 trong 5 giây; Cancelled",
        `${cancel.status} sau ${ms} ms; ${read.data?.status}`, cancel.status === 200 && ms < 5000 && read.data?.status === "Cancelled");

    ask("BAT LAI RabbitMQ");
    const back = await waitUntil(async () => (await stats()).connected === true, 120000);
    await sleep(6000); // chờ worker cũng nối lại
    check("G2", "Giới hạn đã biết: sự kiện hủy phát lúc RabbitMQ tắt thì mất (chưa có outbox cho sự kiện)", "nhân viên không nhận tin Cancelled",
        statuses(staff.queue), back && !saw(staff.queue, "Cancelled"));
    staff.queue.length = 0;
    const late = await book("Benh nhan K", 3, 4);
    const pushed = await waitUntil(() => staff.queue.some(m => m.appointmentId === late.data?.id && m.status === "Queued"), 60000);
    check("G3", "RabbitMQ bật lại: worker và NotificationService tự nối lại, sự kiện mới được đẩy", "Queued", statuses(staff.queue), pushed);
}

const modes = { "first-run": firstRun, main, "broker-crash": brokerCrash, "worker-crash": workerCrash, "notification-restart": notificationRestart, "broker-restart": brokerRestart };
if (!modes[mode]) throw new Error(`mode phai la mot trong: ${Object.keys(modes).join(", ")}`);
await modes[mode]();
for (const conn of open) await conn.stop();

for (const r of results) console.log(`${r.pass ? "PASS" : "FAIL"} ${r.id} ${r.name}: ${r.actual}`);
console.log(JSON.stringify({ mode, passed: results.filter(r => r.pass).length, total: results.length, results }, null, 2));
process.exitCode = results.every(r => r.pass) ? 0 : 1;
