extern alias webui;

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using Baihua.Contracts;
using Baihua.Contracts.Logging;
using Baihua.Contracts.Metrics;
using Baihua.Modules.Family.Controllers;
using Baihua.Modules.Family.Services;
using Baihua.Server.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Logging;

/// <summary>
/// 日志/指标观测链路回归测试：关联 ID 落盘、异常完整性、配置跨重启持久化、
/// 日志查询安全过滤，以及 Server/WebUI 中间件的错误与耗时记录。
/// </summary>
[Collection(ProcessEnvCollection.Name)]
public class LoggingObservabilityTests : IDisposable
{
    private readonly string _tempHome;
    private readonly Dictionary<string, string?> _savedEnv = new();
    private static readonly string[] ManagedEnvVars =
    {
        "BAIHUA_HOME",
        "OpenObserve__WebUrl", "OpenObserve__User", "OpenObserve__Password",
        "OpenObserve:WebUrl", "OpenObserve:User", "OpenObserve:Password",
        "BAIHUA_SLOW_REQUEST_MS"
    };

    public LoggingObservabilityTests()
    {
        foreach (var name in ManagedEnvVars)
        {
            _savedEnv[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }

        _tempHome = Path.Combine(Path.GetTempPath(), "bh-logtests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempHome);
        Environment.SetEnvironmentVariable("BAIHUA_HOME", _tempHome);
        BaihuaPaths.Reset();
    }

    public void Dispose()
    {
        foreach (var kv in _savedEnv)
            Environment.SetEnvironmentVariable(kv.Key, kv.Value);
        BaihuaPaths.Reset();
        try { if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, exception, formatter(state, exception)));
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public HttpRequestMessage? LastRequest { get; private set; }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return _handler(request, cancellationToken);
        }
    }

    // ---------- JsonLineLogger ----------

