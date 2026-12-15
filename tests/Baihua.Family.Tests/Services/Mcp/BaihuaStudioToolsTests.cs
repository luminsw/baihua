using System.Text.Json;
using Baihua.Core.Services;
using Baihua.Family.Tests.Services.Studio;
using Baihua.Modules.Family.Services.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Baihua.Family.Tests.Services.Mcp;

/// <summary>
/// BaihuaStudioTools（六模态生成工作台 MCP 工具）测试：
/// ① 未知能力 / 缺提示词 / 缺图片等参数校验走 ok=false，不向 MCP 调用方抛异常
/// ② Generate 只提交返回 task_id，QueryTask 能查到 queued 任务
/// ③ 本地图片路径读取成上传 ID 后随任务保存
/// ④ Presets / Gallery / QueryTask(不存在) 的正常降级
/// </summary>
public sealed class BaihuaStudioToolsTests : IDisposable
{
    private readonly string _dataDir;
    private readonly ComfyStudioService _studio;
    private readonly BaihuaStudioTools _tools;

    public BaihuaStudioToolsTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "StudioTools_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);

        var repoRoot = FindRepoRoot();
        var options = Options.Create(new ComfyStudioOptions
        {
            Enabled = true,
            DataDirectory = _dataDir,
            ResourceDirectory = Path.Combine(repoRoot, "services", "Baihua.Core", "ComfyStudio"),
            // 指向不存在的脚本：测试里绝不允许真的拉起 ComfyUI / bh
            StartOvScript = Path.Combine(_dataDir, "no-such-ov.ps1"),
            StartMainScript = Path.Combine(_dataDir, "no-such-main.ps1"),
            BhScript = Path.Combine(_dataDir, "no-such-bh.ps1"),
            OvmsUrl = "http://127.0.0.1:1",
            MlxVisionUrl = ""
        });

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());

        var comfy = new ComfyStudioComfyClient(factory.Object, NullLogger<ComfyStudioComfyClient>.Instance, options);
        var vision = new ComfyStudioVisionClient(factory.Object, NullLogger<ComfyStudioVisionClient>.Instance, options);
        var workflows = new ComfyStudioWorkflows(NullLogger<ComfyStudioWorkflows>.Instance, options);
        var noopArtworks = new Moq.Mock<Baihua.Core.Modules.IComfyArtworkStore>();
        noopArtworks.Setup(x => x.CreateAsync(It.IsAny<Baihua.Contracts.Ai.SaveAiComfyArtworkRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Baihua.Contracts.Ai.AiComfyArtworkDto());
        var translator = new ComfyStudioPromptTranslator(factory.Object, NullLogger<ComfyStudioPromptTranslator>.Instance, options, aiConfig: null);
        _studio = new ComfyStudioService(options, NullLogger<ComfyStudioService>.Instance, comfy, vision, workflows, noopArtworks.Object, translator);
        _tools = new BaihuaStudioTools(_studio, options);
    }



    [Fact]
    public void Generate_UnknownKind_ReturnsOkFalse()
    {
        var json = _tools.Generate("not-a-kind", "test");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("未知能力", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void Generate_MissingPrompt_ReturnsOkFalse()
    {
        var json = _tools.Generate("text2image", "   ");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("提示词", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void Generate_MissingImage_ReturnsOkFalse()
    {
        var json = _tools.Generate("edit", "改成油画");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("上传图片", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void Generate_BadImagePath_ReturnsOkFalse()
    {
        var json = _tools.Generate("vision", "这是什么？", image_paths: "/no/such/image.png");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("不存在", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void Generate_And_QueryTask_RoundTrip()
    {
        var submitted = JsonDocument.Parse(_tools.Generate("text2image", "一只猫", size: "512")).RootElement;
        Assert.True(submitted.GetProperty("ok").GetBoolean());
        var taskId = submitted.GetProperty("task_id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(taskId));

        var queried = JsonDocument.Parse(_tools.QueryTask(taskId!)).RootElement;
        Assert.True(queried.GetProperty("ok").GetBoolean());
        var task = queried.GetProperty("task");
        Assert.Equal(taskId, task.GetProperty("id").GetString());
        Assert.Equal("text2image", task.GetProperty("kind").GetString());
        // error_code 字段必须存在（客户端按类别处理 OOM/超时，不靠解析文本）
        Assert.True(task.TryGetProperty("error_code", out _));
    }

    [Fact]
    public void QueryTask_NotFound_ReturnsOkFalse()
    {
        var json = _tools.QueryTask("missing-id");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void Presets_And_Gallery_ReturnOk()
    {
        using var presets = JsonDocument.Parse(_tools.Presets());
        Assert.True(presets.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(presets.RootElement.GetProperty("presets").TryGetProperty("edit", out _));

        using var gallery = JsonDocument.Parse(_tools.Gallery());
        Assert.True(gallery.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(JsonValueKind.Array, gallery.RootElement.GetProperty("items").ValueKind);
    }

    [Fact]
    public async Task ServiceAction_UnknownAction_ReturnsOkFalse()
    {
        var json = await _tools.ServiceAction("text2image", "explode");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void Generate_Text2Image_WithImagePaths_ReturnsOkFalse()
    {
        var image = WriteTempImage("photo.png", StudioHost.TinyPng());

        var json = _tools.Generate("text2image", "一只猫", image_paths: image);
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("最多上传 0 张", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void Generate_UnsupportedImageExtension_ReturnsOkFalse()
    {
        var image = WriteTempImage("scan.bmp", [1, 2, 3, 4]);

        var json = _tools.Generate("vision", "这是什么？", image_paths: image);
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("不支持的图片格式", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void Generate_Video2Text_RequiresSixFrames()
    {
        var paths = string.Join(",", Enumerable.Range(0, 3)
            .Select(i => WriteTempImage($"frame{i}.png", StudioHost.TinyPng())));

        var json = _tools.Generate("video2text", "描述视频", image_paths: paths);
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("请上传 6 张", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void Generate_Vision_WithJpegPath_AcceptsAndQueues()
    {
        // JPEG 路径经 StudioMedia 编码成 data:image/jpeg;base64,...，服务端落成 .jpg
        var image = WriteTempImage("photo.jpg", StudioHost.TinyJpeg());

        var json = _tools.Generate("vision", "这是什么？", image_paths: image);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("task_id").GetString()));

        var uploads = Directory.EnumerateFiles(Path.Combine(_dataDir, "uploads"), "*.jpg", SearchOption.AllDirectories).ToList();
        Assert.Single(uploads);
    }

    [Fact]
    public void Generate_Edit_AcceptsTwoImagePaths()
    {
        var a = WriteTempImage("a.png", StudioHost.TinyPng());
        var b = WriteTempImage("b.png", StudioHost.TinyPng());

        var json = _tools.Generate("edit", "把两张图合成一张合影", image_paths: $"{a},{b}");
        using var doc = JsonDocument.Parse(json);
        var ok = doc.RootElement.GetProperty("ok").GetBoolean();
        var error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
        Assert.True(ok, error);
    }

    private string WriteTempImage(string name, byte[] bytes)
    {
        var dir = Path.Combine(_dataDir, "inputs");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "services", "Baihua.Core")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }
}
