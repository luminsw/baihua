using Baihua.Contracts.Draw;
using Baihua.Core.Services;
using Baihua.Modules.Family.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services.Studio;

/// <summary>
/// StudioController（/api/studio/*）测试：HTTP 语义层面锁死前后端契约——
/// 参数错误 400、禁用 503、任务不存在 404、上传/结果文件 Content-Type、路径穿越 404。
/// 前端 ApiService.Studio / MCP 工具都按这些状态码分支，改错会直接让页面静默失败。
/// </summary>
public sealed class StudioControllerTests
{
    private static (StudioController Controller, StudioHost Host) Create(Action<ComfyStudioOptions>? configure = null)
    {
        var host = new StudioHost(configure);
        var service = host.CreateService();
        var controller = new StudioController(service, NullLogger<StudioController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (controller, host);
    }

    [Fact]
    public async Task Status_ReturnsOkWithCapabilitiesAndServices()
    {
        var (controller, host) = Create();
        using (host)
        {
            var result = await controller.Status(force: false, CancellationToken.None);

            var ok = Assert.IsType<OkObjectResult>(result.Result);
            var status = Assert.IsType<StudioStatusDto>(ok.Value);
            Assert.Equal(6, status.Capabilities.Count);
            Assert.Equal(4, status.Services.Count);
            Assert.Contains("text2image", status.Services.Keys);
            Assert.Equal(8188, status.Services["text2image"].Port);
            Assert.Equal(8189, status.Services["video"].Port);
            // 视觉端口来自主视觉端点配置（StudioHost 指向 http://127.0.0.1:1）
            Assert.Equal(1, status.Services["vision"].Port);
            Assert.Equal("ovms", status.Services["vision"].Group);
        }
    }

    [Fact]
    public void Generate_ValidRequest_ReturnsSubmitDto()
    {
        var (controller, host) = Create();
        using (host)
        {
            var result = controller.Generate(new StudioGenerateRequest { Kind = "text2image", Prompt = "一只猫" });

            var ok = Assert.IsType<OkObjectResult>(result.Result);
            var submit = Assert.IsType<StudioSubmitDto>(ok.Value);
            Assert.False(string.IsNullOrWhiteSpace(submit.TaskId));
            Assert.Equal(1, submit.Position);
        }
    }

    [Fact]
    public void Generate_InvalidParameters_ReturnsBadRequestWithChineseError()
    {
        var (controller, host) = Create();
        using (host)
        {
            var badKind = controller.Generate(new StudioGenerateRequest { Kind = "video3d", Prompt = "x" });
            var badKindBody = Assert.IsType<BadRequestObjectResult>(badKind.Result);
            Assert.Contains("未知能力", BodyString(badKindBody.Value));

            var missingPrompt = controller.Generate(new StudioGenerateRequest { Kind = "text2image", Prompt = "" });
            var missingPromptBody = Assert.IsType<BadRequestObjectResult>(missingPrompt.Result);
            Assert.Contains("提示词", BodyString(missingPromptBody.Value));

            var missingImage = controller.Generate(new StudioGenerateRequest { Kind = "edit", Prompt = "改成油画" });
            var missingImageBody = Assert.IsType<BadRequestObjectResult>(missingImage.Result);
            Assert.Contains("上传图片", BodyString(missingImageBody.Value));
        }
    }

    /// <summary>工作台禁用时 worker 不消费队列：接口必须回 503 而不是 200（否则任务永远排队）。</summary>
    [Fact]
    public void Generate_WhenDisabled_ReturnsServiceUnavailable()
    {
        var (controller, host) = Create(o => o.Enabled = false);
        using (host)
        {
            var result = controller.Generate(new StudioGenerateRequest { Kind = "text2image", Prompt = "x" });

            var objectResult = Assert.IsType<ObjectResult>(result.Result);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, objectResult.StatusCode);
            Assert.Contains("禁用", BodyString(objectResult.Value));
        }
    }

    [Fact]
    public void GetTask_Missing_ReturnsNotFound()
    {
        var (controller, host) = Create();
        using (host)
        {
            var result = controller.GetTask("nope");

            Assert.IsType<NotFoundObjectResult>(result.Result);
        }
    }

