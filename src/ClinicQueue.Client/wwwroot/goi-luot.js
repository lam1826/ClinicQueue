// Tuần 6, F06: màn hình gọi lượt. Trang gửi lệnh qua REST (POST /queues/{id}/call-next → 202),
// API đưa lệnh vào RabbitMQ, QueueWorker đổi lượt trong PostgreSQL. Trang đọc kết quả bằng GET /queues/{id}.
const doctorSelect = document.querySelector("#call-doctor");
const callButton = document.querySelector("#call-next");
const refreshButton = document.querySelector("#refresh-queue");
const servingNumber = document.querySelector("#serving-number");
const servingMeta = document.querySelector("#serving-meta");
const notice = document.querySelector("#call-notice");
const rows = document.querySelector("#call-rows");
const statusLabels = {
    PendingNumber: "Chờ cấp số",
    Queued: "Đang chờ",
    InService: "Đang khám",
    Completed: "Đã khám",
    Cancelled: "Đã hủy"
};

let apiBaseUrl;
let currentQueue = null;

function setNotice(message, isError = false) {
    notice.textContent = message;
    notice.dataset.error = String(isError);
}

async function getJson(url, options = {}) {
    let response;
    try {
        response = await fetch(url, { ...options, signal: AbortSignal.timeout(15000) });
    } catch {
        throw new Error("Không kết nối được API. Kiểm tra dịch vụ rồi thử lại.");
    }
    const data = await response.json().catch(() => null);
    if (!response.ok) {
        throw new Error(data?.message ? `${data.message} (HTTP ${response.status})` : `API trả HTTP ${response.status}.`);
    }
    return { response, data };
}

function render(queue) {
    currentQueue = queue;
    servingNumber.textContent = queue.servingNumber ?? "—";
    const date = new Intl.DateTimeFormat("vi-VN", { dateStyle: "short" }).format(new Date(`${queue.visitDate}T00:00:00`));
    servingMeta.textContent = `Ngày ${date} · ${queue.queuedCount} người đang chờ · đã cấp đến số ${queue.lastIssuedNumber}`;
    if (!queue.entries.length) {
        rows.replaceChildren(messageRow("Không có lịch đang chờ hoặc đang khám."));
        return;
    }
    rows.replaceChildren(...queue.entries.map(entry => {
        const tr = document.createElement("tr");
        const cells = [
            [entry.queueNumber ?? "—", "num"],
            [statusLabels[entry.status] ?? entry.status, `status-${entry.status}`],
            [entry.appointmentId.slice(0, 8), "identifier"]
        ];
        for (const [text, className] of cells) {
            const td = document.createElement("td");
            td.textContent = text;
            td.className = className;
            tr.append(td);
        }
        return tr;
    }));
}

function messageRow(text) {
    const tr = document.createElement("tr");
    const td = document.createElement("td");
    td.colSpan = 3;
    td.textContent = text;
    tr.append(td);
    return tr;
}

async function loadQueue(date = null) {
    if (!doctorSelect.value) return null;
    const url = new URL(`/queues/${doctorSelect.value}`, apiBaseUrl);
    // Chỉ giữ ngày đang xem khi ngày đó còn người. Hàng trống thì để API chọn lại ngày, vì có thể
    // vừa có lịch cho ngày khác; nếu giữ ngày cũ, trang sẽ đọc và gọi lượt nhầm ngày.
    const keepDate = date ?? (currentQueue?.doctorId === Number(doctorSelect.value) && currentQueue.entries.length
        ? currentQueue.visitDate : null);
    if (keepDate) url.searchParams.set("date", keepDate);
    const { data } = await getJson(url);
    render(data);
    return data;
}

// Lệnh đi qua queue nên kết quả đến sau: đọc lại vài lần cho tới khi lượt thay đổi.
async function waitForChange(before) {
    for (let attempt = 0; attempt < 10; attempt++) {
        await new Promise(resolve => setTimeout(resolve, 700));
        const queue = await loadQueue(before.visitDate);
        const changed = queue && (queue.servingNumber !== before.servingNumber
            || queue.entries.length !== before.entries.length
            || queue.queuedCount !== before.queuedCount);
        if (changed) return queue;
    }
    return null;
}

callButton.addEventListener("click", async () => {
    if (!doctorSelect.value) return;
    callButton.disabled = true;
    setNotice("Đang gửi lệnh gọi lượt…");
    try {
        const seenServing = currentQueue?.servingNumber ?? null;
        const before = await loadQueue();
        if (before.servingNumber !== seenServing) {
            setNotice("Lượt vừa thay đổi từ nơi khác. Kiểm tra lại rồi bấm gọi nếu vẫn cần.", true);
            return;
        }
        if (before.servingNumber == null && before.queuedCount === 0) {
            setNotice("Chưa có ai đã có số để gọi.");
            return;
        }
        const url = new URL(`/queues/${doctorSelect.value}/call-next`, apiBaseUrl);
        url.searchParams.set("date", before.visitDate);
        // Worker chỉ thực hiện khi lượt vẫn đúng như đang thấy: bấm lại không làm qua hai người.
        url.searchParams.set("expectedServing", before.servingNumber ?? "none");
        await getJson(url, { method: "POST" });
        setNotice("Lệnh đã vào hàng đợi (HTTP 202). Đang chờ QueueWorker xử lý…");
        const after = await waitForChange(before);
        setNotice(after
            ? (after.servingNumber != null ? `Mời số ${after.servingNumber} vào khám.` : "Đã khám xong lượt cuối, không còn ai chờ.")
            : "Chưa thấy thay đổi: QueueWorker có thể đang tắt. Lệnh vẫn nằm trong RabbitMQ, không cần bấm lại.", !after);
    } catch (error) {
        setNotice(error.message, true);
    } finally {
        callButton.disabled = !doctorSelect.value;
    }
});

refreshButton.addEventListener("click", async () => {
    try {
        await loadQueue();
        setNotice("Đã đọc lại hàng đợi.");
    } catch (error) {
        setNotice(error.message, true);
    }
});

doctorSelect.addEventListener("change", async () => {
    currentQueue = null;
    callButton.disabled = refreshButton.disabled = !doctorSelect.value;
    servingNumber.textContent = "—";
    servingMeta.textContent = "";
    if (!doctorSelect.value) {
        rows.replaceChildren(messageRow("Chọn bác sĩ."));
        return;
    }
    try {
        await loadQueue();
        setNotice("");
    } catch (error) {
        setNotice(error.message, true);
    }
});

async function start() {
    try {
        const response = await fetch("/client-config", { signal: AbortSignal.timeout(15000) });
        apiBaseUrl = (await response.json()).apiBaseUrl;
        const { data } = await getJson(new URL("/doctors", apiBaseUrl));
        doctorSelect.replaceChildren(new Option("Chọn bác sĩ", ""),
            ...data.map(doctor => new Option(`${doctor.name} · ${doctor.specialty}`, doctor.id)));
    } catch (error) {
        setNotice(error.message, true);
    }
}
start();
