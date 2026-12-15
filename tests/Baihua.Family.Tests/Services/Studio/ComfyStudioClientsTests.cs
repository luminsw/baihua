using System.Net;
using System.Text;
using System.Text.Json;
using Baihua.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Baihua.Family.Tests.Services.Studio;

/// <summary>ComfyUI 客户端（ComfyStudioComfyClient）测试：探测、上传、提交、轮询、取文件。</summary>
public sealed class ComfyStudioComfyClientTests
{
    // ---------------- 探测 / 地址回退 ----------------

    [Fact]
    public async Task Probe_ReturnsTrue_OnSuccess()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, "{}");

        Assert.True(await client.ProbeAsync("http://127.0.0.1:8188"));

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/system_stats", request.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Probe_ReturnsFalse_OnErrorStatusOrException()
    {
        var (client, handler) = CreateClient();

        handler.Handler = (_, _) => Json(HttpStatusCode.InternalServerError, "");
        Assert.False(await client.ProbeAsync("http://127.0.0.1:8188"));

        handler.Handler = (_, _) => throw new HttpRequestException("refused");
        Assert.False(await client.ProbeAsync("http://127.0.0.1:8188"));
    }

    [Fact]
    public async Task ResolveAsync_FallsBackToConfiguredHost_WhenLoopbackUnreachable()
    {
        var (client, handler) = CreateClient(o => o.FallbackHost = "10.9.8.7");
        handler.Handler = (request, _) => request.RequestUri!.Host == "127.0.0.1"
            ? Json(HttpStatusCode.ServiceUnavailable, "")
            : Json(HttpStatusCode.OK, "{}");

        var resolved = await client.ResolveAsync("http://127.0.0.1:8188");

        Assert.Equal("http://10.9.8.7:8188", resolved);
    }

    [Fact]
    public async Task ResolveAsync_KeepsOriginal_WhenNothingResponds()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.ServiceUnavailable, "");

        Assert.Equal("http://127.0.0.1:8188", await client.ResolveAsync("http://127.0.0.1:8188"));
    }

    // ---------------- 上传图片 ----------------

    [Fact]
    public async Task UploadImageAsync_ParsesNameAndSubfolder()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, "{\"name\":\"x.png\",\"subfolder\":\"batch\",\"type\":\"input\"}");

        var name = await client.UploadImageAsync("http://127.0.0.1:8188", [1, 2, 3], "photo.png");

        Assert.Equal("batch/x.png", name);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/upload/image", request.RequestUri!.AbsolutePath);
        Assert.Equal(HttpMethod.Post, request.Method);
        var body = handler.RequestBodies[0]!;
        Assert.Contains("photo.png", body);
        Assert.Contains("overwrite", body);
        Assert.Contains("input", body);
    }

    [Fact]
    public async Task UploadImageAsync_ThrowsWithBody_OnErrorStatus()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.BadRequest, "invalid image");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.UploadImageAsync("http://127.0.0.1:8188", [1], "x.png"));
        Assert.Contains("400", ex.Message);
        Assert.Contains("invalid image", ex.Message);
    }

    // ---------------- 提交任务 ----------------

    [Fact]
    public async Task SubmitAsync_ParsesPromptId_AndPostsWorkflow()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, "{\"prompt_id\":\"abc-123\"}");

        var promptId = await client.SubmitAsync("http://127.0.0.1:8188",
            new Dictionary<string, object> { ["1"] = new Dictionary<string, object> { ["class_type"] = "Test" } });

        Assert.Equal("abc-123", promptId);
        Assert.Equal("/prompt", handler.Requests[0].RequestUri!.AbsolutePath);
        using var doc = JsonDocument.Parse(handler.RequestBodies[0]!);
        Assert.Equal("Test", doc.RootElement.GetProperty("prompt").GetProperty("1").GetProperty("class_type").GetString());
    }

    [Fact]
    public async Task SubmitAsync_IncludesClientId_WhenProvided()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, "{\"prompt_id\":\"abc-123\"}");

        await client.SubmitAsync("http://127.0.0.1:8188", new Dictionary<string, object>(),
            clientId: "session-xyz");

        using var doc = JsonDocument.Parse(handler.RequestBodies[0]!);
        Assert.Equal("session-xyz", doc.RootElement.GetProperty("client_id").GetString());
    }

    [Fact]
    public void ProgressListener_ParsesComfyEvent()
    {
        var snapshot = ComfyProgressListener.TryParseProgress(
            "{\"type\":\"progress\",\"data\":{\"value\":7,\"max\":20,\"prompt_id\":\"pid-1\",\"node\":\"11\"}}");

        Assert.NotNull(snapshot);
        Assert.Equal(7, snapshot.Step);
        Assert.Equal(20, snapshot.Max);
        Assert.Equal("pid-1", snapshot.PromptId);
        Assert.Equal("11", snapshot.Node);
        Assert.Equal(35, snapshot.Percent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"type\":\"status\",\"data\":{\"value\":3,\"max\":20}}")]
    [InlineData("{\"type\":\"progress\",\"data\":{\"value\":3}}")] // 缺 max
    [InlineData("{\"type\":\"progress\",\"data\":{\"value\":3,\"max\":0}}")] // max 非法
    [InlineData("not json")]
    public void ProgressListener_IgnoresNonProgressOrMalformedEvents(string json)
        => Assert.Null(ComfyProgressListener.TryParseProgress(json));

    [Fact]
    public async Task SubmitAsync_Throws_WhenUpstreamRejects()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.BadRequest, "{\"error\":\"bad workflow\"}");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SubmitAsync("http://127.0.0.1:8188", new Dictionary<string, object>()));
        Assert.Contains("400", ex.Message);
        Assert.Contains("bad workflow", ex.Message);
    }

    [Fact]
    public async Task SubmitAsync_Throws_WhenPromptIdMissing()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, "{}");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SubmitAsync("http://127.0.0.1:8188", new Dictionary<string, object>()));
        Assert.Contains("prompt_id", ex.Message);
    }

    // ---------------- 轮询 ----------------

    [Fact]
    public async Task PollAsync_NotCompleted_ReturnsNull()
    {
        var (client, handler) = CreateClient();

        foreach (var body in new[] { "{}", "{\"pid-1\":{}}", "{\"pid-1\":{\"status\":{\"completed\":false},\"outputs\":{}}}" })
        {
            handler.Handler = (_, _) => Json(HttpStatusCode.OK, body);
            Assert.Null(await client.PollAsync("http://127.0.0.1:8188", "pid-1"));
        }
    }

    [Fact]
    public async Task PollAsync_Completed_CollectsImagesAndVideos()
    {
        const string body = """
        {
          "pid-1": {
            "status": { "completed": true, "status_str": "success" },
            "outputs": {
              "6": { "images": [ { "filename": "a.png", "subfolder": "", "type": "output" } ] },
              "11": { "videos": [ { "filename": "b.mp4", "subfolder": "v", "type": "output" } ],
                      "gifs": [ { "filename": "c.mp4", "subfolder": "", "type": "output" } ] }
            }
          }
        }
        """;
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, body);

        var result = await client.PollAsync("http://127.0.0.1:8188", "pid-1");

        Assert.NotNull(result);
        Assert.False(result!.IsError);
        Assert.Equal(3, result.Files.Count);
        Assert.Contains(result.Files, f => f is { Filename: "a.png", Subfolder: "", Type: "output" });
        Assert.Contains(result.Files, f => f is { Filename: "b.mp4", Subfolder: "v" });
        Assert.Contains(result.Files, f => f is { Filename: "c.mp4" });
    }

    [Fact]
    public async Task PollAsync_UpstreamError_ReturnsErrorResult()
    {
        const string body = """
        {
          "pid-1": {
            "status": { "status_str": "error", "completed": false,
                        "messages": [ [ "execution_error", { "exception_message": "CUDA out of memory" } ] ] },
            "outputs": {}
          }
        }
        """;
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, body);

        var result = await client.PollAsync("http://127.0.0.1:8188", "pid-1");

        Assert.NotNull(result);
        Assert.True(result!.IsError);
        Assert.Contains("CUDA out of memory", result.Error);
    }

    [Fact]
    public async Task PollAsync_TransientFailures_ReturnNullInsteadOfThrowing()
    {
        var (client, handler) = CreateClient();

        handler.Handler = (_, _) => Json(HttpStatusCode.InternalServerError, "");
        Assert.Null(await client.PollAsync("http://127.0.0.1:8188", "pid-1"));

        handler.Handler = (_, _) => throw new TaskCanceledException("HttpClient timeout");
        Assert.Null(await client.PollAsync("http://127.0.0.1:8188", "pid-1"));

        handler.Handler = (_, _) => throw new HttpRequestException("reset");
        Assert.Null(await client.PollAsync("http://127.0.0.1:8188", "pid-1"));
    }

    [Fact]
    public async Task PollAsync_ExternalCancellation_Propagates()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => throw new TaskCanceledException("cancelled");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.PollAsync("http://127.0.0.1:8188", "pid-1", cts.Token));
    }

    // ---------------- 取文件 ----------------

    [Fact]
    public async Task GetFileAsync_EscapesQueryParameters()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([9, 8, 7])
        });

        var bytes = await client.GetFileAsync("http://127.0.0.1:8188", new StudioComfyFile("out 1 图.png", "sub dir", "output"));

        Assert.Equal(new byte[] { 9, 8, 7 }, bytes);
        var uri = handler.Requests[0].RequestUri!.AbsoluteUri;
        Assert.Contains("/view?", uri);
        Assert.Contains("filename=out%201%20", uri);
        Assert.Contains("subfolder=sub%20dir", uri);
        Assert.Contains("type=output", uri);
    }

    private static (ComfyStudioComfyClient Client, StubHttpHandler Handler) CreateClient(
        Action<ComfyStudioOptions>? configure = null)
    {
        var options = new ComfyStudioOptions();
        configure?.Invoke(options);
        var handler = new StubHttpHandler();
        var client = new ComfyStudioComfyClient(
            new StubHttpClientFactory(handler),
            NullLogger<ComfyStudioComfyClient>.Instance,
            Options.Create(options));
        return (client, handler);
    }

    private static Task<HttpResponseMessage> Json(HttpStatusCode status, string body)
        => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
}

