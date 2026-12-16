// Set up event handlers
const reconnectModal = document.getElementById("components-reconnect-modal");
reconnectModal.addEventListener("components-reconnect-state-changed", handleReconnectStateChanged);

const retryButton = document.getElementById("components-reconnect-button");
retryButton.addEventListener("click", retry);

const resumeButton = document.getElementById("components-resume-button");
resumeButton.addEventListener("click", resume);

// 断线期间 Blazor 的 C# 代码不会再执行（circuit 已挂起/销毁），
// 「本次识别已中止」只能由前端补，不能靠服务端状态变量。
const OCR_BUSY_ID = "ca-inv-ocr-busy";
const OCR_ELAPSED_ID = "ca-inv-ocr-elapsed";
const OCR_INTERRUPT_ID = "ca-inv-ocr-interrupted";

function markOcrInterrupted() {
    const busy = document.getElementById(OCR_BUSY_ID);
    if (!busy) return;

    if (!document.getElementById(OCR_INTERRUPT_ID)) {
        const notice = document.createElement("div");
        notice.id = OCR_INTERRUPT_ID;
        notice.className = "ca-error";
        notice.setAttribute("role", "alert");
        notice.style.marginTop = "0.35rem";
        notice.style.fontSize = "0.88rem";
        notice.textContent = "连接已断开，本次识别已中止；服务恢复后请重新选择文件再识别。";
        busy.insertAdjacentElement("afterend", notice);
    }

    busy.style.display = "none";
    const elapsed = document.getElementById(OCR_ELAPSED_ID);
    if (elapsed) elapsed.style.display = "none";
}

function clearOcrInterrupted() {
    const notice = document.getElementById(OCR_INTERRUPT_ID);
    if (notice) notice.remove();

    // 恢复显示交给重连后的 C# 状态决定：识别若真的还在跑，忙碌块要能重新出现。
    const busy = document.getElementById(OCR_BUSY_ID);
    if (busy) busy.style.display = "";
    const elapsed = document.getElementById(OCR_ELAPSED_ID);
    if (elapsed) elapsed.style.display = "";
}

function handleReconnectStateChanged(event) {
    if (event.detail.state === "show") {
        markOcrInterrupted();
        reconnectModal.showModal();
    } else if (event.detail.state === "hide") {
        clearOcrInterrupted();
        reconnectModal.close();
    } else if (event.detail.state === "failed") {
        document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
    } else if (event.detail.state === "rejected") {
        location.reload();
    }
}

async function retry() {
    document.removeEventListener("visibilitychange", retryWhenDocumentBecomesVisible);

    try {
        // Reconnect will asynchronously return:
        // - true to mean success
        // - false to mean we reached the server, but it rejected the connection (e.g., unknown circuit ID)
        // - exception to mean we didn't reach the server (this can be sync or async)
        const successful = await Blazor.reconnect();
        if (!successful) {
            // We have been able to reach the server, but the circuit is no longer available.
            // We'll reload the page so the user can continue using the app as quickly as possible.
            const resumeSuccessful = await Blazor.resumeCircuit();
            if (!resumeSuccessful) {
                location.reload();
            } else {
                reconnectModal.close();
            }
        }
    } catch (err) {
        // We got an exception, server is currently unavailable
        document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
    }
}

async function resume() {
    try {
        const successful = await Blazor.resumeCircuit();
        if (!successful) {
            location.reload();
        }
    } catch {
        reconnectModal.classList.replace("components-reconnect-paused", "components-reconnect-resume-failed");
    }
}

async function retryWhenDocumentBecomesVisible() {
    if (document.visibilityState === "visible") {
        await retry();
    }
}
