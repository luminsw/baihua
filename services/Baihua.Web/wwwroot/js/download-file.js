// 触发浏览器文件下载
window.downloadFile = function (fileName, dataUrl) {
    const link = document.createElement('a');
    link.href = dataUrl;
    link.download = fileName;
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
};

// 用 Blob + object URL 下载（base64 传入，避免把大文件塞进 data: URL）
// data: URL 有长度上限，账本导出到几百 KB 以上就会静默截断或直接失败；blob 没有这个限制，
// 且 object URL 指向的是浏览器自己的二进制缓冲，不用再拼一份转义字符串。
window.downloadBlob = function (fileName, base64, mimeType) {
    const binary = atob(base64);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
    const blob = new Blob([bytes], { type: mimeType || 'application/octet-stream' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = fileName;
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
    // 立刻释放：点击后浏览器已接管该 blob，延迟释放反而会占着内存
    URL.revokeObjectURL(url);
};

// 创建 Blob object URL（供发票原件在线预览，如 PDF iframe），用完调用 revokeBlobUrl 释放
window.createBlobUrl = function (base64, mimeType) {
    const binary = atob(base64);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
    const blob = new Blob([bytes], { type: mimeType || 'application/octet-stream' });
    return URL.createObjectURL(blob);
};

window.revokeBlobUrl = function (url) {
    if (url) URL.revokeObjectURL(url);
};
