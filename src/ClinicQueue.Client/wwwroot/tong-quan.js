// Tuần 4 (GT04 §4.3.2): màn hình tổng quan dùng GraphQL để lấy đúng các trường cần hiển thị.
// REST vẫn phục vụ đặt lịch và tra cứu ở trang chủ.
const rows = document.querySelector("#queue-rows");
const refreshButton = document.querySelector("#refresh");
const autoRefresh = document.querySelector("#auto-refresh");
const dashboardNotice = document.querySelector("#dashboard-notice");
const dashboardQueryText = document.querySelector("#dashboard-query");
const queryInput = document.querySelector("#query-input");
const runButton = document.querySelector("#run-query");
const playgroundStatus = document.querySelector("#playground-status");
const playgroundOutput = document.querySelector("#playground-output");

// Truy vấn của bảng: chỉ xin những trường mà bảng thực sự hiển thị.
const dashboardQuery = `query {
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

// Ba truy vấn mẫu tương ứng truy vấn A/B/C của TH04 bước 11.
const presets = {
    compact: `query {
  doctors {
    id
    name
  }
}`,
    full: dashboardQuery,
    invalid: `query {
  doctors {
    id
    price
  }
}`
};

let apiBaseUrl;
let refreshTimer;
let loading = false;
let hasData = false;

function setNotice(element, message, isError = false) {
    element.textContent = message;
    element.dataset.error = String(isError);
}

// Gửi một truy vấn GraphQL. Luôn là POST tới cùng một địa chỉ /graphql;
// chỉ nội dung truy vấn thay đổi theo màn hình (GT04 §4.2.4).
async function sendGraphql(query) {
    let response;
    try {
        response = await fetch(new URL("/graphql", apiBaseUrl), {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ query }),
            signal: AbortSignal.timeout(15000)
        });
    } catch {
        // Lỗi kết nối khác lỗi truy vấn: ở đây không có phản hồi nào từ API (TH04 bước 13.3).
        const error = new Error("Không kết nối được dịch vụ. Kiểm tra API rồi thử lại.");
        error.network = true;
        throw error;
    }
    let body = null;
    try {
        body = await response.json();
    } catch {
        // Phản hồi không phải JSON (ví dụ lỗi đọc thân yêu cầu ở phía máy chủ).
    }
    return { status: response.status, ok: response.ok, body };
}

function formatNumber(value) {
    return value ?? "—";
}

function renderRows(doctors) {
    if (!doctors.length) {
        rows.replaceChildren(rowWithMessage("Chưa có bác sĩ."));
        return;
    }
    rows.replaceChildren(...doctors.map(doctor => {
        const tr = document.createElement("tr");
        // Nhãn từng ô dùng cho dạng thẻ trên điện thoại; class nhấn các số cần chú ý.
        const cells = [
            [doctor.name, "doctor-name", "Bác sĩ"],
            [doctor.specialty, "specialty", "Chuyên khoa"],
            [formatNumber(doctor.openSlotCount), "num", "Khung giờ còn chỗ"],
            [formatNumber(doctor.remainingSeats), doctor.remainingSeats === 0 ? "num is-full" : "num", "Chỗ còn"],
            [formatNumber(doctor.pendingCount), doctor.pendingCount > 0 ? "num is-pending" : "num", "Chờ cấp số"],
            [formatNumber(doctor.queuedCount), "num", "Đã có số"],
            [formatNumber(doctor.lastQueueNumber), "num", "Số cấp gần nhất"]
        ];
        for (const [text, className, label] of cells) {
            const td = document.createElement("td");
            td.textContent = text;
            td.className = className;
            td.dataset.label = label;
            tr.append(td);
        }
        return tr;
    }));
}

function rowWithMessage(message) {
    const tr = document.createElement("tr");
    const td = document.createElement("td");
    td.colSpan = 7;
    td.textContent = message;
    tr.append(td);
    return tr;
}

async function loadDashboard() {
    if (loading || !apiBaseUrl) return;
    loading = true;
    refreshButton.disabled = true;
    try {
        const { ok, status, body } = await sendGraphql(dashboardQuery);
        if (!ok || !body?.data) {
            const message = body?.errors?.join(" ") ?? `Dịch vụ trả HTTP ${status}.`;
            throw new Error(message);
        }
        renderRows(body.data.doctors);
        hasData = true;
        const time = new Intl.DateTimeFormat("vi-VN", { timeStyle: "medium" }).format(new Date());
        setNotice(dashboardNotice, `Cập nhật lúc ${time}.`);
    } catch (error) {
        // Giữ bảng cũ nếu đã có dữ liệu; thông báo cho biết lần làm mới này lỗi.
        if (!hasData) rows.replaceChildren(rowWithMessage("Chưa có dữ liệu."));
        setNotice(dashboardNotice, error.message, true);
    } finally {
        loading = false;
        refreshButton.disabled = false;
    }
}

// Thăm dò định kỳ là đủ cho màn hình tổng quan (GT03, câu thảo luận 2).
// Tạm dừng khi tab bị ẩn để không gửi yêu cầu thừa.
function scheduleRefresh() {
    clearInterval(refreshTimer);
    if (!autoRefresh.checked) return;
    refreshTimer = setInterval(() => {
        if (document.visibilityState === "visible") loadDashboard();
    }, 10000);
}

async function runPlayground() {
    if (!apiBaseUrl) return;
    runButton.disabled = true;
    setNotice(playgroundStatus, "Đang gửi truy vấn…");
    try {
        const { status, ok, body } = await sendGraphql(queryInput.value);
        const fieldCount = ok && body?.data?.doctors?.[0]
            ? Object.keys(body.data.doctors[0]).length
            : 0;
        setNotice(playgroundStatus, ok
            ? `HTTP ${status}: ${body.data.doctors.length} bác sĩ, mỗi bác sĩ ${fieldCount} trường.`
            : `HTTP ${status}: truy vấn bị từ chối.`, !ok);
        playgroundOutput.textContent = JSON.stringify(body, null, 2);
        playgroundOutput.hidden = false;
    } catch (error) {
        setNotice(playgroundStatus, error.message, true);
        playgroundOutput.hidden = true;
    } finally {
        runButton.disabled = false;
    }
}

async function start() {
    dashboardQueryText.textContent = dashboardQuery;
    queryInput.value = presets.compact;
    try {
        const response = await fetch("/client-config", { signal: AbortSignal.timeout(15000) });
        apiBaseUrl = (await response.json()).apiBaseUrl;
    } catch {
        setNotice(dashboardNotice, "Không đọc được cấu hình của trang. Kiểm tra Client rồi tải lại.", true);
        rows.replaceChildren(rowWithMessage("Chưa có dữ liệu."));
        return;
    }
    await loadDashboard();
    scheduleRefresh();
}

refreshButton.addEventListener("click", loadDashboard);
autoRefresh.addEventListener("change", scheduleRefresh);
runButton.addEventListener("click", runPlayground);
for (const button of document.querySelectorAll("[data-preset]")) {
    button.addEventListener("click", () => {
        queryInput.value = presets[button.dataset.preset];
        runPlayground();
    });
}
start();
