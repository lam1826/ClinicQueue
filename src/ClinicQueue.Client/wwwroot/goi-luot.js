// Tuần 6, F06: màn hình gọi lượt. Trang gửi lệnh qua REST (POST /queues/{id}/call-next → 202),
// API đưa lệnh vào RabbitMQ, QueueWorker đổi lượt trong PostgreSQL.
// Tuần 7, F08: worker phát sự kiện, NotificationService đẩy "QueueChanged" tới nhóm của hàng đợi đang xem.
// Bản tin chỉ báo "vừa có thay đổi"; dữ liệu hiển thị luôn đọc lại bằng GET /queues/{id}.
const doctorSelect = document.querySelector("#call-doctor");
const callButton = document.querySelector("#call-next");
const refreshButton = document.querySelector("#refresh-queue");
const servingNumber = document.querySelector("#serving-number");
const servingMeta = document.querySelector("#serving-meta");
const notice = document.querySelector("#call-notice");
const rows = document.querySelector("#call-rows");
const liveStatus = document.querySelector("#call-live");
const liveStatusText = document.querySelector("#call-live-text");
const statusLabels = {
    PendingNumber: "Chờ cấp số",
    Queued: "Đang chờ",
    InService: "Đang khám",
    Completed: "Đã khám",
    Cancelled: "Đã hủy"
};

let apiBaseUrl;
let notificationHubUrl;
let currentQueue = null;
let loadToken = 0;        // hai lần đọc có thể về không theo thứ tự: chỉ vẽ kết quả của lần đọc mới nhất
let pendingCall = null;   // lệnh gọi lượt đang chờ kết quả: { before, done }
let hubConnection;
let watched = null;       // nhóm đang theo dõi trên hub: { doctorId, visitDate }; visitDate null = mọi ngày
let reloadTimer = null;

function setNotice(message, isError = false) {
    notice.textContent = message;
    notice.dataset.error = String(isError);
}

function setLiveStatus(message, state) {
    liveStatusText.textContent = message;
    liveStatus.dataset.state = state;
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
    if (queue.entries.length) {
        rows.replaceChildren(...queue.entries.map(entryRow));
    } else {
        rows.replaceChildren(messageRow("Không có lịch đang chờ hoặc đang khám."));
    }
    if (pendingCall && callFinished(pendingCall.before, queue)) pendingCall.done(queue);
}

function entryRow(entry) {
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
}

function messageRow(text) {
    const tr = document.createElement("tr");
    const td = document.createElement("td");
    td.colSpan = 3;
    td.textContent = text;
    tr.append(td);
    return tr;
}

// Chỉ giữ ngày đang xem khi ngày đó còn người. Hàng trống thì trả null để API chọn lại ngày, vì có thể
// vừa có lịch cho ngày khác; nếu giữ ngày cũ, trang sẽ đọc và gọi lượt nhầm ngày.
function keptDate() {
    return currentQueue?.doctorId === Number(doctorSelect.value) && currentQueue.entries.length
        ? currentQueue.visitDate : null;
}

async function loadQueue(date = null) {
    if (!doctorSelect.value) return null;
    const token = ++loadToken;
    const url = new URL(`/queues/${doctorSelect.value}`, apiBaseUrl);
    const wantedDate = date ?? keptDate();
    if (wantedDate) url.searchParams.set("date", wantedDate);
    const { data } = await getJson(url);
    if (token !== loadToken) return data;
    render(data);
    // Vừa vào nhóm mới thì đọc lại một lần: thay đổi xảy ra giữa lần đọc trên và lúc vào nhóm không được đẩy tới.
    return await watchQueue() ? loadQueue(date) : data;
}

function isLive() {
    return Boolean(window.signalR) && hubConnection?.state === signalR.HubConnectionState.Connected;
}

// Vào nhóm của đúng hàng đợi đang xem và rời nhóm cũ. Hàng trống thì theo dõi mọi ngày của bác sĩ,
// cùng quy tắc với keptDate(). Trả true nếu vừa vào một nhóm mới.
async function watchQueue() {
    if (!isLive() || !currentQueue) return false;
    const previous = watched;
    const next = { doctorId: currentQueue.doctorId, visitDate: keptDate() };
    const changed = previous?.doctorId !== next.doctorId || previous.visitDate !== next.visitDate;
    if (changed) {
        watched = next;
        try {
            if (previous) await hubConnection.invoke("UnwatchDoctorQueue", previous.doctorId, previous.visitDate);
            await hubConnection.invoke("WatchDoctorQueue", next.doctorId, next.visitDate);
        } catch {
            watched = null; // kết nối vừa rớt; nối lại xong sẽ vào nhóm lại
            return false;
        }
    }
    setLiveStatus("Đang tự cập nhật hàng đợi này.", "live");
    return changed;
}

function onQueueChanged(message) {
    if (message.doctorId !== Number(doctorSelect.value)) return;
    const date = keptDate();
    if (date && message.visitDate !== date) return; // đang xem ngày khác
    // Vài sự kiện tới sát nhau (xong số 1, gọi số 2, lượt đổi) chỉ cần đọc lại một lần.
    reloadTimer ??= setTimeout(reloadAfterPush, 150);
}

