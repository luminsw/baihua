namespace Baihua.Contracts.Draw;

/// <summary>
/// 生成工作室图片上传的传输约定：WebUI 与 MCP 工具都必须把图片编码成
/// <c>data:image/&lt;mime&gt;;base64,&lt;payload&gt;</c> 交给 POST /api/studio/upload。
///
/// 服务端按 data URL 的 mime 决定落盘扩展名，因此编码端**不能**一律写 image/png：
/// 那样 JPEG/GIF 会被存成 .png，取回时 Content-Type 与实际字节不符，浏览器/模型都可能拒绝。
/// 这里集中一处 MIME 推断，避免每个调用方各写一份（曾经就漏写过）。
/// </summary>
public static class StudioMedia
{
    /// <summary>工作台允许上传的图片扩展名（与 /api/studio/upload 的落盘映射一致）。</summary>
    public static readonly IReadOnlyList<string> SupportedImageExtensions = new[] { ".png", ".jpg", ".jpeg", ".webp", ".gif" };

    /// <summary>按扩展名推断 MIME；未知扩展名按 PNG 处理（服务端也会落成 .png）。</summary>
    public static string MimeFromFileName(string? fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => "image/png"
        };
    }

    /// <summary>按 data URL 的 MIME 推断落盘扩展名（服务端 SaveUpload 与编码端共用）。</summary>
    public static string ExtensionFromMime(string? mime) => mime?.Trim().ToLowerInvariant() switch
    {
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        _ => ".png"
    };

    /// <summary>把图片字节编码成带正确 MIME 的 data URL。</summary>
    public static string BuildDataUrl(byte[] bytes, string? fileName = null)
        => $"data:{MimeFromFileName(fileName)};base64,{Convert.ToBase64String(bytes)}";

    /// <summary>扩展名是否受支持（大小写不敏感，含前导点）。</summary>
    public static bool IsSupportedImageExtension(string? fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        return SupportedImageExtensions.Contains(ext);
    }

    /// <summary>
    /// WebUI 同源媒体代理可转发的相对路径：<c>uploads/...</c> 或 <c>results/...</c>。
    ///
    /// 背景：页面在 5177 渲染，而 /api/studio/* 媒体由 8788 提供，页面里的
    /// <c>&lt;img src="/api/studio/results/...&gt;</c> 会打到 5177 得到 404（破图）。
    /// WebUI 因此把该前缀按白名单转发到后端；这里集中判定，拒绝其它前缀与路径穿越。
    /// </summary>
    public static bool IsServableMediaPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        var normalized = path.Replace('\\', '/').TrimStart('/');
        var parts = normalized.Split('/');
        if (parts.Length is < 2 or > 3) return false;
        if (parts[0] is not ("uploads" or "results")) return false;

        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0 || part == "." || part == "..") return false;
            if (part.Contains("..", StringComparison.Ordinal) ||
                part.Contains(':') || part.Contains('\\') || part.Contains('\0'))
                return false;
        }

        return true;
    }

    /// <summary>按文件扩展名给出 Content-Type（后端响应没带时兜底）。</summary>
    public static string ContentTypeFromPath(string? path) =>
        System.IO.Path.GetExtension(path ?? string.Empty).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            _ => "application/octet-stream"
        };
}
