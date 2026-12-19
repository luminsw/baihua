using System.Net;
using System.Text;
using System.Text.Json;
using Baihua.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Baihua.Family.Tests.Services.Studio;

/// <summary>多平台视觉端点解析、回退与工作台启停路由。</summary>
public sealed class VisionEndpointRoutingTests
{
    // ---------------- 解析 ----------------

    [Fact]
    public void Resolve_DefaultOptions_DependsOnPlatform()
    {
        var options = new ComfyStudioOptions();

        var mac = VisionEndpointResolver.Resolve(options, "macos");
        Assert.Equal(["mlx-vlm", "ovms"], mac.Select(e => e.Id).ToArray());
        Assert.Equal(8011, mac[0].TryGetPort());
        Assert.Equal("mlx-community/Qwen3-VL-4B-Instruct-4bit", mac[0].Model);
        Assert.Equal("mlx-vlm", mac[0].Runtime);
        Assert.True(mac[0].IsLocal);
        Assert.Equal(8000, mac[1].TryGetPort());
        Assert.Equal("ovms", mac[1].Runtime);

        var windows = VisionEndpointResolver.Resolve(options, "windows");
        Assert.Equal(["ovms"], windows.Select(e => e.Id).ToArray());
        var linux = VisionEndpointResolver.Resolve(options, "linux");
        Assert.Equal(["ovms"], linux.Select(e => e.Id).ToArray());
    }

    [Fact]
    public void Resolve_DefaultOptions_EmptyMlxUrl_LeavesOnlyOvmsOnMac()
    {
        var options = new ComfyStudioOptions { MlxVisionUrl = "" };

        var mac = VisionEndpointResolver.Resolve(options, "macos");
        Assert.Single(mac);
        Assert.Equal("ovms", mac[0].Id);
    }

