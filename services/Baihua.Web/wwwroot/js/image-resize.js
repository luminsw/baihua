// 发票 OCR 的图片归一化。
// 手机拍的原图常是 3000×4000，直接送给本机视觉模型会因显存不足失败
// （OVMS 报 Exceeded max size of memory object allocation），
// 而这类失败在上层会被归因成「本机 AI 没有响应」，用户以为服务挂了。
// 这里在送识别前把长边压到 maxEdge：原件仍按用户选的原样保存，只有送模型的那份被压缩。
window.bhResizeImageFromStream = async function (streamRef, maxEdge) {
    const buf = await streamRef.arrayBuffer();
    const url = URL.createObjectURL(new Blob([buf]));
    try {
        const img = new Image();
        img.src = url;
        await img.decode();
        const longEdge = Math.max(img.naturalWidth, img.naturalHeight);
        if (!longEdge || longEdge <= maxEdge) {
            return { base64: null, width: img.naturalWidth, height: img.naturalHeight, resized: false };
        }
        const scale = maxEdge / longEdge;
        const w = Math.max(1, Math.round(img.naturalWidth * scale));
        const h = Math.max(1, Math.round(img.naturalHeight * scale));
        const canvas = document.createElement('canvas');
        canvas.width = w;
        canvas.height = h;
        const ctx = canvas.getContext('2d');
        ctx.imageSmoothingEnabled = true;
        ctx.imageSmoothingQuality = 'high';
        ctx.drawImage(img, 0, 0, w, h);
        const dataUrl = canvas.toDataURL('image/png');
        return { base64: dataUrl.substring(dataUrl.indexOf(',') + 1), width: w, height: h, resized: true };
    } finally {
        URL.revokeObjectURL(url);
    }
};
