using System.Text.Json;
using Baihua.Contracts.Draw;
using Baihua.Core.Services;
using Xunit;

namespace Baihua.Family.Tests.Services.Studio;

/// <summary>
/// 六模态生成工作台核心服务（ComfyStudioService）测试：
/// ① 提交校验（能力、提示词、图片张数、禁用态）
/// ② 上传落盘与按 MIME 定后缀、路径穿越防护
/// ③ 历史清单（manifest）加载与 MaxResults 上限
/// ④ 过期文件清理（RetentionDays）
/// ⑤ worker 真实链路：提交→探测→上传→提交 ComfyUI→轮询→取文件→落盘→写历史/画廊
/// ⑥ 失败路径：服务未就绪、ComfyUI 报错、无输出、超时
/// </summary>
public sealed class ComfyStudioServiceTests
{
    // ---------------- 能力定义 ----------------

    [Fact]
    public void Capabilities_ExposeSixKinds_WithExpectedResultTypesAndServices()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        Assert.Equal(6, svc.Capabilities.Count);
        Assert.Equal(
            new[] { "text2image", "edit", "t2v", "i2v", "vision", "video2text" },
            svc.Capabilities.Select(c => c.Kind).ToArray());

        var byKind = svc.Capabilities.ToDictionary(c => c.Kind);
        Assert.Equal("image", byKind["text2image"].Result);
        Assert.Equal("image", byKind["edit"].Result);
        Assert.Equal("video", byKind["t2v"].Result);
        Assert.Equal("video", byKind["i2v"].Result);
        Assert.Equal("text", byKind["vision"].Result);
        Assert.Equal("text", byKind["video2text"].Result);

        Assert.Equal("text2image", byKind["text2image"].Service);
        Assert.Equal("edit", byKind["edit"].Service);
        Assert.Equal("video", byKind["t2v"].Service);
        Assert.Equal("video", byKind["i2v"].Service);
        Assert.Equal("vision", byKind["vision"].Service);
        Assert.Equal("vision", byKind["video2text"].Service);