    [Fact]
    public void Upload_InvalidDataUrl_ReturnsBadRequest()
    {
        var (controller, host) = Create();
        using (host)
        {
            var result = controller.Upload(new StudioUploadRequest { Name = "a.png", Data = "not-a-data-url" });

            var bad = Assert.IsType<BadRequestObjectResult>(result.Result);
            Assert.Contains("图片格式无效", BodyString(bad.Value));
        }
    }

    [Fact]
    public void Upload_ThenServe_ReturnsPhysicalFileWithCorrectContentType()
    {
        var (controller, host) = Create();
        using (host)
        {
            var png = controller.Upload(new StudioUploadRequest
            {
                Name = "a.png",
                Data = $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}"
            });
            var pngDto = Assert.IsType<StudioUploadDto>(Assert.IsType<OkObjectResult>(png.Result).Value);

            var served = controller.GetUpload($"{StudioHost.TodayDir()}/{pngDto.Id}");
            var file = Assert.IsType<PhysicalFileResult>(served);
            Assert.Equal("image/png", file.ContentType);
            Assert.Equal(StudioHost.TinyPng().Length, new FileInfo(file.FileName).Length);

            // JPEG 不能落成 .png（否则取回时 Content-Type 与实际字节不符）
            var jpeg = controller.Upload(new StudioUploadRequest
            {
                Name = "b.jpg",
                Data = $"data:image/jpeg;base64,{Convert.ToBase64String(StudioHost.TinyJpeg())}"
            });
            var jpegDto = Assert.IsType<StudioUploadDto>(Assert.IsType<OkObjectResult>(jpeg.Result).Value);
            Assert.EndsWith(".jpg", jpegDto.Id);

            var jpegServed = controller.GetUpload($"{StudioHost.TodayDir()}/{jpegDto.Id}");
            Assert.Equal("image/jpeg", Assert.IsType<PhysicalFileResult>(jpegServed).ContentType);
        }
    }

    [Theory]
    [InlineData("../appsettings.json")]
    [InlineData("2026-01-01/../../secret.png")]
    [InlineData("..")]
    public void GetUpload_And_GetResult_RejectTraversal(string id)
    {
        var (controller, host) = Create();
        using (host)
        {
            // Serve(null) 走 NotFound("")，是带空 body 的 404（避免 <img> 拿到 problem+json）
            Assert.IsType<NotFoundObjectResult>(controller.GetUpload(id));
            Assert.IsType<NotFoundObjectResult>(controller.GetResult(id));
        }
    }

    [Fact]
    public void GetResult_MissingFile_ReturnsNotFound()
    {
        var (controller, host) = Create();
        using (host)
        {
            Assert.IsType<NotFoundObjectResult>(controller.GetResult($"{StudioHost.TodayDir()}/missing.png"));
        }
    }

    [Fact]
    public void Gallery_ReturnsItemsWrapper_PresetsReturnsDictionary()
    {
        var (controller, host) = Create();
        using (host)
        {
            var gallery = Assert.IsType<OkObjectResult>(controller.Gallery().Result);
            Assert.Contains("items", BodyString(gallery.Value));

            var presets = Assert.IsType<OkObjectResult>(controller.Presets().Result);
            var dict = Assert.IsAssignableFrom<IReadOnlyDictionary<string, StudioPresetCapabilityDto>>(presets.Value);
            Assert.True(dict.ContainsKey("edit"));
            Assert.True(dict["edit"].Groups.Count > 0);
        }
    }

    [Fact]
    public void DeleteGalleryItem_ExistingAndMissing_ReturnsOkAndNotFound()
    {
        var (controller, host) = Create();
        using (host)
        {
            var item = new StudioGalleryItemDto
            {
                Id = "t1", Kind = "vision", Label = "图生文", Prompt = "看图", Created = "2026-11-30 22:00:00",
                Result = new StudioResultDto { Type = "text", Text = "一只猫" }
            };
            File.WriteAllText(Path.Combine(host.DataDir, "manifest.json"),
                System.Text.Json.JsonSerializer.Serialize(new List<StudioGalleryItemDto> { item },
                    System.Text.Json.JsonSerializerOptions.Web));
            var svc = host.CreateService();
            var controller2 = new StudioController(svc, NullLogger<StudioController>.Instance);

            Assert.IsType<OkObjectResult>(controller2.DeleteGalleryItem("t1"));
            Assert.IsType<NotFoundObjectResult>(controller2.DeleteGalleryItem("t1"));
        }
    }

    [Fact]
    public async Task StartStop_UnknownService_ReturnsBadRequest()
    {
        var (controller, host) = Create();
        using (host)
        {
            var start = await controller.StartService("gpu2", CancellationToken.None);
            Assert.Contains("未知服务", BodyString(Assert.IsType<BadRequestObjectResult>(start.Result).Value));

            var stop = await controller.StopService("gpu2", CancellationToken.None);
            Assert.Contains("未知服务", BodyString(Assert.IsType<BadRequestObjectResult>(stop.Result).Value));
        }
    }

    [Fact]
    public async Task Start_WithoutConfiguredScript_ReturnsServerErrorWithReason()
    {
        var (controller, host) = Create(o => o.StartOvScript = "");
        using (host)
        {
            var result = await controller.StartService("text2image", CancellationToken.None);

            var objectResult = Assert.IsType<ObjectResult>(result.Result);
            Assert.Equal(StatusCodes.Status500InternalServerError, objectResult.StatusCode);
            Assert.Contains("StartOvScript", BodyString(objectResult.Value));
        }
    }

    [Fact]
    public void Folder_ReturnsExistingPath_AndRejectsMissing()
    {
        var (controller, host) = Create();
        using (host)
        {
            var ok = Assert.IsType<OkObjectResult>(controller.Folder(null));
            var path = ok.Value!.GetType().GetProperty("path")?.GetValue(ok.Value) as string;
            Assert.False(string.IsNullOrWhiteSpace(path));
            Assert.True(Directory.Exists(path), $"返回的目录应存在：{path}");

            // 不存在的目录：404（不会真的去弹文件管理器）
            Assert.IsType<NotFoundObjectResult>(controller.Folder("1999-01-01"));
            var open = controller.OpenFolder(new StudioOpenFolderRequest { Path = "1999-01-01" });
            Assert.IsType<NotFoundObjectResult>(open);
        }
    }

    [Fact]
    public void DeleteUpload_ExistingAndMissing_ReturnsOk()
    {
        var (controller, host) = Create();
        using (host)
        {
            var svc = host.CreateService();
            var controller2 = new StudioController(svc, NullLogger<StudioController>.Instance);
            var upload = svc.SaveUpload("a.png", $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");

            static bool OkOf(object? value) =>
                value?.GetType().GetProperty("ok")?.GetValue(value) is bool b && b;

            var ok = Assert.IsType<OkObjectResult>(controller2.DeleteUpload(upload.Id));
            Assert.True(OkOf(ok.Value));

            // 再删一次：文件已不存在，返回 ok=false 而不是报错
            var again = Assert.IsType<OkObjectResult>(controller2.DeleteUpload(upload.Id));
            Assert.False(OkOf(again.Value));
        }
    }

    [Fact]
    public async Task Translate_EmptyPrompt_Returns400_AndUnavailableReturns502()
    {
        var (controller, host) = Create();
        using (host)
        {
            Assert.IsType<BadRequestObjectResult>(
                await controller.Translate(new StudioTranslateRequest { Prompt = "  " }, CancellationToken.None));

            // 测试环境没有线上 AI、也没有 OVMS：翻译不可用要明确 502，而不是静默返回空
            var unavailable = await controller.Translate(
                new StudioTranslateRequest { Prompt = "改成水彩画" }, CancellationToken.None);
            Assert.IsType<ObjectResult>(unavailable);
            Assert.Equal(502, ((ObjectResult)unavailable).StatusCode);
        }
    }

    private static string BodyString(object? value)
    {
        if (value == null) return "";
        if (value is string s) return s;

        // 控制器统一返回匿名对象 { error = "..." }；用反射取 error，避免 JSON 转义后中文变成 \uXXXX
        var prop = value.GetType().GetProperty("error");
        return prop?.GetValue(value) as string ?? value.ToString() ?? "";
    }
}