    [Fact]
    public void JsonLineLogger_WritesCorrelationIdFromScope_AndFullExceptionWithInner()
    {
        var logDir = BaihuaPaths.Logs;
        using (var factory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.Services.AddSingleton<ILoggerProvider>(_ => new JsonLineLoggerProvider(
                logDir, "baihua-server", retentionDays: 7,
                globalMinimumLevel: LogLevel.Information,
                categoryFilters: new Dictionary<string, LogLevel>
                {
                    { "Microsoft.AspNetCore", LogLevel.Warning }
                },
                flushIntervalMs: 10));
        }))
        {
            var logger = factory.CreateLogger("Baihua.Test");
            using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = "cid-abc-123" }))
            {
                try
                {
                    throw new InvalidOperationException("outer failure", new ArgumentException("inner cause"));
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "boom {Value}", 42);
                }
            }

            var aspnetLogger = factory.CreateLogger("Microsoft.AspNetCore.Test");
            aspnetLogger.LogInformation("aspnet info should be filtered");
            aspnetLogger.LogWarning("aspnet warning kept");
        }

        var path = Path.Combine(logDir, $"baihua-server-{DateTime.Now:yyyyMMdd}.log");
        Assert.True(File.Exists(path));
        var lines = File.ReadAllLines(path);
        Assert.NotEmpty(lines);

        var entries = lines.Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

        var boom = entries.Single(e => e.GetProperty("Msg").GetString() == "boom 42");
        Assert.Equal("ERR", boom.GetProperty("Level").GetString());
        Assert.Equal("cid-abc-123", boom.GetProperty("Cid").GetString());
        Assert.Equal("InvalidOperationException", boom.GetProperty("Err").GetString());
        Assert.Equal("outer failure", boom.GetProperty("ErrMsg").GetString());
        var stack = boom.GetProperty("Stack").GetString() ?? "";
        Assert.Contains("ArgumentException", stack);
        Assert.Contains("inner cause", stack);
        Assert.Equal(42, boom.GetProperty("Props").GetProperty("Value").GetInt32());

        Assert.DoesNotContain(entries, e => e.TryGetProperty("Msg", out var m) &&
            m.GetString() == "aspnet info should be filtered");
        var warning = entries.Single(e => e.GetProperty("Msg").GetString() == "aspnet warning kept");
        Assert.Equal("WARN", warning.GetProperty("Level").GetString());
    }

    // ---------- LogSinkConfigStore / LogSinkConfigService ----------

    [Fact]
    public void LogSinkConfigStore_SaveLoadResolve_PriorityAndPermissions()
    {
        Assert.Equal(Path.Combine(_tempHome, "config", "logsink.config.json"), LogSinkConfigStore.ConfigPath);

        LogSinkConfigStore.Save(new OpenObserveConfig
        {
            WebUrl = " http://file-oo:5082 ",
            User = "file-user",
            Password = "file-pass"
        });

        Assert.True(File.Exists(LogSinkConfigStore.ConfigPath));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(LogSinkConfigStore.ConfigPath);
            var forbidden = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            Assert.Equal((UnixFileMode)0, mode & forbidden);
        }

        var loaded = LogSinkConfigStore.Load();
        Assert.Equal("http://file-oo:5082", loaded.WebUrl);
        Assert.Equal("file-user", loaded.User);
        Assert.Equal("file-pass", loaded.Password);

        var appConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenObserve:WebUrl"] = "http://app-oo:5082",
                ["OpenObserve:User"] = "app-user",
                ["OpenObserve:Password"] = "app-pass"
            })
            .Build();

        // 配置文件高于 appsettings
        var resolved = LogSinkConfigStore.Resolve(appConfig);
        Assert.Equal("http://file-oo:5082", resolved.WebUrl);
        Assert.Equal("file-user", resolved.User);
        Assert.Equal("file-pass", resolved.Password);

        // 环境变量高于配置文件
        Environment.SetEnvironmentVariable("OpenObserve__User", "env-user");
        Environment.SetEnvironmentVariable("OpenObserve__Password", "env-pass");
        var envResolved = LogSinkConfigStore.Resolve(appConfig);
        Assert.Equal("http://file-oo:5082", envResolved.WebUrl);
        Assert.Equal("env-user", envResolved.User);
        Assert.Equal("env-pass", envResolved.Password);

        // 配置文件字段留空则回退 appsettings；全空时 appsettings 生效
        LogSinkConfigStore.Save(new OpenObserveConfig());
        Environment.SetEnvironmentVariable("OpenObserve__User", null);
        Environment.SetEnvironmentVariable("OpenObserve__Password", null);
        var fallback = LogSinkConfigStore.Resolve(appConfig);
        Assert.Equal("http://app-oo:5082", fallback.WebUrl);
        Assert.Equal("app-user", fallback.User);
        Assert.Equal("app-pass", fallback.Password);
    }

    [Fact]
    public void LogSinkConfigService_UpdatePersistsAndReturnsClone()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var service = new LogSinkConfigService(NullLogger<LogSinkConfigService>.Instance, config);

        service.UpdateConfig(new OpenObserveConfig
        {
            WebUrl = "http://saved:5082",
            User = "saved-user",
            Password = "saved-pass"
        });

        Assert.True(File.Exists(LogSinkConfigStore.ConfigPath));
        var saved = LogSinkConfigStore.Load();
        Assert.Equal("http://saved:5082", saved.WebUrl);
        Assert.Equal("saved-user", saved.User);
        Assert.Equal("saved-pass", saved.Password);

        var returned = service.GetConfig();
        returned.User = "mutated";
        Assert.Equal("saved-user", service.GetConfig().User);
        Assert.Equal("http://saved:5082", service.GetWebUrl());
    }

    // ---------- LogsController ----------

    private static string SerializeResult(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        return JsonSerializer.Serialize(ok.Value);
    }

    private void WriteLogFile(string fileName, params object[] entries)
    {
        Directory.CreateDirectory(BaihuaPaths.Logs);
        var path = Path.Combine(BaihuaPaths.Logs, fileName);
        File.WriteAllLines(path, entries.Select(e => JsonSerializer.Serialize(e)), new UTF8Encoding(false));
    }

    [Fact]
    public void LogsController_DefaultQuery_FiltersAndDoesNotLeakAbsolutePath()
    {
        var today = DateTime.Now.ToString("yyyyMMdd");
        WriteLogFile($"baihua-server-{today}.log",
            new { Ts = "2026-12-17 10:00:00.000", Level = "INFO", Cat = "Baihua.Info", Msg = "started" },
            new { Ts = "2026-12-17 10:00:01.000", Level = "WARN", Cat = "Baihua.Test", Msg = "slow needle", Cid = "cid-abc" },
            new { Ts = "2026-12-17 10:00:02.000", Level = "ERR", Cat = "Baihua.Test", Msg = "failed", ErrMsg = "needle in error", Props = new Dictionary<string, object> { ["CorrelationId"] = "cid-abc" } },
            new { Ts = "2026-12-17 10:00:03.000", Level = "ERR", Cat = "Baihua.Other", Msg = "other error", Cid = "cid-xyz" });

        var controller = new LogsController(NullLogger<LogsController>.Instance);

        // 默认：今天 server 日志全部返回，时间正序，且不暴露绝对路径
        var allJson = SerializeResult(controller.GetLogs(null, null, null, null, null, 100, null, null));
        Assert.DoesNotContain(BaihuaPaths.Logs, allJson);
        using (var doc = JsonDocument.Parse(allJson))
        {
            Assert.Equal(4, doc.RootElement.GetProperty("total").GetInt32());
            Assert.Equal($"baihua-server-{today}.log", doc.RootElement.GetProperty("file").GetString());
            var logs = doc.RootElement.GetProperty("logs");
            Assert.Equal(4, logs.GetArrayLength());
            Assert.Equal("started", logs[0].GetProperty("Msg").GetString());
            Assert.Equal("other error", logs[3].GetProperty("Msg").GetString());
        }

        // 级别过滤
        using (var doc = JsonDocument.Parse(SerializeResult(controller.GetLogs("WARN", null, null, null, null, 100, null, null))))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("total").GetInt32());
        }

        // search 同时匹配 Msg 与 ErrMsg
        using (var doc = JsonDocument.Parse(SerializeResult(controller.GetLogs(null, null, "needle", null, null, 100, null, null))))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("total").GetInt32());
        }

        // 类别前缀
        using (var doc = JsonDocument.Parse(SerializeResult(controller.GetLogs(null, "baihua.test", null, null, null, 100, null, null))))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("total").GetInt32());
        }

        // correlationId 匹配根 Cid 与旧格式 Props.CorrelationId（忽略大小写）
        using (var doc = JsonDocument.Parse(SerializeResult(controller.GetLogs(null, null, null, null, null, 100, null, "CID-ABC"))))
        {
            var logs = doc.RootElement.GetProperty("logs");
            Assert.Equal(2, logs.GetArrayLength());
        }

        // lines 限制只保留最近 N 条且仍为时间正序
        using (var doc = JsonDocument.Parse(SerializeResult(controller.GetLogs(null, null, null, null, null, 2, null, null))))
        {
            var logs = doc.RootElement.GetProperty("logs");
            Assert.Equal(2, logs.GetArrayLength());
            Assert.Equal("failed", logs[0].GetProperty("Msg").GetString());
            Assert.Equal("other error", logs[1].GetProperty("Msg").GetString());
        }

        // 指定 webui 文件
        WriteLogFile($"baihua-webui-{today}.log",
            new { Ts = "2026-12-17 11:00:00.000", Level = "ERR", Cat = "Baihua.Web", Msg = "web boom", Cid = "cid-web" });
        using (var doc = JsonDocument.Parse(SerializeResult(controller.GetLogs(null, null, null, null, null, 100, $"baihua-webui-{today}.log", null))))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("total").GetInt32());
            Assert.Equal("cid-web", doc.RootElement.GetProperty("logs")[0].GetProperty("Cid").GetString());
        }
    }

    [Fact]
    public void LogsController_RejectsTraversalAndListsOnlyAllowedLogFiles()
    {
        var today = DateTime.Now.ToString("yyyyMMdd");
        WriteLogFile($"baihua-server-{today}.log", new { Ts = "2026-12-17 10:00:00.000", Level = "INFO", Cat = "x", Msg = "ok" });
        WriteLogFile($"baihua-webui-{today}.log", new { Ts = "2026-12-17 10:00:00.000", Level = "INFO", Cat = "x", Msg = "ok" });
        WriteLogFile("secret.log", new { Ts = "2026-12-17 10:00:00.000", Level = "ERR", Cat = "x", Msg = "do not expose" });

        var controller = new LogsController(NullLogger<LogsController>.Instance);

        foreach (var bad in new[] { "../server.env", "/etc/passwd", "baihua-server-file.log", "foo.log", "sub/baihua-server-20261217.log" })
        {
            var result = controller.GetLogs(null, null, null, null, null, 100, bad, null);
            Assert.IsType<BadRequestObjectResult>(result);
        }

        // 合法但不存在 -> 空结果，不回显绝对路径
        var missing = controller.GetLogs(null, null, null, null, null, 100, "baihua-server-20000101.log", null);
        var missingJson = SerializeResult(missing);
        Assert.DoesNotContain(BaihuaPaths.Logs, missingJson);
        using (var doc = JsonDocument.Parse(missingJson))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("total").GetInt32());
        }

        var filesJson = SerializeResult(controller.ListLogFiles());
        using (var doc = JsonDocument.Parse(filesJson))
        {
            var names = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();
            Assert.Equal(2, names.Count);
            Assert.Contains($"baihua-server-{today}.log", names);
            Assert.Contains($"baihua-webui-{today}.log", names);
            Assert.DoesNotContain("secret.log", names);
        }
    }

    [Fact]
    public void LogsController_CleanupHistory_DeletesArchivedAndOldStructuredButKeepsActiveFiles()
    {
        var today = DateTime.Now.ToString("yyyyMMdd");
        WriteLogFile($"baihua-server-{today}.log", new { Ts = "2026-12-17 10:00:00.000", Level = "INFO", Cat = "x", Msg = "today" });
        WriteLogFile($"baihua-webui-{today}.log", new { Ts = "2026-12-17 10:00:00.000", Level = "INFO", Cat = "x", Msg = "today" });
        WriteLogFile("baihua-server-20200101.log", new { Ts = "2020-01-01 10:00:00.000", Level = "INFO", Cat = "x", Msg = "old" });
        WriteLogFile("baihua-webui-20200102.log", new { Ts = "2020-01-02 10:00:00.000", Level = "INFO", Cat = "x", Msg = "old" });

        var logsDir = BaihuaPaths.Logs;
        var redirectedActive = "server-20261217-110000.log";
        File.WriteAllText(Path.Combine(logsDir, "server.20261216-100000.log"), "old console");
        File.WriteAllText(Path.Combine(logsDir, "webui.20261217-104937.log"), "old console");
        File.WriteAllText(Path.Combine(logsDir, "server.20261217-104608.log.err"), "old stderr");
        File.WriteAllText(Path.Combine(logsDir, redirectedActive), "redirected active");
        File.WriteAllText(Path.Combine(logsDir, "active-server.txt"), Path.Combine(logsDir, redirectedActive));
        File.WriteAllText(Path.Combine(logsDir, "server.log"), "current");
        File.WriteAllText(Path.Combine(logsDir, "webui.log"), "current");
        File.WriteAllText(Path.Combine(logsDir, "startup.log"), "keep");
        File.WriteAllText(Path.Combine(logsDir, "secret.log"), "keep");
        File.WriteAllText(Path.Combine(logsDir, "baihua-server-20200101.log.bak"), "keep");

        var controller = new LogsController(NullLogger<LogsController>.Instance);
        var json = SerializeResult(controller.CleanupHistoryLogs());
        Assert.DoesNotContain(BaihuaPaths.Logs, json);
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.Equal(5, doc.RootElement.GetProperty("deletedFiles").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("failedFiles").GetInt32());
            Assert.True(doc.RootElement.GetProperty("freedBytes").GetInt64() > 0);
        }

        Assert.False(File.Exists(Path.Combine(logsDir, "baihua-server-20200101.log")));
        Assert.False(File.Exists(Path.Combine(logsDir, "baihua-webui-20200102.log")));
        Assert.False(File.Exists(Path.Combine(logsDir, "server.20261216-100000.log")));
        Assert.False(File.Exists(Path.Combine(logsDir, "webui.20261217-104937.log")));
        Assert.False(File.Exists(Path.Combine(logsDir, "server.20261217-104608.log.err")));

        Assert.True(File.Exists(Path.Combine(logsDir, $"baihua-server-{today}.log")));
        Assert.True(File.Exists(Path.Combine(logsDir, $"baihua-webui-{today}.log")));
        Assert.True(File.Exists(Path.Combine(logsDir, redirectedActive)));
        Assert.True(File.Exists(Path.Combine(logsDir, "server.log")));
        Assert.True(File.Exists(Path.Combine(logsDir, "webui.log")));
        Assert.True(File.Exists(Path.Combine(logsDir, "startup.log")));
        Assert.True(File.Exists(Path.Combine(logsDir, "secret.log")));
        Assert.True(File.Exists(Path.Combine(logsDir, "baihua-server-20200101.log.bak")));

        // 再次清理无可删文件
        var secondJson = SerializeResult(controller.CleanupHistoryLogs());
        using (var doc = JsonDocument.Parse(secondJson))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("deletedFiles").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("freedBytes").GetInt64());
        }
    }

    // ---------- Server metrics / correlation ----------

    private sealed record Measurement(string Name, Dictionary<string, object> Tags, double Value);

    private static Dictionary<string, object> CopyTags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dict = new Dictionary<string, object>();
        foreach (var kv in tags)
        {
            if (kv.Value != null) dict[kv.Key] = kv.Value;
        }
        return dict;
    }

    [Fact]
    public void ServiceMetrics_RecordHttpRequest_TagsRouteMethodAndStatus()
    {
        var measurements = new List<Measurement>();
        using var metrics = new ServiceMetrics();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == ServiceMetrics.MeterName)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((inst, value, tags, _) =>
        {
            lock (measurements) measurements.Add(new Measurement(inst.Name, CopyTags(tags), value));
        });
        listener.SetMeasurementEventCallback<double>((inst, value, tags, _) =>
        {
            lock (measurements) measurements.Add(new Measurement(inst.Name, CopyTags(tags), value));
        });
        listener.Start();

        metrics.RecordHttpRequest(123.4, true, "GET", "/api/demo/{id}", 500);

        Assert.Contains(measurements, m => m.Name == "http.request.count" &&
            m.Tags.TryGetValue("http.route", out var r) && (string)r == "/api/demo/{id}" &&
            m.Tags.TryGetValue("http.request.method", out var method) && (string)method == "GET" &&
            m.Tags.TryGetValue("http.response.status_code", out var code) && Convert.ToInt32(code) == 500);
        Assert.Contains(measurements, m => m.Name == "http.error.count" &&
            m.Tags.TryGetValue("http.route", out var r) && (string)r == "/api/demo/{id}");
        Assert.Contains(measurements, m => m.Name == "http.request.duration_ms" && Math.Abs(m.Value - 123.4) < 0.001);
    }

    [Fact]
    public async Task ServerMetricsMiddleware_UnhandledException_LogsErrorAndRecords500()
    {
        var logger = new RecordingLogger<ServiceMetricsMiddleware>();
        var middleware = new ServiceMetricsMiddleware(
            _ => throw new InvalidOperationException("server boom"), logger);
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/boom";

        using var metrics = new ServiceMetrics();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(context, metrics));
        Assert.Equal("server boom", ex.Message);

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error &&
            e.Exception is InvalidOperationException &&
            e.Message.Contains("500") && e.Message.Contains("/api/boom"));
    }

    [Fact]
    public async Task ServerMetricsMiddleware_ClientError404_LogsWarning_But401StaysDebug()
    {
        var logger = new RecordingLogger<ServiceMetricsMiddleware>();
        var middleware = new ServiceMetricsMiddleware(ctx =>
        {
            ctx.Response.StatusCode = 404;
            return Task.CompletedTask;
        }, logger);
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/missing";
        using var metrics = new ServiceMetrics();
        await middleware.InvokeAsync(context, metrics);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning &&
            e.Message.Contains("404") && e.Message.Contains("/api/missing"));

        var logger2 = new RecordingLogger<ServiceMetricsMiddleware>();
        var middleware2 = new ServiceMetricsMiddleware(ctx =>
        {
            ctx.Response.StatusCode = 401;
            return Task.CompletedTask;
        }, logger2);
        var context2 = new DefaultHttpContext();
        context2.Request.Method = "GET";
        context2.Request.Path = "/api/secret";
        await middleware2.InvokeAsync(context2, metrics);
        Assert.DoesNotContain(logger2.Entries, e => e.Level == LogLevel.Warning || e.Level == LogLevel.Error);
        Assert.Contains(logger2.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("401"));
    }

    [Fact]
    public async Task ServerMetricsMiddleware_SlowRequest_LogsWarning()
    {
        Environment.SetEnvironmentVariable("BAIHUA_SLOW_REQUEST_MS", "1");
        var logger = new RecordingLogger<ServiceMetricsMiddleware>();
        var middleware = new ServiceMetricsMiddleware(async ctx =>
        {
            await Task.Delay(25);
            ctx.Response.StatusCode = 200;
        }, logger);
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/slow";

        using var metrics = new ServiceMetrics();
        await middleware.InvokeAsync(context, metrics);

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("慢请求"));
    }

    [Fact]
    public async Task ServerCorrelationIdMiddleware_ReplacesInvalidHeader_AndSetsItems()
    {
        string? observed = null;
        var middleware = new CorrelationIdMiddleware(ctx =>
        {
            observed = ctx.Items["CorrelationId"] as string;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Headers[CorrelationIdMiddleware.HeaderName] = "../evil";

        await middleware.InvokeAsync(context);

        Assert.NotNull(observed);
        Assert.Equal(12, observed!.Length);
        Assert.NotEqual("../evil", observed);
        Assert.Equal(observed, context.Response.Headers[CorrelationIdMiddleware.HeaderName].ToString());
        Assert.Null(CorrelationIdMiddleware.NormalizeCorrelationId("../evil"));
        Assert.Null(CorrelationIdMiddleware.NormalizeCorrelationId(new string('a', 65)));
        Assert.Equal("abc-123_x.y", CorrelationIdMiddleware.NormalizeCorrelationId("abc-123_x.y"));

        // 合法客户端值透传
        string? observed2 = null;
        var middleware2 = new CorrelationIdMiddleware(ctx =>
        {
            observed2 = ctx.Items["CorrelationId"] as string;
            return Task.CompletedTask;
        });
        var context2 = new DefaultHttpContext();
        context2.Request.Headers[CorrelationIdMiddleware.HeaderName] = "client-trace.1";
        await middleware2.InvokeAsync(context2);
        Assert.Equal("client-trace.1", observed2);
    }

    // ---------- WebUI middleware / outbound handler / error collector ----------

    [Fact]
    public async Task WebRequestMetricsMiddleware_UnhandledException_LogsErrorAndNotifiesExceptionHandler()
    {
        var logger = new RecordingLogger<webui::Baihua.Web.Middleware.RequestMetricsMiddleware>();
        var middleware = new webui::Baihua.Web.Middleware.RequestMetricsMiddleware(
            _ => throw new InvalidOperationException("web boom"), logger);
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/web-boom";

        using var metrics = new webui::Baihua.Web.Services.RequestMetricsService();
        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(context, metrics));

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error &&
            e.Exception is InvalidOperationException &&
            e.Message.Contains("500") && e.Message.Contains("/web-boom"));
        var summary = metrics.GetSummary();
        Assert.Equal(1, summary.TotalRequests);
        Assert.Equal(1, summary.ErrorCount);
    }

    [Fact]
    public async Task WebCorrelationIdMiddleware_RejectsInvalidClientHeader_AndPreservesValid()
    {
        string? observed = null;
        var middleware = new webui::Baihua.Web.Middleware.CorrelationIdMiddleware(ctx =>
        {
            observed = ctx.Items["CorrelationId"] as string;
            return Task.CompletedTask;
        }, NullLogger<webui::Baihua.Web.Middleware.CorrelationIdMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Request.Headers[webui::Baihua.Web.Middleware.CorrelationIdMiddleware.CorrelationIdHeader] = "bad value\r\ninjected";
        await middleware.InvokeAsync(context);

        Assert.NotNull(observed);
        Assert.Equal(16, observed!.Length);
        Assert.DoesNotContain("injected", observed);
        Assert.Equal(observed,
            context.Response.Headers[webui::Baihua.Web.Middleware.CorrelationIdMiddleware.CorrelationIdHeader].ToString());

        string? observed2 = null;
        var middleware2 = new webui::Baihua.Web.Middleware.CorrelationIdMiddleware(ctx =>
        {
            observed2 = ctx.Items["CorrelationId"] as string;
            return Task.CompletedTask;
        }, NullLogger<webui::Baihua.Web.Middleware.CorrelationIdMiddleware>.Instance);
        var context2 = new DefaultHttpContext();
        context2.Request.Headers[webui::Baihua.Web.Middleware.CorrelationIdMiddleware.CorrelationIdHeader] = "web-trace-9";
        await middleware2.InvokeAsync(context2);
        Assert.Equal("web-trace-9", observed2);
    }

    [Fact]
    public async Task MetricsRecordingHandler_PropagatesTraceParent_AndRecordsFailures()
    {
        var apiMetrics = new webui::Baihua.Web.Services.ApiCallMetricsService();
        var logger = new RecordingLogger<webui::Baihua.Web.Middleware.MetricsRecordingHandler>();
        var stub = new StubHandler((req, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req }));
        var handler = new webui::Baihua.Web.Middleware.MetricsRecordingHandler(apiMetrics, logger)
        {
            InnerHandler = stub
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:8788") };

        using var activity = new Activity("outbound-test");
        activity.SetIdFormat(ActivityIdFormat.W3C);
        activity.Start();

        using var okResp = await client.GetAsync("/api/devices/12345");
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        Assert.NotNull(stub.LastRequest);
        Assert.Equal(activity.Id, stub.LastRequest!.Headers.GetValues("traceparent").Single());

        var okSummary = apiMetrics.GetSummary();
        Assert.Equal(1, okSummary.TotalCalls);
        Assert.Equal(1, okSummary.SuccessCount);

        // 非成功状态码记录失败并告警
        stub = new StubHandler((req, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = req }));
        handler = new webui::Baihua.Web.Middleware.MetricsRecordingHandler(apiMetrics, logger)
        {
            InnerHandler = stub
        };
        using var client2 = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:8788") };
        using var failResp = await client2.GetAsync("/api/devices/67890");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failResp.StatusCode);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning &&
            e.Message.Contains("出站 API 调用失败") && e.Message.Contains("/api/devices/67890"));

        // 异常记录失败并记录 Error
        stub = new StubHandler((_, _) => throw new HttpRequestException("connection refused"));
        handler = new webui::Baihua.Web.Middleware.MetricsRecordingHandler(apiMetrics, logger)
        {
            InnerHandler = stub
        };
        using var client3 = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:8788") };
        await Assert.ThrowsAsync<HttpRequestException>(() => client3.GetAsync("/api/vault/notes"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error &&
            e.Exception is HttpRequestException && e.Message.Contains("出站 API 调用异常"));

        var finalSummary = apiMetrics.GetSummary();
        Assert.Equal(3, finalSummary.TotalCalls);
        Assert.Equal(1, finalSummary.SuccessCount);
        Assert.Equal(2, finalSummary.ErrorCount);

        Assert.Equal("/api/devices/{id}", webui::Baihua.Web.Services.ApiCallMetricsService.NormalizeEndpoint("/api/devices/12345"));
        Assert.Equal("/api/items/{id}/x", webui::Baihua.Web.Services.ApiCallMetricsService.NormalizeEndpoint("/api/items/3f2504e0-4f89-11d3-9a0c-0305e82c3301/x"));
        Assert.Equal("/api/vault/notes", webui::Baihua.Web.Services.ApiCallMetricsService.NormalizeEndpoint("/api/vault/notes"));
    }

    [Fact]
    public void ErrorLoggerProvider_CapturesCorrelationIdFromScope()
    {
        var service = new webui::Baihua.Web.Services.ErrorLogService();
        using (var factory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(new webui::Baihua.Web.Logging.ErrorLoggerProvider(service, LogLevel.Warning));
        }))
        {
            var logger = factory.CreateLogger("Baihua.Web.Test");
            using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = "cid-err-1" }))
            {
                logger.LogWarning("warning with scope");
            }
            logger.LogInformation("info ignored by error collector");
        }

        var recent = service.GetRecentErrors(10);
        Assert.Single(recent);
        Assert.Equal("warning with scope", recent[0].Message);
        Assert.Equal("cid-err-1", recent[0].CorrelationId);
    }
}
