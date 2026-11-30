using System.Text.Json;
using Baihua.Contracts.Ai;
using Baihua.Contracts.Draw;
using Baihua.Modules.Family.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services.Studio;

/// <summary>
/// 生成工作室的共享上传契约（StudioMedia）与历史记录取文件地址（/api/comfy/history）。
///
/// 背景：WebUI 与 MCP 工具各自拼 data URL，曾经两边都写死 image/png，
/// JPEG/GIF 被存成 .png；工作室产物写进共享 ComfyArtworks 历史后，
/// 历史接口仍按 ComfyUI output 目录拼 URL，导致缩略图 404。
/// </summary>
public sealed class StudioMediaAndHistoryTests
{
    [Theory]
    [InlineData("a.png", "image/png")]
    [InlineData("a.PNG", "image/png")]
    [InlineData("a.jpg", "image/jpeg")]
    [InlineData("a.jpeg", "image/jpeg")]
    [InlineData("a.webp", "image/webp")]
    [InlineData("a.gif", "image/gif")]
    [InlineData("a.bmp", "image/png")]
    [InlineData("noext", "image/png")]
    [InlineData(null, "image/png")]
    public void MimeFromFileName_MapsExtensions(string? name, string expected)
    {
        Assert.Equal(expected, StudioMedia.MimeFromFileName(name));
    }

    [Theory]
    [InlineData("image/png", ".png")]
    [InlineData("image/jpeg", ".jpg")]
    [InlineData("IMAGE/JPEG", ".jpg")]
    [InlineData("image/webp", ".webp")]
    [InlineData("image/gif", ".gif")]
    [InlineData("image/heic", ".png")]
    [InlineData(null, ".png")]
    public void ExtensionFromMime_MapsMime(string? mime, string expected)
    {
        Assert.Equal(expected, StudioMedia.ExtensionFromMime(mime));
    }

    [Fact]
    public void BuildDataUrl_ProducesRoundTrippablePayload()
    {
        var bytes = StudioHost.TinyJpeg();

        var dataUrl = StudioMedia.BuildDataUrl(bytes, "photo.JPG");

        Assert.StartsWith("data:image/jpeg;base64,", dataUrl);
        var payload = dataUrl["data:image/jpeg;base64,".Length..];
        Assert.Equal(bytes, Convert.FromBase64String(payload));
    }

    [Theory]
    [InlineData("a.png", true)]
    [InlineData("a.JPEG", true)]
    [InlineData("a.webp", true)]
    [InlineData("a.gif", true)]
    [InlineData("a.bmp", false)]
    [InlineData("a", false)]
    public void IsSupportedImageExtension_MatchesUploadAllowList(string name, bool expected)
    {
        Assert.Equal(expected, StudioMedia.IsSupportedImageExtension(name));
    }

    [Theory]
    [InlineData("uploads/2026-11-30/abc.png", true)]
    [InlineData("results/2026-11-30/abc.mp4", true)]
    [InlineData("uploads/flat.png", true)]
    [InlineData("/uploads/2026-11-30/abc.png", true)]
    [InlineData("uploads/2026-11-30/../appsettings.json", false)]
    [InlineData("results/../../etc/passwd", false)]
    [InlineData("results/2026-11-30/", false)]
    [InlineData("results/", false)]
    [InlineData("appsettings.json", false)]
    [InlineData("uploads", false)]
    [InlineData("gallery/2026-11-30/a.png", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsServableMediaPath_OnlyAllowsUploadsAndResults(string? path, bool expected)
    {
        Assert.Equal(expected, StudioMedia.IsServableMediaPath(path));
    }

    [Theory]
    [InlineData("a.png", "image/png")]
    [InlineData("a.JPG", "image/jpeg")]
    [InlineData("a.jpeg", "image/jpeg")]
    [InlineData("a.webp", "image/webp")]
    [InlineData("a.gif", "image/gif")]
    [InlineData("a.mp4", "video/mp4")]
    [InlineData("a.webm", "video/webm")]
    [InlineData("a.bin", "application/octet-stream")]
    public void ContentTypeFromPath_MapsExtensions(string path, string expected)
    {
        Assert.Equal(expected, StudioMedia.ContentTypeFromPath(path));
    }

    // ---------------- /api/comfy/history 的取文件地址 ----------------

    [Fact]
    public async Task ArtworkHistory_StudioRecords_PointAtStudioResultsEndpoint()
    {
        var store = new RecordingArtworkStore();
        await store.CreateAsync(new SaveAiComfyArtworkRequest
        {
            Kind = "edit",
            Prompt = "改成油画",
            Model = "studio:edit",
            FileName = "abc123.png",
            Subfolder = "2026-11-30",
            FileType = "image",
            IsSuccess = true
        });
        await store.CreateAsync(new SaveAiComfyArtworkRequest
        {
            Kind = "text2image",
            Prompt = "legacy draw",
            Model = "sdxl-base",
            FileName = "comfy_00001_.png",
            Subfolder = "",
            FileType = "output",
            IsSuccess = true
        });

        var controller = new ComfyController(null!, store, NullLogger<ComfyController>.Instance);
        var result = await controller.History(50, null, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value, JsonSerializerOptions.Web));
        var urls = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("url").GetString()).ToList();

        Assert.Contains("/api/studio/results/2026-11-30/abc123.png", urls);
        Assert.Contains("/api/comfy/file?filename=comfy_00001_.png&subfolder=", urls);
    }
}