        // 多图能力固定 6 帧，单图能力 NeedsImage
        Assert.Equal(6, byKind["video2text"].MultiImage);
        Assert.True(byKind["i2v"].NeedsImage);
        Assert.False(byKind["t2v"].NeedsImage);
    }

    // ---------------- 提交校验 ----------------

    [Fact]
    public void Submit_UnknownKind_Throws()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var ex = Assert.Throws<ArgumentException>(() =>
            svc.Submit(new StudioGenerateRequest { Kind = "video3d", Prompt = "x" }));
        Assert.Contains("未知能力", ex.Message);
    }

    [Theory]
    [InlineData("text2image")]
    [InlineData("edit")]
    [InlineData("t2v")]
    [InlineData("i2v")]
    public void Submit_ImageKinds_RequirePrompt(string kind)
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var ex = Assert.Throws<ArgumentException>(() =>
            svc.Submit(new StudioGenerateRequest { Kind = kind, Prompt = "   " }));
        Assert.Contains("提示词", ex.Message);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("i2v")]
    [InlineData("vision")]
    [InlineData("video2text")]
    public void Submit_ImageKinds_RequireAtLeastOneImage(string kind)
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var ex = Assert.Throws<ArgumentException>(() =>
            svc.Submit(new StudioGenerateRequest { Kind = kind, Prompt = "描述" }));
        Assert.Contains("上传图片", ex.Message);
    }

    [Fact]
    public void Submit_Text2Image_RejectsImages()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var ex = Assert.Throws<ArgumentException>(() => svc.Submit(new StudioGenerateRequest
        {
            Kind = "text2image",
            Prompt = "一只猫",
            Images = { "a.png" }
        }));
        Assert.Contains("最多上传 0 张", ex.Message);
    }

    [Fact]
    public void Submit_Vision_AcceptsBlankPrompt_AndAtMostOneImage()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        // 视觉类允许空问题（后端用默认提示词）
        var ok = svc.Submit(new StudioGenerateRequest { Kind = "vision", Prompt = "", Images = { "a.png" } });
        Assert.False(string.IsNullOrWhiteSpace(ok.TaskId));

        var ex = Assert.Throws<ArgumentException>(() => svc.Submit(new StudioGenerateRequest
        {
            Kind = "vision",
            Prompt = "看图",
            Images = { "a.png", "b.png" }
        }));
        Assert.Contains("最多上传 1 张", ex.Message);
    }

    [Fact]
    public void Submit_Video2Text_RequiresExactlySixFrames()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var few = Assert.Throws<ArgumentException>(() => svc.Submit(new StudioGenerateRequest
        {
            Kind = "video2text",
            Prompt = "总结视频",
            Images = { "1.png", "2.png", "3.png", "4.png", "5.png" }
        }));
        Assert.Contains("请上传 6 张", few.Message);

        var many = Assert.Throws<ArgumentException>(() => svc.Submit(new StudioGenerateRequest
        {
            Kind = "video2text",
            Prompt = "总结视频",
            Images = { "1.png", "2.png", "3.png", "4.png", "5.png", "6.png", "7.png" }
        }));
        Assert.Contains("最多上传 6 张", many.Message);

        var ok = svc.Submit(new StudioGenerateRequest
        {
            Kind = "video2text",
            Prompt = "总结视频",
            Images = { "1.png", "2.png", "3.png", "4.png", "5.png", "6.png" }
        });
        Assert.Equal(1, ok.Position);
    }

    [Fact]
    public void Submit_ReturnsIncreasingQueuePositions()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var first = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "一" });
        var second = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "二" });

        Assert.Equal(1, first.Position);
        Assert.Equal(2, second.Position);
        Assert.NotEqual(first.TaskId, second.TaskId);
        Assert.Equal("queued", svc.GetTask(first.TaskId)!.Status);
    }

    /// <summary>
    /// 工作台禁用（ComfyStudio:Enabled=false）时 worker 不会启动，若仍接收提交，
    /// 任务会永远停在"排队中"——必须在提交处直接拒绝。
    /// </summary>
    [Fact]
    public void Submit_WhenDisabled_IsRejected()
    {
        using var host = new StudioHost(o => o.Enabled = false);
        var svc = host.CreateService();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "x" }));
        Assert.Contains("禁用", ex.Message);
    }

    [Fact]
    public void GetTask_UnknownId_ReturnsNull()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        Assert.Null(svc.GetTask("nope"));
    }

    // ---------------- 上传与文件取回 ----------------

    [Theory]
    [InlineData("image/png", ".png")]
    [InlineData("image/jpeg", ".jpg")]
    [InlineData("image/webp", ".webp")]
    [InlineData("image/gif", ".gif")]
    [InlineData("image/bmp", ".png")]
    public void SaveUpload_UsesExtensionFromMime(string mime, string expectedExt)
    {
        using var host = new StudioHost();
        var svc = host.CreateService();
        var bytes = StudioHost.TinyPng();

        var dto = svc.SaveUpload("photo.bin", $"data:{mime};base64,{Convert.ToBase64String(bytes)}");

        Assert.EndsWith(expectedExt, dto.Id);
        Assert.Equal(bytes.Length, dto.Size);
        Assert.Equal($"/api/studio/uploads/{StudioHost.TodayDir()}/{dto.Id}", dto.Url);

        var file = svc.GetUploadFile($"{StudioHost.TodayDir()}/{dto.Id}");
        Assert.NotNull(file);
        Assert.Equal(bytes, File.ReadAllBytes(file!.FullName));

        // 任务里只裸存文件名，靠日期目录回查
        Assert.NotNull(svc.GetUploadFile(dto.Id));
    }

    [Theory]
    [InlineData("not-a-data-url")]
    [InlineData("data:text/plain;base64,aGVsbG8=")]
    [InlineData("data:image/png;base64,")]
    public void SaveUpload_InvalidPayload_Throws(string payload)
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var ex = Assert.Throws<ArgumentException>(() => svc.SaveUpload("x.png", payload));
        Assert.Contains("图片格式无效", ex.Message);
    }

    [Theory]
    [InlineData("../appsettings.json")]
    [InlineData("..")]
    [InlineData("..\\appsettings.json")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("2026-01-01/../../secret.png")]
    [InlineData("2026-01-01/..\\secret.png")]
    [InlineData("2026-01-01/")]
    [InlineData("")]
    public void FileLookup_RejectsPathTraversal(string name)
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        Assert.Null(svc.GetUploadFile(name));
        Assert.Null(svc.GetResultFile(name));
    }

    [Fact]
    public void GetResultFile_SupportsDatedLayoutAndLegacyFlatLayout()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var datedDir = Path.Combine(host.ResultsDir, StudioHost.TodayDir());
        Directory.CreateDirectory(datedDir);
        File.WriteAllBytes(Path.Combine(datedDir, "a.png"), StudioHost.TinyPng());
        File.WriteAllBytes(Path.Combine(host.ResultsDir, "legacy.png"), StudioHost.TinyPng());

        Assert.NotNull(svc.GetResultFile($"{StudioHost.TodayDir()}/a.png"));
        Assert.NotNull(svc.GetResultFile("legacy.png"));
        Assert.Null(svc.GetResultFile($"{StudioHost.TodayDir()}/missing.png"));
    }

    // ---------------- 历史清单 ----------------

    [Fact]
    public void Gallery_LoadsManifestFromPreviousRun()
    {
        using var host = new StudioHost();
        var items = Enumerable.Range(0, 3).Select(i => new StudioGalleryItemDto
        {
            Id = $"t{i}",
            Kind = "text2image",
            Label = "文生图",
            Prompt = $"p{i}",
            Created = "2026-01-01 00:00:00",
            Result = new StudioResultDto { Type = "image", Url = $"/api/studio/results/2026-01-01/{i}.png" }
        }).ToList();
        File.WriteAllText(Path.Combine(host.DataDir, "manifest.json"),
            JsonSerializer.Serialize(items, JsonSerializerOptions.Web));

        var svc = host.CreateService();

        var gallery = svc.GetGallery();
        Assert.Equal(3, gallery.Count);
        Assert.Equal("t0", gallery[0].Id);
        Assert.Equal("/api/studio/results/2026-01-01/0.png", gallery[0].Result!.Url);
    }

    /// <summary>MaxResults 配置项此前被写死的 60 覆盖，配置形同虚设。</summary>
    [Fact]
    public void Gallery_RespectsMaxResultsOption()
    {
        using var host = new StudioHost(o => o.MaxResults = 2);
        var items = Enumerable.Range(0, 5).Select(i => new StudioGalleryItemDto
        {
            Id = $"t{i}", Kind = "vision", Label = "图生文", Prompt = $"p{i}",
            Result = new StudioResultDto { Type = "text", Text = "ok" }
        }).ToList();
        File.WriteAllText(Path.Combine(host.DataDir, "manifest.json"),
            JsonSerializer.Serialize(items, JsonSerializerOptions.Web));

        var svc = host.CreateService();

        Assert.Equal(2, svc.GetGallery().Count);
    }

    [Fact]
    public void Gallery_WithoutManifest_IsEmpty()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        Assert.Empty(svc.GetGallery());
    }

    [Fact]
    public void Gallery_CorruptManifest_DegradesToEmpty()
    {
        using var host = new StudioHost();
        File.WriteAllText(Path.Combine(host.DataDir, "manifest.json"), "{ not json");

        var svc = host.CreateService();

        Assert.Empty(svc.GetGallery());
    }

    // ---------------- 过期清理 ----------------

    [Fact]
    public void Retention_RemovesExpiredFilesAndEmptyDateDirs()
    {
        using var host = new StudioHost(o => o.RetentionDays = 30);

        var oldDir = Path.Combine(host.ResultsDir, "2020-01-01");
        Directory.CreateDirectory(oldDir);
        var oldFile = Path.Combine(oldDir, "old.png");
        File.WriteAllBytes(oldFile, [1, 2, 3]);
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-40));

        var newDir = Path.Combine(host.UploadsDir, StudioHost.TodayDir());
        Directory.CreateDirectory(newDir);
        var newFile = Path.Combine(newDir, "new.png");
        File.WriteAllBytes(newFile, [1, 2, 3]);

        host.CreateService(); // 构造时清理一次

        Assert.False(File.Exists(oldFile));
        Assert.False(Directory.Exists(oldDir));
        Assert.True(File.Exists(newFile));
    }

    [Fact]
    public void Retention_Zero_KeepsEverything()
    {
        using var host = new StudioHost(o => o.RetentionDays = 0);

        var oldDir = Path.Combine(host.ResultsDir, "2020-01-01");
        Directory.CreateDirectory(oldDir);
        var oldFile = Path.Combine(oldDir, "old.png");
        File.WriteAllBytes(oldFile, [1]);
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-400));

        host.CreateService();

        Assert.True(File.Exists(oldFile));
    }

    // ---------------- worker 真实链路 ----------------

    [Fact]
    public async Task Worker_Text2Image_SavesResult_GalleryAndHistory()
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "out_00001_.png")
        };
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "一只戴墨镜的柴犬", Size = "512", EnhancePrompt = false });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status);

            var result = task.Result!;
            Assert.Equal("image", result.Type);
            var file = Assert.Single(result.Files);
            Assert.EndsWith(".png", file.Name);
            Assert.Equal("out_00001_.png", file.Source);
            Assert.Equal($"/api/studio/results/{StudioHost.TodayDir()}/{file.Name}", file.Url);
            Assert.Equal(file.Url, result.Url);

            var onDisk = Path.Combine(host.ResultsDir, StudioHost.TodayDir(), file.Name);
            Assert.True(File.Exists(onDisk));
            Assert.Equal(comfy.FileBytes, await File.ReadAllBytesAsync(onDisk));
            Assert.NotNull(svc.GetResultFile($"{StudioHost.TodayDir()}/{file.Name}"));

            // 共享历史：FileName + Subfolder 必须能拼回 /api/studio/results/{id}
            await WaitForArtworksAsync(host, 1);
            var record = Assert.Single(host.Artworks.Saved);
            Assert.Equal("text2image", record.Kind);
            Assert.Equal("studio:text2image", record.Model);
            Assert.Equal(file.Name, record.FileName);
            Assert.Equal(StudioHost.TodayDir(), record.Subfolder);
            Assert.True(record.IsSuccess);

            var gallery = Assert.Single(svc.GetGallery());
            Assert.Equal(file.Url, gallery.Result!.Url);
            Assert.Equal("一只戴墨镜的柴犬", gallery.Prompt);

            // 提交到 :8188（ov）且工作流参数被注入
            Assert.Equal(1, comfy.SubmitCount);
            using var doc = JsonDocument.Parse(comfy.LastSubmittedWorkflow!);
            var wf = doc.RootElement.GetProperty("prompt");
            Assert.Equal("一只戴墨镜的柴犬", wf.GetProperty("2").GetProperty("inputs").GetProperty("text").GetString());
            Assert.Equal(512, wf.GetProperty("1").GetProperty("inputs").GetProperty("width").GetInt32());

            Assert.Equal(0, (await svc.GetStatusAsync()).Queue);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(null, true)]   // 默认增强
    [InlineData(true, true)]
    [InlineData(false, false)] // 显式关闭：原文直传
    public async Task Worker_Text2Image_EnhancesShortPromptByDefault(bool? enhance, bool shouldEnhance)
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "out_enhanced_.png")
        };
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest
            {
                Kind = "text2image", Prompt = "道祖老子登临老君山，仙气飘飘", EnhancePrompt = enhance
            });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status);
            using var doc = JsonDocument.Parse(comfy.LastSubmittedWorkflow!);
            var wf = doc.RootElement.GetProperty("prompt");
            var submitted = wf.GetProperty("2").GetProperty("inputs").GetProperty("text").GetString();
            Assert.Equal(shouldEnhance,
                submitted!.Contains(ComfyStudioWorkflows.Text2ImageQualitySuffix, StringComparison.Ordinal));
            Assert.Equal(submitted, task.EffectivePrompt);
            Assert.Equal("道祖老子登临老君山，仙气飘飘", task.Prompt); // 原始提示词保持不动
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_Edit_UploadsInputImage_AndInjectsWorkflowNodes()
    {
        await using var comfy = new FakeComfyServer
        {
            UploadedName = "server-side-input.png",
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "edited.png")
        };
        using var host = new StudioHost(o => o.ComfyMainUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var upload = svc.SaveUpload("photo.png",
                $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");

            var submit = svc.Submit(new StudioGenerateRequest
            {
                Kind = "edit",
                Prompt = "改成水彩画",
                Guidance = 4.2,
                Seed = 7,
                Images = { upload.Id }
            });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status);
            Assert.Equal(1, comfy.UploadCount);

            using var doc = JsonDocument.Parse(comfy.LastSubmittedWorkflow!);
            var wf = doc.RootElement.GetProperty("prompt");
            Assert.Equal("server-side-input.png", wf.GetProperty("4").GetProperty("inputs").GetProperty("image").GetString());
            // Qwen-Image-Edit：中文 prompt 原样进 EditPlus 节点 7；KSampler 是节点 9，cfg 固定 1
            Assert.Equal("改成水彩画", wf.GetProperty("7").GetProperty("inputs").GetProperty("prompt").GetString());
            Assert.Equal(1.0, wf.GetProperty("9").GetProperty("inputs").GetProperty("cfg").GetDouble());
            Assert.Equal(7, wf.GetProperty("9").GetProperty("inputs").GetProperty("seed").GetInt32());
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_Vision_ReturnsTextAndElapsed()
    {
        await using var ovms = new FakeOvmsServer { Reply = "画面里是一只橘猫。" };
        using var host = new StudioHost(o => o.OvmsUrl = ovms.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var upload = svc.SaveUpload("cat.png",
                $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");

            var submit = svc.Submit(new StudioGenerateRequest { Kind = "vision", Prompt = "这是什么？", Images = { upload.Id } });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status);
            Assert.Equal("text", task.Result!.Type);
            Assert.Equal("画面里是一只橘猫。", task.Result.Text);
            Assert.Equal(1, ovms.ChatCount);

            var request = ovms.LastChatRequest!;
            Assert.Contains("qwen3-vl-4b", request);
            Assert.Contains("data:image/png;base64,", request);

            // 单图不加时序说明（解析后判断，避免被 JSON 转义掩盖）
            using var visionDoc = JsonDocument.Parse(request);
            var visionContent = visionDoc.RootElement.GetProperty("messages")[0].GetProperty("content")
                .EnumerateArray().ToList();
            Assert.DoesNotContain(visionContent, c =>
                c.GetProperty("type").GetString() == "text" &&
                (c.GetProperty("text").GetString() ?? "").Contains("按时间顺序"));

            await WaitForArtworksAsync(host, 1);
            var record = Assert.Single(host.Artworks.Saved);
            Assert.Equal("studio:vision", record.Model);
            Assert.Equal("", record.FileName);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_Video2Text_SendsSixFramesInOrder()
    {
        await using var ovms = new FakeOvmsServer { Reply = "视频里有人在走路。" };
        using var host = new StudioHost(o => o.OvmsUrl = ovms.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var ids = Enumerable.Range(0, 6)
                .Select(i => svc.SaveUpload($"frame{i}.png",
                    $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}").Id)
                .ToList();

            var submit = svc.Submit(new StudioGenerateRequest
            {
                Kind = "video2text",
                Prompt = "描述这段视频",
                Images = ids
            });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status);
            Assert.Equal("视频里有人在走路。", task.Result!.Text);

            // 请求体中的中文被 JSON 转义，解析后断言
            using var doc = JsonDocument.Parse(ovms.LastChatRequest!);
            var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToList();
            Assert.Contains(content, c => c.GetProperty("type").GetString() == "text" &&
                                         (c.GetProperty("text").GetString() ?? "").Contains("按时间顺序"));
            Assert.Equal(6, content.Count(c => c.GetProperty("type").GetString() == "image_url"));
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_SerializesQueuedTasks()
    {
        await using var comfy = new FakeComfyServer
        {
            SubmitDelayMs = 150,
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "out.png")
        };
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var first = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "一" });
            var second = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "二" });

            var task1 = await WaitForTerminalAsync(svc, first.TaskId);
            var task2 = await WaitForTerminalAsync(svc, second.TaskId);

            Assert.Equal("done", task1.Status);
            Assert.Equal("done", task2.Status);
            Assert.Equal(2, comfy.SubmitCount);
            Assert.Equal(1, comfy.MaxConcurrentSubmits);
            Assert.Equal(2, svc.GetGallery().Count);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    // ---------------- 失败路径 ----------------

    [Fact]
    public async Task Worker_WhenServiceNotReady_ReportsActionableError()
    {
        await using var comfy = new FakeComfyServer { ProbeReady = false };
        using var host = new StudioHost(o =>
        {
            o.ComfyOvUrl = comfy.BaseUrl;
            o.AutoStartServices = false;
        });
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "x" });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("error", task.Status);
            Assert.Contains("未就绪", task.Error);
            Assert.Contains("8188", task.Error);
            Assert.Empty(svc.GetGallery());
            Assert.Empty(host.Artworks.Saved);
            Assert.Equal(0, (await svc.GetStatusAsync()).Queue);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 按需启动（默认开启）：图生图/视频这类服务未就绪时，任务会自己拉起服务并等待，
    /// 期间任务消息要持续给出"已等待 N 秒"——否则用户会以为卡死、或以为必须先手动点启动。
    /// </summary>
    [Fact]
    public async Task Worker_AutoStartsService_ShowsProgress_ThenSucceeds()
    {
        await using var comfy = new FakeComfyServer
        {
            ProbeReady = false, // 初始未就绪，模拟 ComfyUI 未启动
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "auto.png")
        };
        using var host = new StudioHost();
        // 假启动脚本：立刻正常退出（测试里绝不允许真的拉起 ComfyUI）；随后测试把探测翻成就绪
        var scriptPath = Path.Combine(host.DataDir, OperatingSystem.IsWindows() ? "fake-start.ps1" : "fake-start.sh");
        File.WriteAllText(scriptPath, OperatingSystem.IsWindows()
            ? "Start-Sleep -Milliseconds 200\nexit 0\n"
            : "#!/bin/bash\nsleep 0.2\nexit 0\n");

        host.Options.ComfyOvUrl = comfy.BaseUrl;
        host.Options.StartOvScript = scriptPath;
        host.Options.AutoStartServices = true;
        host.Options.AutoStartWaitSeconds = 60;

        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "自动启动" });

            // 自动启动阶段必须能看到进度消息
            var sawAutoStart = false;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && !sawAutoStart)
            {
                var snapshot = svc.GetTask(submit.TaskId);
                if (snapshot?.Message.Contains("自动启动") == true) sawAutoStart = true;
                else await Task.Delay(100);
            }
            Assert.True(sawAutoStart, "自动启动期间任务消息应包含【自动启动】进度提示");

            comfy.ProbeReady = true; // 模拟冷加载完成
            var task = await WaitForTerminalAsync(svc, submit.TaskId, 30000);

            Assert.Equal("done", task.Status);
            Assert.NotNull(task.Result);
            // 任务状态先变 done、再写历史（AppendGallery/SaveArtworkRecordAsync 在同一个 try 里），
            // 所以这里要稍等历史落库，避免和后台线程竞态（全量并行跑时才会偶发）。
            await WaitForArtworksAsync(host, 1);
            Assert.Single(host.Artworks.Saved);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_ComfyExecutionError_SurfacesUpstreamMessage()
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.ErrorHistory("pid-1", "workflow validation failed")
        };
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "x" });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("error", task.Status);
            Assert.Contains("生成失败", task.Error);
            Assert.Contains("workflow validation failed", task.Error);
            Assert.Null(task.ErrorCode); // 非 OOM/超时：没有专门类别
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// GPU OOM 是本机最常见失败（OVMS + 两个 ComfyUI 同开时显存不够，2026-11-30 实机 edit 任务即如此）。
    /// ComfyUI 的原始报错是一大段 JSON，直接把 JSON 丢给用户既看不懂也不知道下一步做什么。
    /// </summary>
    [Fact]
    public async Task Worker_OutOfMemory_ShowsActionableHint_AndKeepsRawDetail()
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.ErrorHistory("pid-1", "XPU out of memory. Tried to allocate 2.00 GiB")
        };
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "x" });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("error", task.Status);
            Assert.Contains("显存不足", task.Error);
            Assert.Contains("停止", task.Error);             // 给出可执行建议
            Assert.Contains("out of memory", task.Error);     // 原始错误保留，便于排查
            Assert.Equal("oom", task.ErrorCode);              // 机器可读类别：WebUI/MCP 用它提示停服务
            Assert.True(task.Error!.Length < 600, $"错误信息过长，不应把整段 ComfyUI JSON 丢给用户：{task.Error.Length} 字符");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("XPU out of memory. Tried to allocate 2.00 GiB", true)]
    [InlineData("CUDA out of memory", true)]
    [InlineData("Allocation Failed", true)]
    [InlineData("workflow validation failed", false)]
    [InlineData("Connection refused", false)]
    public void IsOutOfMemory_DetectsGpuOom(string message, bool expected)
    {
        Assert.Equal(expected, ComfyStudioService.IsOutOfMemory(message));
    }

    /// <summary>ComfyUI 的 LoadImage 解码失败（损坏图片/不支持格式）——用户该换一张图，而不是调显存。</summary>
    [Fact]
    public void DescribeTaskError_DetectsImageDecodeFailure()
    {
        var raw = "生成失败: [\"execution_error\", {\"node_id\": \"110\", \"node_type\": \"LoadImage\", " +
                  "\"exception_message\": \"[Errno 542398533] avcodec_receive_frame()\"}]";

        var (message, code) = ComfyStudioService.DescribeTaskError(new InvalidOperationException(raw));

        Assert.Equal("bad_image", code);
        Assert.Contains("无法解码", message);
        Assert.Contains("JPG/PNG", message);
    }

    [Fact]
    public void DescribeTaskError_TruncatesLongUpstreamDump()
    {
        var huge = "生成失败: " + new string('x', 5000);

        var (described, code) = ComfyStudioService.DescribeTaskError(new InvalidOperationException(huge));

        Assert.Null(code); // 普通错误没有专门类别
        Assert.True(described.Length < 700, $"长错误应被截断，实际 {described.Length} 字符");
        Assert.Contains("完整内容见服务日志", described);
    }

    [Fact]
    public async Task Worker_CompletedWithoutOutput_ReportsError()
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.CompletedWithoutOutput("pid-1")
        };
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "x" });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("error", task.Status);
            Assert.Contains("未找到输出文件", task.Error);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 超时以前会以 "The operation was canceled." 的形式冒出来（超时令牌直接传播 OCE），
    /// 末尾那句 TimeoutException 是死代码。现在必须给出可读的中文超时错误。
    /// </summary>
    [Fact]
    public async Task Worker_Timeout_ReportsReadableTimeoutError()
    {
        await using var comfy = new FakeComfyServer { HistoryBody = "{}" }; // 永远"未完成"
        using var host = new StudioHost(o =>
        {
            o.ComfyOvUrl = comfy.BaseUrl;
            o.TaskTimeoutMinutes = 0; // 0 → 内部按 0.6 秒超时处理
        });
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "x" });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("error", task.Status);
            Assert.Contains("生成超时", task.Error);
            Assert.Equal("timeout", task.ErrorCode);
            Assert.DoesNotContain("canceled", task.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 手工停止服务必须中断正在跑的任务：否则任务继续轮询、状态面板因"有任务在跑"一直显示就绪，
    /// 而服务其实已经停了（图生图/视频生成共用 :8189 时表现为两张卡状态打架/串台）。
    /// </summary>
    [Fact]
    public async Task CancelRunningTasksForService_StopsTasksUsingSamePort()
    {
        await using var comfy = new FakeComfyServer { HistoryBody = "{}" }; // 永远不完成 → 任务保持 running
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "长任务" });
            await WaitUntilAsync(
                () => Task.FromResult(svc.GetTask(submit.TaskId)?.Status == "running"), 10000);

            // 按端口匹配：停止 text2image(:8188) 会中断该任务
            var cancelled = svc.CancelRunningTasksForService("text2image");
            Assert.Equal(1, cancelled);

            var task = await WaitForTerminalAsync(svc, submit.TaskId, 20000);
            Assert.Equal("error", task.Status);
            Assert.Contains("手工停止", task.Error);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CancelRunningTasksForService_IgnoresOtherInstances()
    {
        await using var comfy = new FakeComfyServer { HistoryBody = "{}" };
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "长任务" });
            await WaitUntilAsync(
                () => Task.FromResult(svc.GetTask(submit.TaskId)?.Status == "running"), 10000);

            // 停 :8189 不应影响 :8188 上的任务
            Assert.Equal(0, svc.CancelRunningTasksForService("video"));
            Assert.Equal(0, svc.CancelRunningTasksForService("vision"));

            var stillRunning = svc.GetTask(submit.TaskId);
            Assert.Equal("running", stillRunning!.Status);

            svc.CancelRunningTasksForService("text2image"); // 清理
            await WaitForTerminalAsync(svc, submit.TaskId, 20000);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("text2image", 8188)]
    [InlineData("edit", 8189)]
    [InlineData("video", 8189)]
    [InlineData("vision", 8000)]
    public void ServicePort_MapsServicesToPorts(string name, int expected)
    {
        Assert.Equal(expected, ComfyStudioService.ServicePort(name));
    }

    /// <summary>图生图支持 1-3 张参考图（FLUX Kontext 多参考图）。</summary>
    [Fact]
    public void Submit_Edit_AllowsOneToThreeImages()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        Assert.False(string.IsNullOrWhiteSpace(svc.Submit(new StudioGenerateRequest
        {
            Kind = "edit", Prompt = "改成油画", Images = { "1.png" }
        }).TaskId));

        Assert.False(string.IsNullOrWhiteSpace(svc.Submit(new StudioGenerateRequest
        {
            Kind = "edit", Prompt = "合成这两张", Images = { "1.png", "2.png", "3.png" }
        }).TaskId));

        var ex = Assert.Throws<ArgumentException>(() => svc.Submit(new StudioGenerateRequest
        {
            Kind = "edit", Prompt = "四张", Images = { "1.png", "2.png", "3.png", "4.png" }
        }));
        Assert.Contains("最多上传 3 张", ex.Message);
    }

    /// <summary>图生视频只有一个起始帧（Wan2.2 TI2V 的 start_image），不能多传。</summary>
    [Fact]
    public void Submit_I2v_AcceptsOnlyOneImage()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var ex = Assert.Throws<ArgumentException>(() => svc.Submit(new StudioGenerateRequest
        {
            Kind = "i2v", Prompt = "动起来", Images = { "1.png", "2.png" }
        }));
        Assert.Contains("最多上传 1 张", ex.Message);
    }

    /// <summary>图生图多参考图：两张图都要上传到 ComfyUI，工作流里出现第二个 ReferenceLatent。</summary>
    [Fact]
    public async Task Worker_EditWithTwoImages_UploadsBothAndChainsReferences()
    {
        await using var comfy = new FakeComfyServer
        {
            UploadedName = "ref.png",
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "merged.png")
        };
        using var host = new StudioHost(o => o.ComfyMainUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var first = svc.SaveUpload("a.png", $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");
            var second = svc.SaveUpload("b.png", $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");

            var submit = svc.Submit(new StudioGenerateRequest
            {
                Kind = "edit", Prompt = "把两个人合成一张合影", Images = { first.Id, second.Id }
            });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status);
            Assert.Equal(2, comfy.UploadCount);

            using var doc = JsonDocument.Parse(comfy.LastSubmittedWorkflow!);
            var wf = doc.RootElement.GetProperty("prompt");
            // 两张图分别进 EditPlus 的 image1 / image2
            Assert.Equal("110", wf.GetProperty("111").GetProperty("inputs").GetProperty("image")[0].GetString());
            Assert.Equal("111", wf.GetProperty("7").GetProperty("inputs").GetProperty("image2")[0].GetString());
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    // ---------------- 上传文件回收 ----------------

    [Fact]
    public void DeleteUpload_RemovesFileFromDisk()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();
        var upload = svc.SaveUpload("a.png", $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");
        var file = svc.GetUploadFile(upload.Id);
        Assert.NotNull(file);
        Assert.True(file!.Exists);

        Assert.True(svc.DeleteUpload(upload.Id));

        Assert.False(File.Exists(file.FullName));
        Assert.Null(svc.GetUploadFile(upload.Id));
    }

    /// <summary>被排队/运行中任务引用的上传图不能删，否则任务执行时读不到图。</summary>
    [Fact]
    public void DeleteUpload_KeepsFileReferencedByTask()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();
        var upload = svc.SaveUpload("a.png", $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");

        var submit = svc.Submit(new StudioGenerateRequest
        {
            Kind = "edit", Prompt = "改成油画", Images = { upload.Id }
        });
        Assert.False(string.IsNullOrWhiteSpace(submit.TaskId));

        Assert.False(svc.DeleteUpload(upload.Id));
        Assert.NotNull(svc.GetUploadFile(upload.Id));
    }

    [Fact]
    public void DeleteUpload_UnknownId_ReturnsFalse()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        Assert.False(svc.DeleteUpload("nope"));
        Assert.False(svc.DeleteUpload(""));
    }

    /// <summary>
    /// ComfyUI 侧的上传副本按命名（32 位 hex）与保留期清理；用户自己放进 input 的图片不动。
    /// </summary>
    [Fact]
    public void Retention_CleansComfyInputCopies_ButKeepsUserFiles()
    {
        var comfyInput = Path.Combine(Path.GetTempPath(), "ComfyInput_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(comfyInput);
        try
        {
            var ourOld = Path.Combine(comfyInput, new string('a', 32) + ".png");
            var ourNew = Path.Combine(comfyInput, new string('b', 32) + ".png");
            var userFile = Path.Combine(comfyInput, "cat.png");
            foreach (var p in new[] { ourOld, ourNew, userFile }) File.WriteAllBytes(p, [1, 2, 3]);
            File.SetLastWriteTimeUtc(ourOld, DateTime.UtcNow.AddDays(-10));
            File.SetLastWriteTimeUtc(userFile, DateTime.UtcNow.AddDays(-10));

            using var host = new StudioHost(o =>
            {
                o.ComfyInputDirectory = comfyInput;
                o.ComfyArtifactRetentionDays = 3;
            });
            host.CreateService(); // 构造时清理一次

            Assert.False(File.Exists(ourOld));   // 我们的过期副本被删
            Assert.True(File.Exists(ourNew));    // 未过期保留
            Assert.True(File.Exists(userFile));  // 用户自己的图片不动
        }
        finally
        {
            try { Directory.Delete(comfyInput, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Qwen-Image-Edit 原生理解中文：中文提示词原样进 EditPlus 节点，不经过英译。
    /// </summary>
    [Fact]
    public async Task Worker_EditWithChinesePrompt_SubmitsChineseDirectly()
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "edited.png")
        };
        await using var ovms = new FakeOvmsServer { Reply = "should not be used" };
        using var host = new StudioHost(o =>
        {
            o.ComfyMainUrl = comfy.BaseUrl;
            o.OvmsUrl = ovms.BaseUrl;
        });
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var upload = svc.SaveUpload("a.png", $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");
            var submit = svc.Submit(new StudioGenerateRequest
            {
                Kind = "edit", Prompt = "合影，服装用婚纱照，背景海边日出，表情大笑", Images = { upload.Id }
            });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status);
            Assert.Equal(0, ovms.ChatCount); // 中文原生模型不需要翻译
            Assert.Null(task.TranslatedPrompt);
            Assert.Equal("qwen", task.Model);

            using var doc = JsonDocument.Parse(comfy.LastSubmittedWorkflow!);
            var wf = doc.RootElement.GetProperty("prompt");
            Assert.Equal("合影，服装用婚纱照，背景海边日出，表情大笑",
                wf.GetProperty("7").GetProperty("inputs").GetProperty("prompt").GetString());
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>FLUX 只认英文：即使全局英译开关关着，选 flux 模型也必须自动英译并提交 FLUX 工作流。</summary>
    [Fact]
    public async Task Worker_EditWithFluxModel_AlwaysTranslatesChinese()
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "edited.png")
        };
        await using var ovms = new FakeOvmsServer { Reply = "Wedding dress on a seaside sunrise" };
        using var host = new StudioHost(o =>
        {
            o.ComfyMainUrl = comfy.BaseUrl;
            o.OvmsUrl = ovms.BaseUrl;
            o.PromptTranslateEnabled = false; // 默认关闭，FLUX 路径应无视它
        });
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var upload = svc.SaveUpload("a.png", $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");
            var submit = svc.Submit(new StudioGenerateRequest
            {
                Kind = "edit", Prompt = "合影，服装用婚纱照，背景海边日出",
                Images = { upload.Id }, Model = "flux"
            });
            var queued = svc.GetTask(submit.TaskId);
            Assert.NotNull(queued);
            Assert.Equal("flux", queued!.Model); // 排队时就能看到模型

            var task = await WaitForTerminalAsync(svc, submit.TaskId);
            Assert.Equal("done", task.Status);
            Assert.Equal("Wedding dress on a seaside sunrise", task.TranslatedPrompt);
            Assert.Equal(1, ovms.ChatCount);
            Assert.Equal("flux", task.Model);

            using var doc = JsonDocument.Parse(comfy.LastSubmittedWorkflow!);
            var wf = doc.RootElement.GetProperty("prompt");
            Assert.Equal("Wedding dress on a seaside sunrise",
                wf.GetProperty("7").GetProperty("inputs").GetProperty("text").GetString());
            Assert.Equal("DualCLIPLoader", wf.GetProperty("2").GetProperty("class_type").GetString());
            Assert.DoesNotContain("LoraLoaderModelOnly", doc.RootElement.GetProperty("prompt").EnumerateObject()
                .Select(p => p.Value.GetProperty("class_type").GetString())); // 无 Qwen 的 Lightning LoRA 节点
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>兼容：显式开启英译时仍能翻译（手工切回 FLUX 工作流的场景）。</summary>
    [Fact]
    public async Task Worker_EditWithTranslationEnabled_StillTranslates()
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "edited.png")
        };
        await using var ovms = new FakeOvmsServer { Reply = "Group photo in wedding dress at seaside sunrise" };
        using var host = new StudioHost(o =>
        {
            o.ComfyMainUrl = comfy.BaseUrl;
            o.OvmsUrl = ovms.BaseUrl;
            o.PromptTranslateEnabled = true;
        });
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var upload = svc.SaveUpload("a.png", $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");
            var submit = svc.Submit(new StudioGenerateRequest
            {
                Kind = "edit", Prompt = "合影，服装用婚纱照，背景海边日出", Images = { upload.Id }
            });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status);
            Assert.Equal("Group photo in wedding dress at seaside sunrise", task.TranslatedPrompt);
            using var doc = JsonDocument.Parse(comfy.LastSubmittedWorkflow!);
            Assert.Equal("Group photo in wedding dress at seaside sunrise",
                doc.RootElement.GetProperty("prompt").GetProperty("7").GetProperty("inputs").GetProperty("prompt").GetString());
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_TranslationFailure_FallsBackToOriginalPrompt()
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "edited.png")
        };
        await using var ovms = new FakeOvmsServer { FailStatus = 500 };
        using var host = new StudioHost(o =>
        {
            o.ComfyMainUrl = comfy.BaseUrl;
            o.OvmsUrl = ovms.BaseUrl;
            o.PromptTranslateEnabled = true;
        });
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var upload = svc.SaveUpload("a.png", $"data:image/png;base64,{Convert.ToBase64String(StudioHost.TinyPng())}");
            var submit = svc.Submit(new StudioGenerateRequest
            {
                Kind = "edit", Prompt = "改成水彩画", Images = { upload.Id }
            });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status); // 翻译失败不阻塞
            Assert.Null(task.TranslatedPrompt);

            using var doc = JsonDocument.Parse(comfy.LastSubmittedWorkflow!);
            var wf = doc.RootElement.GetProperty("prompt");
            Assert.Equal("改成水彩画", wf.GetProperty("7").GetProperty("inputs").GetProperty("prompt").GetString());
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_NonEditKinds_DoNotCallTranslator()
    {
        await using var comfy = new FakeComfyServer { HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "out.png") };
        await using var ovms = new FakeOvmsServer();
        using var host = new StudioHost(o =>
        {
            o.ComfyOvUrl = comfy.BaseUrl;
            o.OvmsUrl = ovms.BaseUrl;
            o.PromptTranslateEnabled = true;
        });
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "一只戴墨镜的柴犬" });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status);
            Assert.Equal(0, ovms.ChatCount); // 文生图用 Qwen 文本编码器，不需要翻译
            Assert.Null(task.TranslatedPrompt);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("合影，服装用婚纱照", true)]
    [InlineData("水彩画", true)]
    [InlineData("watercolor painting", false)]
    [InlineData("把 turn into 油画", true)]
    [InlineData("", false)]
    public void ContainsCjk_DetectsChinese(string text, bool expected)
    {
        Assert.Equal(expected, ComfyStudioService.ContainsCjk(text));
    }

    // ---------------- 打开结果文件夹 ----------------

    [Fact]
    public void ResolveResultsFolder_ReturnsRootAndDatedSubdirectory()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();
        var day = StudioHost.TodayDir();
        Directory.CreateDirectory(Path.Combine(host.ResultsDir, day));

        Assert.Equal(Path.GetFullPath(host.ResultsDir), Path.GetFullPath(svc.ResolveResultsFolder()!));
        Assert.Equal(Path.GetFullPath(Path.Combine(host.ResultsDir, day)),
            Path.GetFullPath(svc.ResolveResultsFolder(day)!));
        // 前后带斜杠也能识别
        Assert.NotNull(svc.ResolveResultsFolder($"/{day}/"));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../..")]
    [InlineData("2026-01-01")]          // 合法格式但目录不存在
    [InlineData("not-a-date")]
    [InlineData("2026-01-01/../x")]
    [InlineData("C:\\Windows")]
    public void ResolveResultsFolder_RejectsInvalidOrMissing(string relative)
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        Assert.Null(svc.ResolveResultsFolder(relative));
    }

    // ---------------- 历史删除 ----------------

    [Fact]
    public void DeleteGalleryItem_RemovesEntryAndResultFile()
    {
        using var host = new StudioHost();

        // 造一条历史 + 一个结果文件（日期目录布局）
        var day = StudioHost.TodayDir();
        var dayDir = Path.Combine(host.ResultsDir, day);
        Directory.CreateDirectory(dayDir);
        var fileName = "abc123.png";
        var filePath = Path.Combine(dayDir, fileName);
        File.WriteAllBytes(filePath, StudioHost.TinyPng());

        var item = new StudioGalleryItemDto
        {
            Id = "task-1", Kind = "edit", Label = "图生图", Prompt = "改成油画", Created = "2026-11-30 22:00:00",
            Result = new StudioResultDto
            {
                Type = "image",
                Url = $"/api/studio/results/{day}/{fileName}",
                Files = { new StudioResultFileDto { Name = fileName, Type = "image", Url = $"/api/studio/results/{day}/{fileName}" } }
            }
        };
        File.WriteAllText(Path.Combine(host.DataDir, "manifest.json"),
            JsonSerializer.Serialize(new List<StudioGalleryItemDto> { item }, JsonSerializerOptions.Web));

        var svc = host.CreateService();
        Assert.Single(svc.GetGallery());

        Assert.True(svc.DeleteGalleryItem("task-1"));

        Assert.Empty(svc.GetGallery());
        Assert.False(File.Exists(filePath));
        // manifest 也要同步清掉（重启后不会复活）
        var manifest = File.ReadAllText(Path.Combine(host.DataDir, "manifest.json"));
        Assert.DoesNotContain("task-1", manifest);

        // 再删一次返回 false
        Assert.False(svc.DeleteGalleryItem("task-1"));
    }

    [Fact]
    public void DeleteGalleryItem_UnknownId_ReturnsFalse()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        Assert.False(svc.DeleteGalleryItem("nope"));
        Assert.False(svc.DeleteGalleryItem(""));
    }

    // ---------------- 状态 ----------------

    [Fact]
    public async Task GetStatus_ReportsPerServiceReadiness_WithShortCache()
    {
        await using var comfy = new FakeComfyServer();
        await using var ovms = new FakeOvmsServer();
        using var host = new StudioHost(o =>
        {
            o.ComfyOvUrl = comfy.BaseUrl;
            o.OvmsUrl = ovms.BaseUrl;
            // ComfyMainUrl 保持"没人监听"，用来验证 main 侧两个能力都显示未就绪
        });
        var svc = host.CreateService();

        var status = await svc.GetStatusAsync();

        Assert.Equal(6, status.Capabilities.Count);
        Assert.True(status.Services["text2image"].Ready);
        Assert.True(status.Services["vision"].Ready);
        Assert.False(status.Services["edit"].Ready);
        Assert.False(status.Services["video"].Ready);
        Assert.Null(status.Running);

        // 2 秒内命中缓存，不再重复探测
        var probes = comfy.ProbeCount + ovms.ProbeCount;
        await svc.GetStatusAsync();
        Assert.Equal(probes, comfy.ProbeCount + ovms.ProbeCount);
    }

    /// <summary>手动「刷新」必须绕过 2 秒缓存，否则刚启动的服务仍显示"未启动"，像刷新没生效。</summary>
    [Fact]
    public async Task GetStatus_ForceBypassesCache()
    {
        await using var comfy = new FakeComfyServer();
        await using var ovms = new FakeOvmsServer();
        using var host = new StudioHost(o =>
        {
            o.ComfyOvUrl = comfy.BaseUrl;
            o.OvmsUrl = ovms.BaseUrl;
        });
        var svc = host.CreateService();

        await svc.GetStatusAsync(); // 填缓存
        var probes = comfy.ProbeCount + ovms.ProbeCount;
        await svc.GetStatusAsync(); // 2 秒内命中缓存
        Assert.Equal(probes, comfy.ProbeCount + ovms.ProbeCount);

        await svc.GetStatusAsync(force: true); // 强制刷新 → 重新探测
        Assert.True(comfy.ProbeCount + ovms.ProbeCount > probes,
            "force=true 时必须绕过缓存重新探测后端");
    }

    /// <summary>
    /// ComfyUI 推理时 /system_stats 会被阻塞到超时，只看探测会把"正在生成"显示成"未启动"，
    /// 页面还会给出"启动"按钮（点了会再拉起一个实例抢显存）。运行中必须按运行任务补齐就绪态。
    /// </summary>
    [Fact]
    public async Task GetStatus_MarksServiceReady_WhileItsTaskIsRunning()
    {
        await using var comfy = new FakeComfyServer { HistoryBody = "{}" }; // 任务保持 running
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest { Kind = "text2image", Prompt = "长任务" });
            // 等到任务已提交给 ComfyUI（说明已越过就绪探测，进入轮询阶段），再模拟"GPU 忙 → 探测超时"
            await WaitUntilAsync(() => Task.FromResult(comfy.SubmitCount >= 1), 5000);
            Assert.Equal("running", svc.GetTask(submit.TaskId)!.Status);

            comfy.ProbeReady = false;

            var status = await svc.GetStatusAsync();
            var snapshot = svc.GetTask(submit.TaskId);
            Assert.True(status.Running != null,
                $"status.Running 为 null；任务快照 = {snapshot?.Status}/{snapshot?.Message}/{snapshot?.Error}");
            Assert.True(status.Services["text2image"].Ready);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    // ---------------- 服务启停 ----------------

    [Fact]
    public async Task StartService_UnknownName_Throws()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => svc.StartServiceAsync("gpu2"));
        Assert.Contains("未知服务", ex.Message);
    }

    [Fact]
    public async Task StartService_AlreadyReady_DoesNotSpawn()
    {
        await using var comfy = new FakeComfyServer();
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();

        var result = await svc.StartServiceAsync("text2image");

        Assert.True(result.Ok);
        Assert.Contains("已就绪", result.Message);
    }

    /// <summary>
    /// 未配置启动脚本时不能再"假装成功"：旧实现会退化成向上找 tools/bh/bh.ps1 并执行它
    /// （只打印用法），接口却回报"服务启动中"，用户看到按钮一直转。
    /// </summary>
    [Fact]
    public async Task StartService_WithoutConfiguredScript_ReportsConfigError()
    {
        using var host = new StudioHost(o => o.StartMainScript = "");
        var svc = host.CreateService();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StartServiceAsync("video"));
        Assert.Contains("StartMainScript", ex.Message);
    }

    [Fact]
    public async Task StartService_ConfiguredScriptMissing_ThrowsFileNotFound()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        var ex = await Assert.ThrowsAsync<FileNotFoundException>(() => svc.StartServiceAsync("text2image"));
        Assert.Contains("找不到启动脚本", ex.Message);
    }

    /// <summary>
    /// 启动脚本秒退时，必须马上把退出码和输出回给页面；旧实现把脚本输出丢掉、
    /// 还回报"服务启动中"，页面只能干等 5 分钟（实机：视觉服务 stop→start 撞车时就是这样）。
    /// </summary>
    [Fact]
    public async Task StartService_ScriptFailsImmediately_ReportsExitCodeAndOutput()
    {
        using var host = new StudioHost();
        var scriptPath = Path.Combine(host.DataDir, OperatingSystem.IsWindows() ? "failing-start.ps1" : "failing-start.sh");
        File.WriteAllText(scriptPath, OperatingSystem.IsWindows()
            ? "Write-Output 'boom from start script'\nexit 3\n"
            : "#!/bin/bash\necho 'boom from start script'\nexit 3\n");
        host.Options.StartOvScript = scriptPath;
        var svc = host.CreateService();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StartServiceAsync("text2image"));

        Assert.Contains("启动脚本异常退出", ex.Message);
        Assert.Contains("exit 3", ex.Message);
        Assert.Contains("boom from start script", ex.Message);
    }

    /// <summary>StopServiceAsync("text2image") 会真的去停宿主机 8188，测试里只验证非法名与脚本缺失两条安全路径。</summary>
    [Fact]
    public async Task StopService_UnknownName_Throws()
    {
        using var host = new StudioHost();
        var svc = host.CreateService();

        await Assert.ThrowsAsync<ArgumentException>(() => svc.StopServiceAsync("gpu2"));
    }

    [Fact]
    public async Task StopService_VisionWithoutBhScript_ThrowsFileNotFound()
    {
        using var host = new StudioHost(o => o.BhScript = Path.Combine(o.DataDirectory!, "no-such-bh.ps1"));
        var svc = host.CreateService();

        await Assert.ThrowsAsync<FileNotFoundException>(() => svc.StopServiceAsync("vision"));
    }

    // ---------------- 测试小工具 ----------------

    /// <summary>任务状态先变 done、再写历史/画廊（同一 try 内），等它落库再断言，避免与后台线程竞态。</summary>
    private static async Task WaitForArtworksAsync(StudioHost host, int expected, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline && host.Artworks.Saved.Count < expected)
            await Task.Delay(50);
    }

    private static async Task<StudioTaskDto> WaitForTerminalAsync(ComfyStudioService svc, string taskId, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var task = svc.GetTask(taskId);
            if (task is { Status: "done" or "error" }) return task;
            await Task.Delay(100);
        }

        var last = svc.GetTask(taskId);
        Assert.Fail($"任务 {taskId} 在 {timeoutMs}ms 内未结束（当前状态 {last?.Status} / {last?.Message}）");
        throw new InvalidOperationException("unreachable");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"条件在 {timeoutMs}ms 内未满足");
    }

    // ---------------- 上游存活看门狗 ----------------

    [Fact]
    public async Task AwaitComfyResult_UpstreamLost_ThrowsFast()
    {
        // poll 永远返回"未完成"，探活连续 2 次失败 ⇒ 判上游崩溃，不等到整体超时
        var ex = await Assert.ThrowsAsync<ComfyUpstreamLostException>(() =>
            ComfyStudioService.AwaitComfyResultAsync(
                _ => Task.FromResult<StudioComfyResult?>(null),
                TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(1), null,
                CancellationToken.None,
                isAlive: _ => Task.FromResult(false),
                aliveCheckInterval: TimeSpan.Zero,
                deadCheckLimit: 2));

        Assert.Contains("ComfyUI 服务无响应", ex.Message);
        var (_, code) = ComfyStudioService.DescribeTaskError(ex);
        Assert.Equal("upstream_lost", code);
    }

    [Fact]
    public async Task AwaitComfyResult_AliveProbeRecovers_DoesNotThrow()
    {
        // 探活偶尔失败但随后恢复 ⇒ 不误判；最终 poll 返回结果
        var checks = 0;
        var result = await ComfyStudioService.AwaitComfyResultAsync(
            _ => Task.FromResult<StudioComfyResult?>(checks >= 3
                ? new StudioComfyResult(false, new List<StudioComfyFile>(), null) : null),
            TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(1), null,
            CancellationToken.None,
            isAlive: _ => Task.FromResult(++checks != 2),
            aliveCheckInterval: TimeSpan.Zero,
            deadCheckLimit: 3);

        Assert.False(result.IsError);
    }

    // ---------------- 实时进度 ----------------

    private static ComfyStudioService.StudioTask NewTask() => new()
    {
        Id = "task-1", Kind = "edit", Request = new StudioGenerateRequest { Prompt = "test" },
        ImageIds = new List<string>(), ResultType = "image"
    };

    [Fact]
    public void ApplyProgress_UpdatesPercentAndStep()
    {
        var task = NewTask();

        ComfyStudioService.ApplyProgress(task, new ComfyProgressSnapshot(7, 20, "pid-1", "11"), "pid-1");

        Assert.Equal(35, task.Progress);
        Assert.Equal(7, task.ProgressStep);
        Assert.Equal(20, task.ProgressTotal);
        Assert.Equal("采样 7/20 步", task.ProgressLabel);
        Assert.Equal(35, task.ToDto().Progress);
    }

    [Fact]
    public void ApplyProgress_IgnoresOtherPromptAndNeverRegresses()
    {
        var task = NewTask();
        var snapshot = new ComfyProgressSnapshot(7, 20, "pid-other", "11");

        ComfyStudioService.ApplyProgress(task, snapshot, "pid-1"); // 其他会话的残留事件
        Assert.Null(task.Progress);

        ComfyStudioService.ApplyProgress(task, new ComfyProgressSnapshot(5, 20, "pid-1", "11"), "pid-1");
        ComfyStudioService.ApplyProgress(task, new ComfyProgressSnapshot(3, 20, "pid-1", "11"), "pid-1"); // 回退

        Assert.Equal(25, task.Progress);
        Assert.Equal(5, task.ProgressStep);
    }

    // ---------------- 完整步骤清单 ----------------

    [Fact]
    public void BuildSteps_ComfyWithImages_IncludesUploadInExecutionOrder()
    {
        var steps = ComfyStudioService.StudioTask.BuildSteps("edit", imageCount: 2);

        Assert.Equal(
            new[] { "service", "prompt", "upload", "submit", "sample", "save" },
            steps.Select(s => s.Key).ToArray());
        Assert.All(steps, s => Assert.Equal("pending", s.State));
    }

    [Fact]
    public void BuildSteps_Text2Image_OmitsUploadStep()
    {
        var steps = ComfyStudioService.StudioTask.BuildSteps("text2image", imageCount: 0);

        Assert.Equal(
            new[] { "service", "prompt", "submit", "sample", "save" },
            steps.Select(s => s.Key).ToArray());
    }

    [Fact]
    public void BuildSteps_Vision_UsesInferInsteadOfComfyStages()
    {
        var steps = ComfyStudioService.StudioTask.BuildSteps("vision", imageCount: 1);

        Assert.Equal(
            new[] { "service", "upload", "infer", "save" },
            steps.Select(s => s.Key).ToArray());
    }

    [Fact]
    public void StepTransitions_TrackDoneCurrentAndError()
    {
        var task = NewTask();
        task.Steps.AddRange(ComfyStudioService.StudioTask.BuildSteps("edit", 1));

        task.BeginStep("service");
        task.DoneStep("service", "服务已就绪");
        task.BeginStep("prompt");

        Assert.Equal("done", task.Steps[0].State);
        Assert.Equal("服务已就绪", task.Steps[0].Detail);
        Assert.Equal("running", task.Steps[1].State);
        Assert.Equal("pending", task.Steps[2].State);

        // 失败时只把「当前」步骤标错，后续仍为待办（用户看得到还差哪几步）
        task.FailRunningStep("timeout");
        Assert.Equal("error", task.Steps[1].State);
        Assert.Equal("timeout", task.Steps[1].Detail);
        Assert.Equal("pending", task.Steps[2].State);

        // 成功收尾把残留的 pending/running 标完成，但已失败的步骤保持 error（不掩盖失败）
        task.FinishAllSteps();
        Assert.Equal("error", task.Steps[1].State);
        Assert.All(task.Steps.Where(s => s.Key != "prompt"), s => Assert.Equal("done", s.State));
    }

    [Fact]
    public void ApplyProgress_UpdatesSampleStepDetail()
    {
        var task = NewTask();
        task.Steps.AddRange(ComfyStudioService.StudioTask.BuildSteps("edit", 1));
        task.BeginStep("sample");

        ComfyStudioService.ApplyProgress(task, new ComfyProgressSnapshot(9, 20, "pid-1", "11"), "pid-1");

        Assert.Equal("采样 9/20 步", task.Steps.First(s => s.Key == "sample").Detail);
        Assert.Equal(45, task.ToDto().Progress);
    }

    [Fact]
    public async Task Worker_Success_MarksEveryStepDone()
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.CompletedHistory("pid-1", "steps.png")
        };
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest
            {
                Kind = "text2image", Prompt = "x", Images = new List<string>()
            });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("done", task.Status);
            Assert.NotEmpty(task.Steps);
            Assert.All(task.Steps, s => Assert.Equal("done", s.State));
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_ExecutionError_MarksCurrentStepError_LeavesRestPending()
    {
        await using var comfy = new FakeComfyServer
        {
            HistoryBody = FakeComfyServer.ErrorHistory("pid-1", "workflow validation failed")
        };
        using var host = new StudioHost(o => o.ComfyOvUrl = comfy.BaseUrl);
        var svc = host.CreateService();
        await svc.StartAsync(CancellationToken.None);
        try
        {
            var submit = svc.Submit(new StudioGenerateRequest
            {
                Kind = "text2image", Prompt = "x", Images = new List<string>()
            });
            var task = await WaitForTerminalAsync(svc, submit.TaskId);

            Assert.Equal("error", task.Status);
            var sample = Assert.Single(task.Steps, s => s.Key == "sample");
            Assert.Equal("error", sample.State);
            var save = Assert.Single(task.Steps, s => s.Key == "save");
            Assert.Equal("pending", save.State);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