async function reloadAfterPush() {
    reloadTimer = null;
    const before = currentQueue;
    try {
        const after = await loadQueue();
        // Lượt đổi do máy khác gọi. Lệnh của chính trang này thì nút gọi lượt tự báo kết quả.
        if (!pendingCall && before && after?.doctorId === before.doctorId && after.visitDate === before.visitDate
            && after.servingNumber !== before.servingNumber) {
            setNotice(describeTurn(before, after));
        }
    } catch (error) {
        setNotice(error.message, true);
    }
}

function createRealtimeConnection() {
    const connection = new signalR.HubConnectionBuilder()
        .withUrl(notificationHubUrl)
        .withAutomaticReconnect()
        .build();
    connection.on("QueueChanged", onQueueChanged);
    connection.onreconnecting(() => setLiveStatus("Mất kết nối cập nhật tự động, đang thử lại…", "error"));
    connection.onreconnected(resync);
    connection.onclose(() => {
        setLiveStatus("Đã ngừng cập nhật tự động, sẽ thử lại sau 5 giây. Trong lúc chờ hãy dùng “Đọc lại hàng đợi”.", "error");
        setTimeout(startRealtime, 5000);
    });
    return connection;
}

// Kết nối mới không còn nhóm cũ và có thể đã lỡ bản tin: vào lại nhóm rồi đọc trạng thái gốc bằng REST.
async function resync() {
    watched = null;
    setLiveStatus("Đã kết nối cập nhật tự động.", "live");
    await loadQueue().catch(error => setNotice(error.message, true));
}

async function startRealtime() {
    if (!window.signalR) {
        setLiveStatus("Không tải được thư viện cập nhật tự động. Dùng “Đọc lại hàng đợi”.", "error");
        return;
    }
    hubConnection ??= createRealtimeConnection();
    if (hubConnection.state !== signalR.HubConnectionState.Disconnected) return;
    try {
        await hubConnection.start();
    } catch {
        // withAutomaticReconnect không xử lý lần start() đầu tiên thất bại, nên trang tự hẹn thử lại.
        setLiveStatus("Chưa kết nối được NotificationService, sẽ thử lại sau 5 giây.", "error");
        setTimeout(startRealtime, 5000);
        return;
    }
    await resync();
}

// Lệnh đã có kết quả khi lượt đang phục vụ đổi, hoặc không còn ai để gọi (người đang chờ vừa hủy).
function callFinished(before, queue) {
    return queue.doctorId === before.doctorId && queue.visitDate === before.visitDate
        && (queue.servingNumber !== before.servingNumber || (queue.servingNumber == null && queue.queuedCount === 0));
}

function describeTurn(before, after) {
    if (after.servingNumber != null) return `Mời số ${after.servingNumber} vào khám.`;
    return before.servingNumber != null ? "Đã khám xong lượt cuối, không còn ai chờ." : "Không còn ai chờ để gọi.";
}

// Lệnh đi qua queue nên kết quả đến sau. Bình thường SignalR báo và render() kết thúc việc chờ.
// Vòng đọc lại bằng REST là đường dự phòng khi không có hub hoặc sự kiện không tới được.
async function waitForResult(before) {
    if (callFinished(before, currentQueue)) return currentQueue; // sự kiện về trước cả phản hồi 202
    const call = { before };
    const result = new Promise(resolve => { call.done = resolve; });
    pendingCall = call;
    const fallback = async () => {
        for (let attempt = 0; attempt < 8 && pendingCall === call; attempt++) {
            await new Promise(resolve => setTimeout(resolve, 1000));
            if (pendingCall === call) await loadQueue(before.visitDate);
        }
        return null;
    };
    try {
        return await Promise.race([result, fallback()]);
    } finally {
        pendingCall = null;
    }
}

callButton.addEventListener("click", async () => {
    if (!doctorSelect.value) return;
    callButton.disabled = doctorSelect.disabled = true;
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
        const url = new URL(`/queues/${before.doctorId}/call-next`, apiBaseUrl);
        url.searchParams.set("date", before.visitDate);
        // Worker chỉ thực hiện khi lượt vẫn đúng như đang thấy: bấm lại không làm qua hai người.
        url.searchParams.set("expectedServing", before.servingNumber ?? "none");
        await getJson(url, { method: "POST" });
        setNotice("Lệnh đã vào hàng đợi (HTTP 202). Đang chờ QueueWorker xử lý…");
        const after = await waitForResult(before);
        setNotice(after
            ? describeTurn(before, after)
            : "Chưa thấy thay đổi: QueueWorker có thể đang tắt. Lệnh vẫn nằm trong RabbitMQ, không cần bấm lại.", !after);
    } catch (error) {
        setNotice(error.message, true);
    } finally {
        doctorSelect.disabled = false;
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
        if (isLive()) setLiveStatus("Đã kết nối cập nhật tự động.", "live");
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
        const { data: config } = await getJson("/client-config");
        apiBaseUrl = config.apiBaseUrl;
        notificationHubUrl = config.notificationHubUrl;
        startRealtime(); // chạy song song, không chặn việc tải bác sĩ
        const { data } = await getJson(new URL("/doctors", apiBaseUrl));
        doctorSelect.replaceChildren(new Option("Chọn bác sĩ", ""),
            ...data.map(doctor => new Option(`${doctor.name} · ${doctor.specialty}`, doctor.id)));
    } catch (error) {
        setNotice(error.message, true);
    }
}
start();