    [Fact]
    public void Resolve_ExplicitEndpoints_FiltersPlatformSortsByPriorityAndNormalizes()
    {
        var options = new ComfyStudioOptions
        {
            VisionTimeoutMinutes = 10,
            VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "disabled", BaseUrl = "http://127.0.0.1:9000", Model = "off",
                    Priority = 0, Enabled = false
                },
                new VisionEndpointOption
                {
                    Id = "remote-win", Label = "远程 Windows", BaseUrl = "https://vision.example.com/v1/",
                    Model = "remote-vl", Platforms = ["win"], Priority = 1,
                    Runtime = "", ApiKey = " secret-token ", TimeoutMinutes = 2
                },
                new VisionEndpointOption
                {
                    Id = "mlx-vlm", Label = "本机 MLX", BaseUrl = "http://127.0.0.1:8011/",
                    Model = "mlx-vl", Platforms = ["darwin", "osx"], Priority = 5,
                    Runtime = "mlx-vlm"
                },
                new VisionEndpointOption
                {
                    Id = "any-local", BaseUrl = "http://localhost:8020", Model = "any",
                    Platforms = ["*"], Priority = 2
                },
                new VisionEndpointOption
                {
                    Id = "all-default", BaseUrl = "http://192.0.2.10:8000", Model = "all",
                    Priority = 50, Runtime = "ovms"
                }
            ]
        };

        var mac = VisionEndpointResolver.Resolve(options, "macos");
        Assert.Equal(["any-local", "mlx-vlm", "all-default"], mac.Select(e => e.Id).ToArray());
        Assert.Equal("http://127.0.0.1:8011", mac[1].BaseUrl);
        Assert.Equal("本机 MLX", mac[1].Label);
        Assert.Equal(TimeSpan.FromMinutes(10), mac[1].Timeout);

        var windows = VisionEndpointResolver.Resolve(options, "windows");
        Assert.Equal(["remote-win", "any-local", "all-default"], windows.Select(e => e.Id).ToArray());
        var remote = windows[0];
        Assert.Equal("https://vision.example.com/v1", remote.BaseUrl);
        Assert.Equal("secret-token", remote.ApiKey);
        Assert.False(remote.IsLocal);
        Assert.Equal(TimeSpan.FromMinutes(2), remote.Timeout);
        Assert.Equal("chat/completions", remote.RelativePath("chat/completions"));
        Assert.Equal("models", remote.RelativePath("models"));
        Assert.Equal(8020, windows[1].TryGetPort());
        Assert.Equal(8000, windows[2].TryGetPort());
    }

    [Fact]
    public void Resolve_ExplicitEndpoints_NoPlatformMatch_ThrowsReadableError()
    {
        var options = new ComfyStudioOptions
        {
            VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "ovms", BaseUrl = "http://127.0.0.1:8000", Model = "qwen3-vl-4b",
                    Platforms = ["windows"]
                }
            ]
        };

        var ex = Assert.Throws<InvalidOperationException>(() => VisionEndpointResolver.Resolve(options, "macos"));
        Assert.Contains("VisionEndpoints", ex.Message);
        Assert.Contains("macos", ex.Message);
    }

    [Fact]
    public void Resolve_ExplicitEndpoints_InvalidBaseUrl_ThrowsReadableError()
    {
        var options = new ComfyStudioOptions
        {
            VisionEndpoints =
            [
                new VisionEndpointOption { Id = "bad", BaseUrl = "not-a-url", Model = "m" }
            ]
        };

        var ex = Assert.Throws<InvalidOperationException>(() => VisionEndpointResolver.Resolve(options, "macos"));
        Assert.Contains("BaseUrl", ex.Message);
        Assert.Contains("bad", ex.Message);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8000", "v1/chat/completions")]
    [InlineData("http://127.0.0.1:8000/", "v1/chat/completions")]
    [InlineData("http://127.0.0.1:8000/v1", "chat/completions")]
    [InlineData("http://127.0.0.1:8000/v1/", "chat/completions")]
    [InlineData("http://127.0.0.1:8000/openai/v1", "chat/completions")]
    public void RelativePath_AcceptsBaseUrlWithOrWithoutV1(string baseUrl, string expected)
    {
        var endpoint = new VisionEndpoint("e", "E", baseUrl.TrimEnd('/'), "m", 1, TimeSpan.FromMinutes(1), "", "", true);
        Assert.Equal(expected, endpoint.RelativePath("chat/completions"));
    }

    [Theory]
    [InlineData("mac", "macos")]
    [InlineData("OSX", "macos")]
    [InlineData("darwin", "macos")]
    [InlineData("Win32", "windows")]
    [InlineData("linux", "linux")]
    public void NormalizePlatform_HandlesAliases(string raw, string expected)
    {
        Assert.Equal(expected, VisionEndpointResolver.NormalizePlatform(raw));
        Assert.True(VisionEndpointResolver.MatchesPlatform([raw], expected));
    }

    // ---------------- 客户端回退 ----------------

    [Fact]
    public async Task DescribeDetailedAsync_FallsBackOnConnectionFailure_AndSendsBearer()
    {
        var (client, handler) = CreateClient(options =>
        {
            options.VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "mlx-vlm", Label = "MLX 视觉模型", BaseUrl = "http://127.0.0.1:8011",
                    Model = "mlx-model", Priority = 10, Runtime = "mlx-vlm", ApiKey = "secret"
                },
                new VisionEndpointOption
                {
                    Id = "ovms", Label = "OVMS", BaseUrl = "http://127.0.0.1:8000",
                    Model = "ovms-model", Priority = 20, Runtime = "ovms"
                }
            ];
        });
        handler.Handler = (request, _) =>
        {
            if (request.RequestUri!.Port == 8011)
                throw new HttpRequestException("Connection refused");
            return Json(HttpStatusCode.OK, Completion("回退成功"));
        };

        var result = await client.DescribeDetailedAsync("看图", [StudioHost.TinyPng()]);

        Assert.Equal("回退成功", result.Text);
        Assert.Equal("ovms", result.Endpoint.Id);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(8011, handler.Requests[0].RequestUri!.Port);
        Assert.Equal(8000, handler.Requests[1].RequestUri!.Port);
        Assert.Equal("Bearer secret", handler.Requests[0].Headers.Authorization?.ToString());
        Assert.Null(handler.Requests[1].Headers.Authorization);
        using var first = JsonDocument.Parse(handler.RequestBodies[0]!);
        Assert.Equal("mlx-model", first.RootElement.GetProperty("model").GetString());
        using var second = JsonDocument.Parse(handler.RequestBodies[1]!);
        Assert.Equal("ovms-model", second.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task DescribeDetailedAsync_FallsBackOnHttpError()
    {
        var (client, handler) = CreateClient(options =>
        {
            options.VisionEndpoints =
            [
                new VisionEndpointOption { Id = "mlx-vlm", BaseUrl = "http://127.0.0.1:8011", Model = "m1", Priority = 10 },
                new VisionEndpointOption { Id = "ovms", BaseUrl = "http://127.0.0.1:8000", Model = "m2", Priority = 20 }
            ];
        });
        handler.Handler = (request, _) => request.RequestUri!.Port == 8011
            ? Json(HttpStatusCode.InternalServerError, "{\"error\":\"model not loaded\"}")
            : Json(HttpStatusCode.OK, Completion("ok"));

        var result = await client.DescribeDetailedAsync("看图", [StudioHost.TinyPng()]);

        Assert.Equal("ok", result.Text);
        Assert.Equal("ovms", result.Endpoint.Id);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task DescribeDetailedAsync_AllEndpointsFail_AggregatesReadableError()
    {
        var (client, handler) = CreateClient(options =>
        {
            options.VisionEndpoints =
            [
                new VisionEndpointOption { Id = "mlx-vlm", Label = "MLX 视觉模型", BaseUrl = "http://127.0.0.1:8011", Model = "m1", Priority = 10 },
                new VisionEndpointOption { Id = "ovms", Label = "OVMS", BaseUrl = "http://127.0.0.1:8000", Model = "m2", Priority = 20 }
            ];
        });
        handler.Handler = (request, _) => request.RequestUri!.Port == 8011
            ? throw new HttpRequestException("Connection refused")
            : Json(HttpStatusCode.InternalServerError, "{\"error\":\"model not loaded\"}");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DescribeDetailedAsync("看图", [StudioHost.TinyPng()]));

        Assert.Contains("所有视觉模型端点均调用失败", ex.Message);
        Assert.Contains("MLX 视觉模型", ex.Message);
        Assert.Contains("OVMS", ex.Message);
        Assert.Contains("无法连接", ex.Message);
        Assert.Contains("500", ex.Message);
        Assert.Contains("model not loaded", ex.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task DescribeDetailedAsync_AllTimeouts_AggregateTimeoutMessage()
    {
        var (client, handler) = CreateClient(options =>
        {
            options.VisionEndpoints =
            [
                new VisionEndpointOption { Id = "mlx-vlm", BaseUrl = "http://127.0.0.1:8011", Model = "m1", Priority = 10 },
                new VisionEndpointOption { Id = "ovms", BaseUrl = "http://127.0.0.1:8000", Model = "m2", Priority = 20 }
            ];
        });
        handler.Handler = (_, _) => throw new TaskCanceledException("timeout");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DescribeDetailedAsync("看图", [StudioHost.TinyPng()]));

        Assert.Contains("所有视觉模型端点均调用失败", ex.Message);
        Assert.Contains("请求超时", ex.Message);
    }

    [Fact]
    public async Task DescribeDetailedAsync_CallerCancellation_DoesNotTryEndpoints()
    {
        var (client, handler) = CreateClient();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.DescribeDetailedAsync("看图", [StudioHost.TinyPng()], cts.Token));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ProbeAsync_TriesEndpointsInPriorityOrder()
    {
        var (client, handler) = CreateClient(options =>
        {
            options.VisionEndpoints =
            [
                new VisionEndpointOption { Id = "mlx-vlm", BaseUrl = "http://127.0.0.1:8011", Model = "m1", Priority = 10 },
                new VisionEndpointOption { Id = "ovms", BaseUrl = "http://127.0.0.1:8000", Model = "m2", Priority = 20 }
            ];
        });
        handler.Handler = (request, _) => request.RequestUri!.Port == 8011
            ? Json(HttpStatusCode.ServiceUnavailable, "{}")
            : Json(HttpStatusCode.OK, "{\"data\":[]}");

        Assert.True(await client.ProbeAsync());
        Assert.Equal([8011, 8000], handler.Requests.Select(r => r.RequestUri!.Port).ToArray());
        Assert.All(handler.Requests, r => Assert.Equal("/v1/models", r.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task DescribeDetailedAsync_BaseUrlWithV1_DoesNotDuplicateV1()
    {
        var (client, handler) = CreateClient(options =>
        {
            options.VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "remote", BaseUrl = "http://127.0.0.1:9000/v1", Model = "remote-vl", Priority = 1
                }
            ];
        });
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, Completion("远程结果"));

        var result = await client.DescribeDetailedAsync("看图", [StudioHost.TinyPng()]);

        Assert.Equal("远程结果", result.Text);
        Assert.Equal("/v1/chat/completions", handler.Requests[0].RequestUri!.AbsolutePath);
    }

    // ---------------- 工作台状态与启停 ----------------

    [Fact]
    public async Task GetStatus_VisionEndpoint_UsesPrimaryPortAndGroup()
    {
        await using var mlx = new FakeOvmsServer { Reply = "ok" };
        using var host = new StudioHost(o =>
        {
            o.VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "mlx-vlm", Label = "MLX 视觉模型", BaseUrl = mlx.BaseUrl,
                    Model = "mlx-community/Qwen3-VL-4B-Instruct-4bit", Priority = 10, Runtime = "mlx-vlm"
                }
            ];
        });
        var svc = host.CreateService();

        var status = await svc.GetStatusAsync();

        var vision = status.Services["vision"];
        Assert.True(vision.Ready);
        Assert.Equal(new Uri(mlx.BaseUrl).Port, vision.Port);
        Assert.Equal("mlx-vlm", vision.Group);
        Assert.Equal("视觉理解", vision.Label);
    }

    [Fact]
    public async Task StopService_VisionRemoteEndpoint_SkipsWithoutKilling()
    {
        using var host = new StudioHost(o =>
        {
            o.VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "remote", Label = "远程视觉", BaseUrl = "https://vision.example.com",
                    Model = "remote-vl", Runtime = "ovms", Priority = 10
                }
            ];
        });
        var svc = host.CreateService();

        // 远程端点后端不能也不应停止：跳过而非抛错，避免误杀外部服务。
        var result = await svc.StopServiceAsync("vision");
        Assert.True(result.Ok);
        Assert.Contains("外部管理", result.Message);
    }

    [Fact]
    public async Task StopService_VisionExternalRuntime_SkipsWithoutSpawning()
    {
        using var host = new StudioHost(o =>
        {
            o.VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "custom", Label = "自定义端点", BaseUrl = "http://127.0.0.1:9999",
                    Model = "m", Runtime = "", Priority = 10
                }
            ];
        });
        var svc = host.CreateService();

        // 外部管理端点（Runtime 留空）后端不拉起/停止进程；未配 bh 脚本也不应抛 FileNotFound。
        var result = await svc.StopServiceAsync("vision");
        Assert.True(result.Ok);
        Assert.Contains("外部管理", result.Message);
    }

    [Fact]
    public async Task StartService_VisionExternalRuntime_DoesNotSpawnBh()
    {
        using var host = new StudioHost(o =>
        {
            o.VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "external", Label = "外部兼容端点", BaseUrl = "http://127.0.0.1:9999",
                    Model = "m", Runtime = "external", Priority = 10
                }
            ];
        });
        var svc = host.CreateService();

        var result = await svc.StartServiceAsync("vision");
        Assert.False(result.Ok);
        Assert.Contains("外部进程管理", result.Message);
    }

    [Theory]
    [InlineData("ovms", true)]
    [InlineData("mlx-vlm", true)]
    [InlineData("external", false)]
    [InlineData("", false)]
    [InlineData("vllm", false)]
    [InlineData("llama.cpp", false)]
    public void IsManagedRuntime_OnlyOvmsAndMlxVlmAreManaged(string runtime, bool managed)
    {
        Assert.Equal(managed, VisionEndpointResolver.IsManagedRuntime(runtime));
    }

    [Fact]
    public void Resolve_ExternalAliasRuntime_NormalizedAndNotManaged()
    {
        var options = new ComfyStudioOptions
        {
            VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "ext", BaseUrl = "http://127.0.0.1:9999", Model = "m",
                    Runtime = "openai-compatible", Platforms = ["*"], Priority = 10
                }
            ]
        };

        var ep = VisionEndpointResolver.Resolve(options, "windows")[0];
        Assert.Equal("external", ep.Runtime);
        Assert.False(VisionEndpointResolver.IsManagedRuntime(ep.Runtime));
        Assert.True(ep.IsLocal);
    }

    [Fact]
    public async Task VisionService_StartAndStop_InvokesRuntimeSpecificBhCommand()
    {
        using var host = new StudioHost();
        var argsFile = Path.Combine(host.DataDir, "bh-args.txt");
        var scriptPath = Path.Combine(host.DataDir, OperatingSystem.IsWindows() ? "fake-bh.ps1" : "fake-bh.sh");
        File.WriteAllText(scriptPath, OperatingSystem.IsWindows()
            ? $"Set-Content -Path '{argsFile}' -Value ($args -join ' ')\n"
            : $"#!/bin/bash\nprintf '%s' \"$*\" > '{argsFile}'\n");
        host.Options.BhScript = scriptPath;
        host.Options.VisionEndpoints =
        [
            new VisionEndpointOption
            {
                Id = "mlx-vlm", Label = "MLX 视觉模型", BaseUrl = "http://127.0.0.1:1",
                Model = "mlx-vl", Priority = 10, Runtime = "mlx-vlm"
            }
        ];
        var svc = host.CreateService();

        var start = await svc.StartServiceAsync("vision");
        Assert.True(start.Ok);
        Assert.Equal("mlx-vlm start", File.ReadAllText(argsFile).Trim());

        var stop = await svc.StopServiceAsync("vision");
        Assert.True(stop.Ok);
        Assert.Equal("mlx-vlm stop", File.ReadAllText(argsFile).Trim());
    }

    [Fact]
    public async Task VisionService_StartAndStop_OvmsRuntimeInvokesBhOvms()
    {
        using var host = new StudioHost();
        var argsFile = Path.Combine(host.DataDir, "bh-args.txt");
        var scriptPath = Path.Combine(host.DataDir, OperatingSystem.IsWindows() ? "fake-bh.ps1" : "fake-bh.sh");
        File.WriteAllText(scriptPath, OperatingSystem.IsWindows()
            ? $"Set-Content -Path '{argsFile}' -Value ($args -join ' ')\n"
            : $"#!/bin/bash\nprintf '%s' \"$*\" > '{argsFile}'\n");
        host.Options.BhScript = scriptPath;
        host.Options.VisionEndpoints =
        [
            new VisionEndpointOption
            {
                Id = "ovms", Label = "OVMS", BaseUrl = "http://127.0.0.1:1",
                Model = "qwen3-vl-4b", Priority = 20, Runtime = "ovms"
            }
        ];
        var svc = host.CreateService();

        await svc.StartServiceAsync("vision");
        Assert.Equal("ovms start", File.ReadAllText(argsFile).Trim());

        await svc.StopServiceAsync("vision");
        Assert.Equal("ovms stop", File.ReadAllText(argsFile).Trim());
    }

    // ---------------- 辅助 ----------------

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

    private static string Completion(string content)
        => JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { role = "assistant", content } } }
        });

    private static Task<HttpResponseMessage> Json(HttpStatusCode status, string body)
        => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
}
