// Kiểm thử tích hợp tuần 6 (RabbitMQ + QueueWorker). Không cần package ngoài.
//   node scripts/verify-week06.mjs <mode> [apiBase] [rabbitMgmtBase]
// Cần plugin quản trị RabbitMQ (image rabbitmq:4-management có sẵn), tài khoản guest/guest.
// mode (chạy theo thứ tự, mỗi mode ghi chú điều kiện trước khi chạy):
//   worker-off   CSDL vừa đặt lại (db/03-dat-lai-demo.sql); API chạy; QueueWorker TẮT.
//   main         Ngay sau worker-off: bật QueueWorker rồi chạy.
//   broker-off   RabbitMQ TẮT; API + worker vẫn chạy.
//   broker-back  Bật lại RabbitMQ (giữ nguyên API + worker) rồi chạy trong vòng 1 phút.
import { readFile, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";

const [mode = "main", apiBase = "http://localhost:5100", mgmtBase = "http://localhost:15672"] = process.argv.slice(2);
const stateFile = path.join(tmpdir(), "clinicqueue-week06-state.json");
const JOBS = "clinicqueue.numbering.jobs";
const COMMANDS = "clinicqueue.queue.commands";

const results = [];
const check = (id, name, expected, actual, pass) => results.push({ id, name, expected, actual, pass: Boolean(pass) });
const sleep = ms => new Promise(r => setTimeout(r, ms));

async function call(method, url, body) {
    const started = performance.now();
    try {
        const res = await fetch(`${apiBase}${url}`, {
            method,
            headers: body ? { "Content-Type": "application/json" } : {},
            body: body ? JSON.stringify(body) : undefined,
            signal: AbortSignal.timeout(20000)
        });
        const text = await res.text();
        let data = null;
        try { data = text ? JSON.parse(text) : null; } catch { data = text; }
        return { status: res.status, location: res.headers.get("location"), data, ms: Math.round(performance.now() - started) };
    } catch (error) {
        return { status: 0, data: { code: error.message }, ms: Math.round(performance.now() - started) };
    }
}

// API quản trị RabbitMQ: đọc số message Ready/Unacked và gửi message thô để thử lỗi.
const auth = "Basic " + Buffer.from("guest:guest").toString("base64");
async function mgmt(method, url, body) {
    const res = await fetch(`${mgmtBase}/api${url}`, {
        method, headers: { Authorization: auth, "Content-Type": "application/json" },
        body: body ? JSON.stringify(body) : undefined
    });
    return res.ok ? res.json() : { error: res.status };
}
async function queueDepth(name) {
    // Số liệu của API quản trị cập nhật theo chu kỳ vài giây.
    const q = await mgmt("GET", `/queues/%2F/${name}`);
    return { ready: q.messages_ready ?? 0, unacked: q.messages_unacknowledged ?? 0, consumers: q.consumers ?? 0 };
}
// Đọc lặp tới khi đạt điều kiện (tối đa 20 giây) thay vì chờ cố định 6 giây.
async function waitDepth(name, predicate, ms = 20000) {
    const until = Date.now() + ms;
    let depth = await queueDepth(name);
    while (!predicate(depth) && Date.now() < until) { await sleep(1000); depth = await queueDepth(name); }
    return depth;
}
async function publishRaw(queue, payload, messageId) {
    const r = await mgmt("POST", "/exchanges/%2F/amq.default/publish", {
        routing_key: queue,
        payload: typeof payload === "string" ? payload : JSON.stringify(payload),
        payload_encoding: "string",
        properties: { delivery_mode: 2, content_type: "application/json", message_id: messageId ?? crypto.randomUUID() }
    });
    return r.routed === true;
}

const book = (patientName, doctorId, slotId) => call("POST", "/appointments", { patientName, doctorId, slotId });
const brief = r => `${r.status}; ${r.data?.status ?? r.data?.code ?? ""}${r.data?.queueNumber != null ? ` số ${r.data.queueNumber}` : ""}`;
async function waitFor(url, predicate, timeoutMs = 10000) {
    const until = Date.now() + timeoutMs;
    let last;
    while (Date.now() < until) {
        last = await call("GET", url);
        if (last.status === 200 && predicate(last.data)) return last;
        await sleep(300);
    }
    return last;
}
const queueOf = (doctorId, date = "2026-11-11") => call("GET", `/queues/${doctorId}?date=${date}`);
const fmtQueue = q => `serving ${q.data?.servingNumber ?? "null"}; ${q.data?.entries?.map(e => `${e.queueNumber}:${e.status}`).join(",")}`;

if (mode === "worker-off") {
    const root = await call("GET", "/");
    check("Q1", "GET / cho biết tên hai queue", `${JOBS}; ${COMMANDS}`,
        `${root.data?.numberingQueue}; ${root.data?.commandQueue}`, root.data?.numberingQueue === JOBS && root.data?.commandQueue === COMMANDS);

    const a = await book("Benh nhan A", 1, 1);
    check("Q2", "POST khi worker tắt → 202 Accepted ngay, chưa có số", "202; Location; PendingNumber; < 3 giây",
        `${brief(a)}; Location=${a.location}; ${a.ms} ms`,
        a.status === 202 && a.location === `/appointments/${a.data.id}` && a.data.status === "PendingNumber" && a.ms < 3000);
    const b = await book("Benh nhan B", 1, 1);
    const c = await book("Benh nhan C", 1, 1);
    const depth = await waitDepth(JOBS, d => d.ready === 3 && d.consumers === 0);
    check("Q3", "Job nằm chờ trong queue bền vững (Ready)", "Ready 3; consumers 0",
        `Ready ${depth.ready}; Unacked ${depth.unacked}; consumers ${depth.consumers}`, depth.ready === 3 && depth.consumers === 0);
    const reread = await call("GET", a.location);
    check("Q4", "Đọc lại sau khi job đã nằm trong queue: vẫn PendingNumber (không ai xử lý)", "200 PendingNumber", brief(reread),
        reread.status === 200 && reread.data.status === "PendingNumber" && reread.data.queueNumber === null);

    // Hủy lịch C khi job của nó còn trong queue: khi worker bật, job này phải bị bỏ qua (P04).
    const cancelC = await call("DELETE", c.location);
    check("Q5", "Hủy lịch C khi job còn trong queue", "200 Cancelled", brief(cancelC), cancelC.status === 200 && cancelC.data.status === "Cancelled");

    await writeFile(stateFile, JSON.stringify({ a: a.data.id, b: b.data.id, c: c.data.id }));
}

if (mode === "main") {
    const state = JSON.parse(await readFile(stateFile, "utf8"));
    const a = await waitFor(`/appointments/${state.a}`, d => d.status === "Queued");
    const b = await waitFor(`/appointments/${state.b}`, d => d.status === "Queued");
    const c = await call("GET", `/appointments/${state.c}`);
    check("M1", "Bật worker: backlog được xử lý theo thứ tự", "A số 1, B số 2 (Queued)", `${brief(a)}; ${brief(b)}`,
        a.data?.queueNumber === 1 && b.data?.queueNumber === 2);
    check("M2", "Job của lịch đã hủy không cấp số (P04)", "Cancelled, chưa có số", brief(c),
        c.data?.status === "Cancelled" && c.data?.queueNumber === null);

    const d = await book("Benh nhan D", 1, 1);
    const dDone = await waitFor(d.location, x => x.status === "Queued", 5000);
    check("M3", "Đặt lịch khi worker chạy: 202 rồi có số sau vài trăm ms", "202 PendingNumber → Queued số 3",
        `${brief(d)} → ${brief(dDone)}`, d.status === 202 && dDone.data?.queueNumber === 3);

    // At-least-once: gửi lại đúng job của A (cùng nội dung) như khi RabbitMQ giao lại.
    await publishRaw(JOBS, { jobId: crypto.randomUUID(), appointmentId: state.a, requestedAt: new Date().toISOString() });
    await sleep(1500);
    const aAgain = await call("GET", `/appointments/${state.a}`);
    const q1 = await queueOf(1);
    check("M4", "Job lặp cho lịch đã có số → không cấp số thứ hai (P02)", "A vẫn số 1; lastIssuedNumber 3",
        `${brief(aAgain)}; last ${q1.data?.lastIssuedNumber}`, aAgain.data?.queueNumber === 1 && q1.data?.lastIssuedNumber === 3);

    // JSON hỏng và job thiếu dữ liệu: NACK không requeue, queue không bị kẹt.
    const routed1 = await publishRaw(JOBS, "{ day-khong-phai-json");
    const routed2 = await publishRaw(JOBS, { jobId: crypto.randomUUID() });
    const e = await book("Benh nhan E", 2, 3);
    const eDone = await waitFor(e.location, x => x.status === "Queued", 5000);
    const depth = await waitDepth(JOBS, d => d.ready === 0 && d.unacked === 0);
    check("M5", "Message hỏng bị loại (NACK requeue=false), job sau vẫn chạy", "2 message hỏng đã vào queue; E Queued số 1; Ready 0, Unacked 0",
        `routed ${routed1},${routed2}; ${brief(eDone)}; Ready ${depth.ready}, Unacked ${depth.unacked}`,
        routed1 && routed2 && eDone.data?.queueNumber === 1 && depth.ready === 0 && depth.unacked === 0);

    // F06 gọi lượt. Bác sĩ 1 ngày 2026-11-11: A số 1, B số 2, D số 3 (C đã hủy, không có số).
    const before = await queueOf(1);
    check("M6", "Trước khi gọi: chưa ai được phục vụ", "serving null; 1,2,3 Queued", fmtQueue(before),
        before.data?.servingNumber === null && before.data.entries.map(x => x.queueNumber).join() === "1,2,3");

    const call1 = await call("POST", "/queues/1/call-next?date=2026-11-11");
    const after1 = await waitFor("/queues/1?date=2026-11-11", q => q.servingNumber === 1, 5000);
    check("M7", "Gọi lượt lần 1 → 202; số 1 InService", "202; serving 1; 1:InService,2:Queued,3:Queued",
        `${call1.status} (Location ${call1.location}); ${fmtQueue(after1)}`,
        call1.status === 202 && after1.data?.servingNumber === 1 && after1.data.entries[0].status === "InService");

    const cancelInService = await call("DELETE", `/appointments/${state.a}`);
    check("M8", "Không hủy được lịch đang khám (P03)", "409 APPOINTMENT_CANNOT_CANCEL",
        `${cancelInService.status} ${cancelInService.data?.code}`, cancelInService.status === 409 && cancelInService.data?.code === "APPOINTMENT_CANNOT_CANCEL");

    // Bệnh nhân số 2 hủy: lượt tiếp theo phải là số 3 (bỏ qua số đã hủy).
    await call("DELETE", `/appointments/${state.b}`);
    // Gửi cùng một lệnh hai lần (cùng CommandId) như khi broker giao lại: chỉ tiến một lượt.
    const commandId = crypto.randomUUID();
    const cmd = { commandId, doctorId: 1, visitDate: "2026-11-11", requestedAt: new Date().toISOString() };
    await publishRaw(COMMANDS, cmd, commandId);
    await publishRaw(COMMANDS, cmd, commandId);
    await sleep(2000);
    const after2 = await queueOf(1);
    const aDone = await call("GET", `/appointments/${state.a}`);
    check("M9", "Lệnh gọi lượt lặp (cùng CommandId) chỉ tiến 1 lượt; bỏ qua số 2 đã hủy", "A Completed; serving 3; 3:InService",
        `A ${aDone.data?.status}; ${fmtQueue(after2)}`,
        aDone.data?.status === "Completed" && after2.data?.servingNumber === 3
        && after2.data.entries.map(x => `${x.queueNumber}:${x.status}`).join() === "3:InService");

    await call("POST", "/queues/1/call-next?date=2026-11-11");
    const after3 = await waitFor("/queues/1?date=2026-11-11", q => q.servingNumber === null, 5000);
    const dFinal = await call("GET", d.location);
    check("M10", "Gọi khi không còn ai chờ: số 3 Completed, serving null", "serving null; hàng đợi rỗng; D Completed",
        `${fmtQueue(after3)}; D ${dFinal.data?.status}`,
        after3.data?.servingNumber === null && after3.data.entries.length === 0 && dFinal.data?.status === "Completed");

    const noDoctor = await call("POST", "/queues/99/call-next");
    const badDate = await call("POST", "/queues/1/call-next?date=11-11-2026");
    check("M11", "Gọi lượt sai tham số", "404 DOCTOR_NOT_FOUND; 400 INVALID_DATE",
        `${noDoctor.status} ${noDoctor.data?.code}; ${badDate.status} ${badDate.data?.code}`,
        noDoctor.status === 404 && badDate.status === 400);

    const late = await book("Benh nhan F", 1, 1);
    const lateDone = await waitFor(late.location, x => x.status === "Queued", 5000);
    check("M12", "Số mới sau khi đã gọi hết vẫn nối dãy (P02)", "Queued số 4", brief(lateDone), lateDone.data?.queueNumber === 4);

    // Bấm "Gọi lượt tiếp" hai lần khi màn hình chưa đổi: hai CommandId khác nhau, cùng expectedServing.
    const x = await book("Benh nhan X", 3, 4);
    const y = await book("Benh nhan Y", 3, 4);
    await waitFor(y.location, v => v.status === "Queued", 5000);
    const press = () => call("POST", "/queues/3/call-next?date=2026-11-11&expectedServing=none");
    const presses = [await press(), await press()];
    await sleep(2000);
    const q3 = await queueOf(3);
    const xNow = await call("GET", x.location);
    check("M13", "Bấm gọi lượt hai lần không gọi qua hai người", "202,202; serving 1; 1:InService,2:Queued",
        `${presses.map(p => p.status)}; ${fmtQueue(q3)}`,
        presses.every(p => p.status === 202) && xNow.data?.status === "InService"
        && q3.data.entries.map(v => `${v.queueNumber}:${v.status}`).join() === "1:InService,2:Queued");
    const badServing = await call("POST", "/queues/3/call-next?expectedServing=abc");
    check("M14", "expectedServing sai", "400 INVALID_EXPECTED_SERVING", `${badServing.status} ${badServing.data?.code}`,
        badServing.status === 400 && badServing.data?.code === "INVALID_EXPECTED_SERVING");
}

if (mode === "broker-off") {
    const g = await book("Benh nhan G", 2, 3);
    check("B1", "RabbitMQ tắt: POST vẫn 202, lịch + job nằm trong outbox", "202 PendingNumber",
        `${brief(g)}; ${g.ms} ms`, g.status === 202 && g.data?.status === "PendingNumber");
    const cmd = await call("POST", "/queues/2/call-next?date=2026-11-11");
    check("B2", "RabbitMQ tắt: gọi lượt trả 503 rõ ràng", "503 QUEUE_BROKER_UNAVAILABLE",
        `${cmd.status} ${cmd.data?.code}`, cmd.status === 503 && cmd.data?.code === "QUEUE_BROKER_UNAVAILABLE");
    const read = await call("GET", g.location);
    check("B3", "Đọc lịch vẫn được (chỉ cần PostgreSQL)", "200 PendingNumber", brief(read), read.status === 200);
    await writeFile(stateFile, JSON.stringify({ g: g.data.id }));
}

if (mode === "broker-back") {
    const state = JSON.parse(await readFile(stateFile, "utf8"));
    const g = await waitFor(`/appointments/${state.g}`, d => d.status === "Queued", 60000);
    check("B4", "RabbitMQ bật lại: outbox tự gửi job, worker tự nối lại và cấp số", "Queued (trong 60 giây)",
        brief(g), g.data?.status === "Queued");
}

for (const r of results) console.log(`${r.pass ? "PASS" : "FAIL"} ${r.id} ${r.name}: ${r.actual}`);
console.log(JSON.stringify({ mode, passed: results.filter(r => r.pass).length, total: results.length, results }, null, 2));
process.exitCode = results.every(r => r.pass) ? 0 : 1;