/// <summary>OVMS 视觉客户端（ComfyStudioVisionClient）测试：请求体构造与响应解析。</summary>
public sealed class ComfyStudioVisionClientTests
{
    [Fact]
    public async Task Probe_ReturnsTrue_OnModelsEndpoint()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, "{\"data\":[]}");

        Assert.True(await client.ProbeAsync());
        Assert.Equal("/v1/models", handler.Requests[0].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Probe_ReturnsFalse_OnFailure()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => throw new HttpRequestException("refused");

        Assert.False(await client.ProbeAsync());
    }

    [Fact]
    public async Task DescribeAsync_BuildsOpenAiCompatibleRequest()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK,
            "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"一只橘猫\"}}]}");

        var text = await client.DescribeAsync("这是什么？", [StudioHost.TinyPng()]);

        Assert.Equal("一只橘猫", text);
        Assert.Equal("/v1/chat/completions", handler.Requests[0].RequestUri!.AbsolutePath);
        using var doc = JsonDocument.Parse(handler.RequestBodies[0]!);
        Assert.Equal("qwen3-vl-4b", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(1024, doc.RootElement.GetProperty("max_tokens").GetInt32());
        var message = doc.RootElement.GetProperty("messages")[0];
        Assert.Equal("user", message.GetProperty("role").GetString());
        var content = message.GetProperty("content");
        Assert.Contains(content.EnumerateArray(), c =>
            c.GetProperty("type").GetString() == "text" && c.GetProperty("text").GetString() == "这是什么？");
        Assert.Contains(content.EnumerateArray(), c =>
            c.GetProperty("type").GetString() == "image_url" &&
            c.GetProperty("image_url").GetProperty("url").GetString()!.StartsWith("data:image/png;base64,"));
    }

    [Fact]
    public async Task DescribeAsync_MultipleImages_AddsOrderingHint()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK,
            "{\"choices\":[{\"message\":{\"content\":\"视频描述\"}}]}");

        await client.DescribeAsync("描述视频", [StudioHost.TinyPng(), StudioHost.TinyPng(), StudioHost.TinyPng()]);

        using var doc = JsonDocument.Parse(handler.RequestBodies[0]!);
        var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToList();
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Contains("按时间顺序", content[0].GetProperty("text").GetString());
        Assert.Equal(5, content.Count); // 1 段时序说明 + 1 个问题 + 3 张图
    }

    [Fact]
    public async Task DescribeAsync_BlankQuestion_UsesDefaultPrompt()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");

        await client.DescribeAsync("   ", [StudioHost.TinyPng()]);

        // 请求体里的中文被序列化成 \uXXXX，必须解析 JSON 后断言（直接匹配原文会误判）
        using var doc = JsonDocument.Parse(handler.RequestBodies[0]!);
        var texts = doc.RootElement.GetProperty("messages")[0].GetProperty("content")
            .EnumerateArray()
            .Where(c => c.GetProperty("type").GetString() == "text")
            .Select(c => c.GetProperty("text").GetString())
            .ToList();
        Assert.Contains(texts, t => t == "请描述这张图片的内容。");
    }

    [Theory]
    [InlineData("png", "image/png")]
    [InlineData("jpeg", "image/jpeg")]
    [InlineData("gif", "image/gif")]
    [InlineData("webp", "image/webp")]
    public async Task DescribeAsync_SniffsImageMimeFromMagicBytes(string kind, string expectedMime)
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");

        var bytes = kind switch
        {
            "jpeg" => StudioHost.TinyJpeg(),
            "gif" => StudioHost.TinyGif(),
            "webp" => Encoding.ASCII.GetBytes("RIFF\0\0\0\0WEBPVP8 ").Concat(new byte[8]).ToArray(),
            _ => StudioHost.TinyPng()
        };

        await client.DescribeAsync("看图", [bytes]);

        Assert.Contains($"data:{expectedMime};base64,", handler.RequestBodies[0]!);
    }

    [Fact]
    public async Task DescribeAsync_NoImages_Throws()
    {
        var (client, _) = CreateClient();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => client.DescribeAsync("看图", []));
        Assert.Contains("至少一张图片", ex.Message);
    }

    [Fact]
    public async Task DescribeAsync_HttpError_ThrowsWithBodyExcerpt()
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.InternalServerError, "{\"error\":\"model not loaded\"}");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DescribeAsync("看图", [StudioHost.TinyPng()]));
        Assert.Contains("500", ex.Message);
        Assert.Contains("model not loaded", ex.Message);
    }

    [Theory]
    [InlineData("{\"choices\":[]}")]
    [InlineData("{}")]
    [InlineData("not json at all")]
    [InlineData("{\"choices\":[{\"message\":{}}]}")]
    public async Task DescribeAsync_MalformedResponse_ThrowsReadableError(string body)
    {
        var (client, handler) = CreateClient();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, body);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DescribeAsync("看图", [StudioHost.TinyPng()]));
        Assert.Contains("choices[0].message.content", ex.Message);
    }

    [Fact]
    public void ParseContent_ReturnsEmptyString_ForNullContent()
    {
        // 少数 OpenAI 兼容实现会返回 content: null（纯工具调用），这里当作空文本而不是抛错
        Assert.Equal("", ComfyStudioVisionClient.ParseContent("{\"choices\":[{\"message\":{\"content\":null}}]}"));
    }

    [Fact]
    public void DetectMime_RecognisesSupportedFormats()
    {
        Assert.Equal("image/png", ComfyStudioVisionClient.DetectMime(StudioHost.TinyPng()));
        Assert.Equal("image/jpeg", ComfyStudioVisionClient.DetectMime(StudioHost.TinyJpeg()));
        Assert.Equal("image/gif", ComfyStudioVisionClient.DetectMime(StudioHost.TinyGif()));
        Assert.Equal("image/png", ComfyStudioVisionClient.DetectMime([1, 2, 3]));
    }

    private static (ComfyStudioVisionClient Client, StubHttpHandler Handler) CreateClient(
        Action<ComfyStudioOptions>? configure = null)
    {
        var options = new ComfyStudioOptions { MlxVisionUrl = "" };
        configure?.Invoke(options);
        var handler = new StubHttpHandler();
        var client = new ComfyStudioVisionClient(
            new StubHttpClientFactory(handler),
            NullLogger<ComfyStudioVisionClient>.Instance,
            Options.Create(options));
        return (client, handler);
    }

    private static Task<HttpResponseMessage> Json(HttpStatusCode status, string body)
        => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
}
