using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.StaticWebAssets;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Authentication;


using Polly.Extensions.Http;
using Polly;

using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

using Serilog;
using Baihua.Contracts;
using Baihua.Contracts.Devices;
using Baihua.Contracts.Logging;
using Baihua.Web.Logging;
using Baihua.Web.Middleware;
using Baihua.Web.Security;
using Baihua.Web.Services;
using System.Globalization;
using Microsoft.AspNetCore.Localization;

// 控制台/日志输出编码固定 UTF-8（.NET 默认跟随控制台代码页）：
// native cell 用 `cmd >> webui.log` 重定向 stdout/stderr，而计划任务启动的进程会拿到系统
// OEM 代码页（简中为 936/GBK）；早先从带 UTF-8 控制台的终端启动时写的却是 UTF-8 字节，
// 两种编码追加进同一个日志文件，中文就变成一半乱码。这里不依赖外部 chcp，进程内钉死 UTF-8。
try
{
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
catch (Exception)
{
    // 无控制台句柄（服务/无重定向的环境）时设置编码可能失败，不影响服务启动
}

var builder = WebApplication.CreateBuilder(args);

// 监听地址：Kestrel 端点配置 > 命令行 --urls > ASPNETCORE_URLS > 默认 5177。
// 端点配置存在时交给 Kestrel 自行绑定，避免同时 UseUrls 触发 "Overriding address(es)" 警告。
if (string.IsNullOrWhiteSpace(builder.Configuration["Kestrel:Endpoints:Http:Url"]))
{
    var urls = builder.Configuration["urls"]
        ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
        ?? "http://0.0.0.0:5177";
    builder.WebHost.UseUrls(urls);
}

// 运行期状态必须放在发布目录之外。发布目录（$BIN_DIR/webui）整体会被替换：
// macOS 的 bh deploy 走「暂存 → mv 切换 → 删旧目录」，状态若在目录内会随旧产物一起被删，
// Data Protection key 每部署一次就换新，所有已登录用户的 cookie 随即失效（被踢回授权页）。
// 统一放 BaseDirectory/../data（即 $BIN_DIR/data），发布只动 $BIN_DIR/<svc>，不会碰到它。
var stateRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "data"));
var dataProtectionKeyPath = Path.Combine(stateRoot, "dp-keys");
Directory.CreateDirectory(dataProtectionKeyPath);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeyPath))
    .SetApplicationName("WebUI.Family");

// Configure logging
builder.Logging.ClearProviders();
// 控制台只保留 Serilog 一个 provider（见下方 WriteTo.Console）：
// AddConsole() 与 Serilog 都写 stdout，native cell 会把 stdout 重定向进 webui.log，
// 于是每条日志出现两次，日志体积翻倍。
builder.Logging.AddDebug();

// 根据环境设置日志级别
builder.Logging.SetMinimumLevel(builder.Environment.IsDevelopment() ? LogLevel.Debug : LogLevel.Information);

// 减少第三方库的日志噪音
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.SignalR", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Extensions.Http", LogLevel.Warning);

// 结构化 JSON Lines 文件日志（与 Server 共用 $BAIHUA_HOME/logs，供错误日志页/排错查询）
// 用工厂注册让 DI 持有 provider 并在停机时 Dispose（刷出队列里剩余日志行）
builder.Logging.Services.AddSingleton<ILoggerProvider>(_ => new JsonLineLoggerProvider(
    BaihuaPaths.Logs, "baihua-webui", retentionDays: 7,
    globalMinimumLevel: builder.Environment.IsDevelopment() ? LogLevel.Debug : LogLevel.Information,
    categoryFilters: new Dictionary<string, LogLevel>
    {
        { "Microsoft.AspNetCore", LogLevel.Warning },
        { "Microsoft.AspNetCore.SignalR", LogLevel.Warning },
        { "System.Net.Http", LogLevel.Warning },
        { "Microsoft.Extensions.Http", LogLevel.Warning },
        { "Baihua", LogLevel.Information },
    }));

// 添加内存错误日志收集器（记录 Warning/Error/Critical，供健康检查页查看）
builder.Logging.AddErrorLogCollector(LogLevel.Warning);

// OpenObserve 配置与 Server 共用同一份存储/优先级（环境变量 > $BAIHUA_HOME/config/logsink.config.json > appsettings）
var ooConfig = LogSinkConfigStore.Resolve(builder.Configuration);
builder.Services.AddSingleton(ooConfig);
var openobserveEnabled = builder.Configuration.GetValue<bool?>("OpenObserve:Enabled") ?? true;
var openobserveUrl = ooConfig.WebUrl;
var openobserveUser = ooConfig.User;
var openobservePass = ooConfig.Password;

// Serilog 是**唯一**的控制台 provider。显式 Override 避免 ASP.NET Core/HttpClient 的 Info 刷屏
// （AddFilter 对 Serilog 控制台不生效，webui.log 曾出现 1500+ 行 Request starting 等噪音）。
// FromLogContext 让 CorrelationId 进入控制台输出。
var consoleLogLevel = builder.Environment.IsDevelopment()
    ? Serilog.Events.LogEventLevel.Debug
    : Serilog.Events.LogEventLevel.Information;
var serilogConfig = new Serilog.LoggerConfiguration()
    .MinimumLevel.Is(consoleLogLevel)
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.AspNetCore.SignalR", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("System.Net.Http", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Extensions.Http", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "WebUI")
    .WriteTo.Console(outputTemplate:
        "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] [{CorrelationId}] {SourceContext}: {Message:lj}{NewLine}{Exception}");

builder.Logging.AddSerilog(serilogConfig.CreateLogger(), dispose: true);

// 设置关闭超时时间为 5 秒（默认 30 秒太长）
builder.Host.ConfigureHostOptions(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(5);
});

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents(options =>
    {
        options.DetailedErrors = builder.Environment.IsDevelopment();
        options.DisconnectedCircuitMaxRetained = 100;
        options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(3);
        options.JSInteropDefaultCallTimeout = TimeSpan.FromMinutes(1);
        options.MaxBufferedUnacknowledgedRenderBatches = 10;
    });

// 添加 API Controller 支持（用于请求指标等端点）
builder.Services.AddControllers();

// Configure SignalR for better stability
builder.Services.AddSignalR(options =>
{
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(60);
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    // 开发机本地电路握手不宜过长，否则异常网络下首屏长时间无响应
    options.HandshakeTimeout = TimeSpan.FromSeconds(15);
    // 100KB 是默认量级的保守值，但 Blazor Server 的 JS 互操作返回值同样走这条通道：
    // 发票 OCR 前端把长边压到 1600 后回传无损 PNG 的 base64 有 1~3MB，
    // 100KB 会让这次调用直接被拒（表现为「识别服务不可用」，因为异常被上层兜底吞掉）。
    // 只影响单条消息上限，按需分配，不常驻。
    options.MaximumReceiveMessageSize = 8 * 1024 * 1024; // 8MB
});

// Add API service
builder.Services.AddSingleton<Baihua.Web.Services.IApiService, Baihua.Web.Services.ApiService>();
builder.Services.AddSingleton<Baihua.Contracts.Health.IBaihuaHealthApi>(sp => sp.GetRequiredService<Baihua.Web.Services.IApiService>());

// Add Settings service
builder.Services.AddSingleton<Baihua.Web.Services.SettingsService>();

// Add SignalR Status Update service
builder.Services.AddSingleton<Baihua.Web.Hubs.StatusUpdateService>();

// Add Authentication service (must be scoped for per-user state)
builder.Services.AddSingleton<Baihua.Web.Services.AuthService>();

// WebUI 会话认证：Cookie -> 服务端会话 -> ClaimsPrincipal（角色 + 设备身份）。
// 页面/菜单使用该身份区分管理员与家庭成员；普通 HTTP 请求也由该处理器填充 User。
builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = WebUiAuthenticationHandler.SchemeName;
    options.DefaultAuthenticateScheme = WebUiAuthenticationHandler.SchemeName;
    options.DefaultChallengeScheme = WebUiAuthenticationHandler.SchemeName;
}).AddScheme<AuthenticationSchemeOptions, WebUiAuthenticationHandler>(
    WebUiAuthenticationHandler.SchemeName, _ => { });
builder.Services.AddAuthorization(options =>
{
    // 仅管理员：设备管理、运行指标等管理类接口。
    options.AddPolicy("AdminOnly", policy => policy.RequireRole(DeviceRoles.Admin));
});
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<WebUiRevalidatingAuthStateProvider>();
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>(
    sp => sp.GetRequiredService<WebUiRevalidatingAuthStateProvider>());
builder.Services.AddScoped<Baihua.Web.Services.WebUiUserService>();

// Add AI Status service
builder.Services.AddSingleton<Baihua.Web.Services.AIStatusService>(sp => 
    new Baihua.Web.Services.AIStatusService(
        sp.GetRequiredService<Baihua.Web.Services.IApiService>()));

// Add Temporary Storage service
builder.Services.AddSingleton<Baihua.Web.Services.TemporaryStorageService>();

// Add Recent Notes service
builder.Services.AddSingleton<Baihua.Web.Services.IRecentNotesService, Baihua.Web.Services.RecentNotesService>();

// Add Search History service
builder.Services.AddSingleton<Baihua.Web.Services.ISearchHistoryService, Baihua.Web.Services.SearchHistoryService>();

// Add Favorites service
builder.Services.AddSingleton<Baihua.Web.Services.IFavoritesService, Baihua.Web.Services.FavoritesService>();

// Add User Preferences service
builder.Services.AddSingleton<Baihua.Web.Services.IUserPreferencesService, Baihua.Web.Services.UserPreferencesService>();

// Add Search State service (for preserving search results across navigation)
builder.Services.AddSingleton<Baihua.Web.Services.SearchStateService>();

// Add Vaults service (for managing multiple vaults)
builder.Services.AddScoped<Baihua.Web.Services.VaultsService>();

// Add Backup service
builder.Services.AddScoped<Baihua.Web.Services.BackupService>();

// Add Vault Status service (Singleton 确保所有组件共享同一实例和事件)
builder.Services.AddSingleton<Baihua.Web.Services.VaultStatusService>();

// Add Global State service (Scoped，绑定到用户会话，通过 SignalR 实时更新)
builder.Services.AddScoped<Baihua.Web.Services.GlobalStateService>();

// Add Simple Status service (简单状态服务，直接从API获取)
builder.Services.AddScoped<Baihua.Web.Services.SimpleStatusService>();

// OpenTelemetry Metrics 导出到 OpenObserve（仅在明确启用时配置 exporter）
// 使用与 Baihua 服务相同的安全保护：先构建基础的 OpenTelemetry builder，若未启用或 WebUrl 为空则直接返回，不配置导出器。
{
    var otelBuilder = builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService("WebUI"));

    if (openobserveEnabled && !string.IsNullOrWhiteSpace(openobserveUrl))
    {
        var baseUrl = openobserveUrl.TrimEnd('/');
        var isDevelopment = builder.Environment.IsDevelopment();

        // 仅在配置了用户凭证时添加 Basic Auth 头，避免发送空的 "Basic :"
        otelBuilder.WithMetrics(metrics =>
        {
            metrics.AddMeter("Baihua.Web")
                   .AddView("http.request.duration_ms", new ExplicitBucketHistogramConfiguration
                   {
                       Boundaries = new double[] { 0, 10, 25, 50, 100, 200, 500, 1000, 2000, 5000, 10000 }
                   });

            if (!string.IsNullOrWhiteSpace(openobserveUser) && !string.IsNullOrWhiteSpace(openobservePass))
            {
                var authValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{openobserveUser}:{openobservePass}"));
                var authHeader = $"Authorization=Basic {authValue}";
                metrics.AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri($"{baseUrl}/api/default/v1/metrics");
                    options.Protocol = OtlpExportProtocol.HttpProtobuf;
                    options.TimeoutMilliseconds = 30000;
                    options.Headers = authHeader;
                });
            }
            else
            {
                metrics.AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri($"{baseUrl}/api/default/v1/metrics");
                    options.Protocol = OtlpExportProtocol.HttpProtobuf;
                    options.TimeoutMilliseconds = 30000;
                });
            }
        })
        .WithLogging(logging =>
        {
            if (!string.IsNullOrWhiteSpace(openobserveUser) && !string.IsNullOrWhiteSpace(openobservePass))
            {
                var authValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{openobserveUser}:{openobservePass}"));
                var authHeader = $"Authorization=Basic {authValue}";
                logging.AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri($"{baseUrl}/api/default/v1/logs");
                    options.Protocol = OtlpExportProtocol.HttpProtobuf;
                    options.TimeoutMilliseconds = 30000;
                    options.Headers = authHeader;
                });
            }
            else
            {
                logging.AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri($"{baseUrl}/api/default/v1/logs");
                    options.Protocol = OtlpExportProtocol.HttpProtobuf;
                    options.TimeoutMilliseconds = 30000;
                });
            }
        })
        .WithTracing(tracing =>
        {
            tracing
                .AddSource("WebUI")
                .SetSampler(isDevelopment
                    ? new AlwaysOnSampler()
                    : new ParentBasedSampler(new TraceIdRatioBasedSampler(0.1)));

            if (!string.IsNullOrWhiteSpace(openobserveUser) && !string.IsNullOrWhiteSpace(openobservePass))
            {
                var authValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{openobserveUser}:{openobservePass}"));
                var authHeader = $"Authorization=Basic {authValue}";
                tracing.AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri($"{baseUrl}/api/default/v1/traces");
                    options.Protocol = OtlpExportProtocol.HttpProtobuf;
                    options.TimeoutMilliseconds = 30000;
                    options.Headers = authHeader;
                });
            }
            else
            {
                tracing.AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri($"{baseUrl}/api/default/v1/traces");
                    options.Protocol = OtlpExportProtocol.HttpProtobuf;
                    options.TimeoutMilliseconds = 30000;
                });
            }
        });
    }
}

// Add Request Metrics service (WebUI incoming requests)
builder.Services.AddSingleton<Baihua.Web.Services.RequestMetricsService>();

// Add API Call Metrics service (WebUI → Family/AI/Vault calls)
builder.Services.AddSingleton<Baihua.Web.Services.ApiCallMetricsService>();

// Add End-to-End Performance Monitoring service
builder.Services.AddSingleton<Baihua.Web.Services.EndToEndPerformanceService>();

// Add Component Performance Monitoring service
builder.Services.AddSingleton<Baihua.Web.Services.ComponentPerformanceService>();

// Add Error Log service (内存中保留最近的错误日志)
builder.Services.AddSingleton<Baihua.Web.Services.ErrorLogService>();

// Add Devices service (for device authorization management)
builder.Services.AddScoped<Baihua.Web.Services.DevicesService>();
// Add server messaging service (百花服务器互联互发消息)
builder.Services.AddScoped<Baihua.Web.Services.ServerMessagingService>();

// Add Pairing service (for QR code pairing)

// Add Onboarding service (for first-time setup and initialization tasks)
builder.Services.AddScoped<Baihua.Web.Services.OnboardingService>();
builder.Services.AddSingleton<Baihua.Web.Services.CapabilityService>();

// 本地化：仅中文（zh-CN）。资源为 Baihua.Web/Localization/SharedResources.resx（中性资源即中文）
builder.Services.AddLocalization();

// Add HttpClient with API base address + Polly retry
var retryPolicy = HttpPolicyExtensions
    .HandleTransientHttpError()
    .WaitAndRetryAsync(3, retryAttempt => TimeSpan.FromSeconds(Math.Pow(1.5, retryAttempt - 1)));

// 后端已合并为单一服务（Baihua.Server，默认 8788）：所有客户端指向同一个基地址。
// 保留三个客户端名字（FamilyApi / AiApi / VaultApi）只是历史命名——它们代表不同的调用语义
// （家庭域 / AI 域 / 知识库域），便于按域设置超时与重试；地址只有一个。
var baihuaServerBaseUrl = builder.Configuration["BaihuaServer:BaseUrl"]
    ?? builder.Configuration["FamilyApi:BaseUrl"]
    ?? "http://127.0.0.1:8788/";
builder.Services.AddTransient<Baihua.Web.Middleware.MetricsRecordingHandler>();

// 局域网直连后端：禁用系统代理（Windows WPAD/代理会让本地请求异常变慢甚至超时）
static HttpMessageHandler CreateNoProxyHandler() => new SocketsHttpHandler
{
    UseProxy = false,
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
};

builder.Services.AddHttpClient("FamilyApi", client =>
{
    client.BaseAddress = new Uri(baihuaServerBaseUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => CreateNoProxyHandler())
 .AddPolicyHandler(retryPolicy)
 .AddHttpMessageHandler<Baihua.Web.Middleware.MetricsRecordingHandler>();

// 长耗时接口（AI 分析类，如股票建议）：避开 30s 硬超时
builder.Services.AddHttpClient("FamilyApiLong", client =>
{
    client.BaseAddress = new Uri(baihuaServerBaseUrl);
    client.Timeout = TimeSpan.FromMinutes(5);
}).ConfigurePrimaryHttpMessageHandler(() => CreateNoProxyHandler())
 .AddHttpMessageHandler<Baihua.Web.Middleware.MetricsRecordingHandler>();

// 超长耗时接口（题库批量生成：30 题分 3 批 + 解析失败重试，单次可能超过 5 分钟）
builder.Services.AddHttpClient("FamilyApiAiLong", client =>
{
    client.BaseAddress = new Uri(baihuaServerBaseUrl);
    client.Timeout = TimeSpan.FromMinutes(15);
}).ConfigurePrimaryHttpMessageHandler(() => CreateNoProxyHandler())
 .AddHttpMessageHandler<Baihua.Web.Middleware.MetricsRecordingHandler>();

builder.Services.AddHttpClient("AiApi", client =>
{
    client.BaseAddress = new Uri(baihuaServerBaseUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => CreateNoProxyHandler())
 .AddPolicyHandler(retryPolicy)
 .AddHttpMessageHandler<Baihua.Web.Middleware.MetricsRecordingHandler>();

builder.Services.AddHttpClient("VaultApi", client =>
{
    client.BaseAddress = new Uri(baihuaServerBaseUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => CreateNoProxyHandler())
 .AddPolicyHandler(retryPolicy)
 .AddHttpMessageHandler<Baihua.Web.Middleware.MetricsRecordingHandler>();


builder.Services.AddScoped(sp => sp.GetRequiredService<IHttpClientFactory>().CreateClient("FamilyApi"));

// Add HttpContextAccessor for accessing HttpContext in Blazor components
builder.Services.AddHttpContextAccessor();

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
    foreach (var part in (builder.Configuration["BAIHUA_TRUSTED_PROXY_NETS"] ?? "")
                 .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        if (System.Net.IPNetwork.TryParse(part, out var net))
            options.KnownIPNetworks.Add(net);
    }
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;

    // API 路由限流（只限 /api/*），不影响 Blazor SignalR / 静态文件
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var path = httpContext.Request.Path.Value ?? "";
        if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            return RateLimitPartition.GetNoLimiter("non-api");
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 300,
                Window = TimeSpan.FromMinutes(1)
            });
    });
});

WebApplication app;
try
{
    app = builder.Build();
}
catch (Exception ex)
{
    // Make sure the startup exception is visible in console/logs for easier debugging
    Console.Error.WriteLine("[WebUI] Startup build failed: " + ex.ToString());
    throw;
}

// 支持通过子路径部署（如 /admin/）
var basePath = builder.Configuration.GetValue<string>("BasePath") ?? "/";
if (basePath != "/")
{
    app.UsePathBase(basePath);
}

app.UseForwardedHeaders();

// 关联ID + 请求统计放在异常处理中间件**外层**：
// 生产环境 UseExceptionHandler 会把异常改写成 500，若它们在里面则 finally 读到的还是 200，
// 监控与日志会把未处理异常误记为成功请求。
app.UseCorrelationId();
app.UseRequestMetrics();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseRouting();
app.UseRateLimiter();
// 直接运行 apphost（非 dotnet run）时启用 Static Web Assets，否则静态资源 0 字节
StaticWebAssetsLoader.UseStaticWebAssets(app.Environment, app.Configuration);

app.UseStaticFiles();
app.MapStaticAssets();
app.UseAntiforgery();

// 本地化中间件：仅中文（zh-CN）。固定 SupportedCultures 可确保浏览器发送 Accept-Language: en
// 也不会切走中文（数字/日期格式同样固定为 zh-CN）
var supportedCultureInfos = new[] { new CultureInfo("zh-CN") };
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new RequestCulture("zh-CN"),
    SupportedCultures = supportedCultureInfos,
    SupportedUICultures = supportedCultureInfos
});

app.UseWebUIAuthentication();
// 顺序：先由 AuthenticationMiddleware 处理 cli-token 兑换与未登录跳转（页面级 [Authorize]
// 的端点授权在它之后执行，否则未登录的 cli-token 请求会被提前 challenge，令牌无法兑换）。
app.UseAuthentication();
app.UseAuthorization();

// AI 对话：Open WebUI 是独立应用，本仓库的部署不再内置它
// （镜像在 ghcr.io，压缩后约 1.5 GB，国内拉取慢，且不该要求最终用户配代理）。
// /open-webui 从 302 跳转改为入口页：给出打开链接 + 自行部署步骤 + 接入百花模型网关的地址；
// 地址由 OpenWebUi:BaseUrl（浏览器侧视角）决定，未配置时按 Baihua:PublicBaseUrl / 请求 Host + :8080 推导。
app.MapGet("/open-webui", (HttpContext http, IConfiguration cfg) =>
{
    var baseUrl = Baihua.Web.Services.OpenWebUiLandingPage.ResolveBaseUrl(
        cfg["OpenWebUi:BaseUrl"], cfg["Baihua:PublicBaseUrl"], http.Request);
    var gatewayUrl = Baihua.Web.Services.OpenWebUiLandingPage.ResolveGatewayUrl(
        cfg["Baihua:PublicBaseUrl"], http.Request);
    var canManageService = http.User.IsInRole(DeviceRoles.Admin);

    // 地址可能随配置变化，且页面内容就是「当前地址」，避免浏览器缓存旧页面/旧地址
    http.Response.Headers.CacheControl = "no-store";
    return Results.Content(
        Baihua.Web.Services.OpenWebUiLandingPage.Render(baseUrl, gatewayUrl, canManageService),
        "text/html; charset=utf-8");
});

app.MapGet("/open-webui/diagnostics", async (Baihua.Web.Services.IApiService api, CancellationToken cancellationToken) =>
{
    var gateway = await api.GetAiGatewayDiagnosticsAsync(cancellationToken);
    var capability = await api.GetCapabilityInfoAsync(cancellationToken);
    return Results.Ok(new { gateway, capability });
}).RequireAuthorization();

app.MapPost("/open-webui/test-chat", async (
    Baihua.Web.Services.OpenWebUiLandingPage.TestChatRequest request,
    Baihua.Web.Services.IApiService api,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.ModelId))
        return Results.BadRequest(new { error = "modelId is required" });

    var diagnostics = await api.GetAiGatewayDiagnosticsAsync(cancellationToken);
    var isAvailableLocalModel = diagnostics.Providers
        .Where(provider => provider.Tier == Baihua.Contracts.Ai.AiModelTier.Tier2_Local)
        .SelectMany(provider => provider.Models)
        .Any(model => model.IsConfigured
            && model.IsAvailable == true
            && model.Id.Equals(request.ModelId, StringComparison.OrdinalIgnoreCase));
    if (!isAvailableLocalModel)
        return Results.Conflict(new { error = "所选本地模型当前不可用，请先刷新模型检测。" });

    var (ok, text, error) = await api.RunPoolChatAsync(request.ModelId, "请只回复：OK");
    if (!ok)
        return Results.Problem(
            detail: error ?? "本地模型测试失败。",
            statusCode: StatusCodes.Status502BadGateway);

    return Results.Ok(new { modelId = request.ModelId, text });
}).RequireAuthorization();

// AI 对话入口页的 Open WebUI 服务状态与启停（仅管理员；页面上的按钮通过这里调用后端）。
var openWebUiApi = app.MapGroup("/api/open-webui").RequireAuthorization("AdminOnly");
openWebUiApi.MapGet("/status", async (Baihua.Web.Services.IApiService api, CancellationToken cancellationToken) =>
{
    var status = await api.GetOpenWebUiRuntimeStatusAsync(cancellationToken);
    return status is null
        ? Results.Json(new { error = "读取 Open WebUI 服务状态失败（后端不可用）" }, statusCode: StatusCodes.Status502BadGateway)
        : Results.Ok(status);
});
openWebUiApi.MapPost("/start", async (Baihua.Web.Services.IApiService api, CancellationToken cancellationToken) =>
{
    try
    {
        return Results.Ok(await api.OpenWebUiRuntimeActionAsync("start", cancellationToken));
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
    }
});
openWebUiApi.MapPost("/stop", async (Baihua.Web.Services.IApiService api, CancellationToken cancellationToken) =>
{
    try
    {
        return Results.Ok(await api.OpenWebUiRuntimeActionAsync("stop", cancellationToken));
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
    }
});

app.MapRazorComponents<Baihua.Web.Components.App>()
    .AddInteractiveServerRenderMode();

// Map API Controllers
app.MapControllers();

// Map SignalR Hub
app.MapHub<Baihua.Web.Hubs.StatusHub>("/hubs/status");

// 生成工作室媒体同源代理：页面在 5177 渲染 <img src="/api/studio/uploads|results/...">，
// 而媒体实际由 Baihua.Server(8788) 提供；不转发则浏览器请求 5177 一律 404
// （上传缩略图、生成结果、历史画廊全是破图，2026-11-30 实机确认）。
// 只放行 uploads/ 与 results/ 两个前缀，其它路径（含 ../ 穿越）一律 404。
app.MapGet("/api/studio/{**path}", async (string path, Baihua.Web.Services.IApiService api, CancellationToken cancellationToken) =>
{
    if (!Baihua.Contracts.Draw.StudioMedia.IsServableMediaPath(path))
        return Results.NotFound();

    var media = await api.GetStudioMediaAsync(path, cancellationToken);
    if (media is not { } found)
        return Results.NotFound();

    return Results.File(found.Bytes, found.ContentType, enableRangeProcessing: true);
}).RequireAuthorization();

// 公司记账发票原件同源流式代理：预览/下载直接走 HTTP（带登录 Cookie），
// 不把 20MB 原件经 Blazor SignalR 以 base64 下发；支持 Range 转发（PDF 首帧直接由浏览器取流）。
app.MapGet("/api/company-accounting/invoices/{id:guid}/attachment", async (
    Guid id, HttpContext http, Baihua.Web.Services.IApiService api,
    ILogger<Program> logger, CancellationToken cancellationToken) =>
{
    var download = string.Equals(http.Request.Query["download"].FirstOrDefault(), "1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(http.Request.Query["download"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);
    var rangeValues = http.Request.Headers.Range;
    var range = rangeValues.Count > 0 ? rangeValues.ToString() : null;
    try
    {
        await using var attachment = await api.OpenCompanyInvoiceAttachmentAsync(id, range, cancellationToken);
        http.Response.StatusCode = (int)attachment.StatusCode;
        http.Response.ContentType = attachment.ContentType;
        if (attachment.ContentLength.HasValue)
            http.Response.ContentLength = attachment.ContentLength.Value;
        if (!string.IsNullOrWhiteSpace(attachment.ContentRange))
            http.Response.Headers["Content-Range"] = attachment.ContentRange;
        http.Response.Headers["Accept-Ranges"] = "bytes";
        var asciiName = new string(attachment.FileName.Select(ch =>
            ch is >= ' ' and < '\x7f' && ch != '"' && ch != '\\' ? ch : '_').ToArray());
        if (string.IsNullOrEmpty(asciiName)) asciiName = "invoice-attachment";
        var disposition = download ? "attachment" : "inline";
        http.Response.Headers["Content-Disposition"] =
            $"{disposition}; filename=\"{asciiName}\"; filename*=UTF-8''{Uri.EscapeDataString(attachment.FileName)}";
        http.Response.Headers["Cache-Control"] = "private, no-store";
        await attachment.Content.CopyToAsync(http.Response.Body, cancellationToken);
        return Results.Empty;
    }
    catch (Baihua.Web.Services.ApiRequestStatusException ex) when (ex.StatusCode is >= 400 and < 500)
    {
        return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        return Results.Empty;
    }
    catch (Exception ex)
    {
        if (http.Response.HasStarted) throw;
        logger.LogWarning(ex, "代理读取公司记账发票原件失败：{InvoiceId}", id);
        return Results.Json(new { error = ex.Message }, statusCode: 502);
    }
}).RequireAuthorization();
// CLI 一次性令牌端点：仅供本机/宿主机调用，用于命令行一键授权
// SEC-002：此端点签发的 token 经 ?cli-token= 可换取 7 天管理员会话，等同 WebUI 完全控制，
// 因此来源校验必须与后端管理 API 同策略：只放行 loopback 与 BAIHUA_ADMIN_ALLOWED_NETS
// 显式配置的管理网段，不再默认信任任何 RFC1918/容器网段（10/8、172.16/12 常被家庭局域网使用）。
// 反向代理部署时依赖 UseForwardedHeaders（仅信任 loopback + BAIHUA_TRUSTED_PROXY_NETS），
// 这样经 nginx 转发的局域网请求会按真实来源 IP 判定，而不是按代理的回环地址放行。
static bool IsCliTokenSourceAllowed(System.Net.IPAddress? remoteIp, IConfiguration configuration)
{
    if (remoteIp == null)
        return false;
    if (remoteIp.IsIPv4MappedToIPv6)
        remoteIp = remoteIp.MapToIPv4();
    if (IPAddress.IsLoopback(remoteIp))
        return true;

    // 显式配置的管理网段（逗号分隔 CIDR），与后端 AdminNetworkPolicy 同语义
    var raw = configuration["BAIHUA_ADMIN_ALLOWED_NETS"];
    if (!string.IsNullOrWhiteSpace(raw))
    {
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (System.Net.IPNetwork.TryParse(part, out var net))
            {
                try { if (net.Contains(remoteIp)) return true; }
                catch { /* 地址族不匹配，跳过 */ }
            }
        }
    }
    return false;
}

app.MapPost("/api/auth/cli-token", async (HttpContext context, Baihua.Web.Services.AuthService authService, IConfiguration configuration) =>
{
    var remoteIp = context.Connection.RemoteIpAddress;
    if (!IsCliTokenSourceAllowed(remoteIp, configuration))
    {
        return Results.Json(new { error = "Forbidden", message = "CLI token 仅允许本机或管理网段请求" }, statusCode: 403);
    }

    WebUiCliTokenRequest? request = null;
    if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0)
    {
        try
        {
            request = await context.Request.ReadFromJsonAsync<WebUiCliTokenRequest>();
        }
        catch
        {
            return Results.BadRequest(new { error = "Invalid request body" });
        }
    }

    // 兼容本机 CLI（bh dashboard）：不带角色时签发本机管理员会话。
    string role;
    bool isLocalAdmin;
    if (request == null || string.IsNullOrWhiteSpace(request.Role))
    {
        role = DeviceRoles.Admin;
        isLocalAdmin = true;
    }
    else
    {
        if (!DeviceRoles.IsValid(request.Role))
        {
            return Results.BadRequest(new { error = "Invalid role" });
        }
        role = DeviceRoles.Normalize(request.Role);
        if (role == DeviceRoles.Guest)
        {
            // 访客不拥有 WebUI 能力，不能签发 WebUI 会话。
            return Results.Json(new
            {
                error = "权限不足：访客设备无权访问 WebUI",
                role
            }, statusCode: 403);
        }
        isLocalAdmin = string.IsNullOrWhiteSpace(request.DeviceId);
    }

    var token = authService.GenerateCliToken(role, request?.DeviceId, request?.DeviceName, isLocalAdmin);
    context.RequestServices.GetRequiredService<ILoggerFactory>()
        .CreateLogger("WebUI.Auth")
        .LogInformation("[Auth] 签发 WebUI 会话令牌: role={Role}, device={DeviceName} ({DeviceId}), localAdmin={LocalAdmin}",
            role, request?.DeviceName ?? "-", request?.DeviceId ?? "-", isLocalAdmin);
    return Results.Ok(new { token });
});

// 后端在设备角色变更/撤销/解绑时回调：撤销该设备已签发的 WebUI 会话。
// 来源校验与 cli-token 同策略（仅回环/显式管理网段）。
app.MapPost("/api/auth/device-sessions/revoke", async (HttpContext context, Baihua.Web.Services.AuthService authService, IConfiguration configuration) =>
{
    if (!IsCliTokenSourceAllowed(context.Connection.RemoteIpAddress, configuration))
    {
        return Results.Json(new { error = "Forbidden" }, statusCode: 403);
    }

    WebUiDeviceSessionsRevokeRequest? request = null;
    try
    {
        if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0)
            request = await context.Request.ReadFromJsonAsync<WebUiDeviceSessionsRevokeRequest>();
    }
    catch
    {
        return Results.BadRequest(new { error = "Invalid request body" });
    }
    if (string.IsNullOrWhiteSpace(request?.DeviceId))
        return Results.BadRequest(new { error = "deviceId is required" });

    var removed = authService.RevokeSessionsForDevice(request.DeviceId);
    context.RequestServices.GetRequiredService<ILoggerFactory>()
        .CreateLogger("WebUI.Auth")
        .LogInformation("[Auth] 设备 {DeviceId} 会话撤销: removed={Removed}", request.DeviceId, removed);
    return Results.Ok(new { success = true, removed });
});

app.MapPost("/api/auth/logout", (HttpContext context, Baihua.Web.Services.AuthService authService) =>
{
    var cookieVal = context.Request.Cookies[Baihua.Web.Services.AuthService.AuthCookieName];
    if (!string.IsNullOrEmpty(cookieVal))
    {
        authService.RevokeToken(cookieVal);
    }
    context.Response.Cookies.Delete(Baihua.Web.Services.AuthService.AuthCookieName, new CookieOptions { Path = "/" });
    return Results.Ok(new { success = true });
});

// 题库包导出：WebUI 没有 API 反向代理，浏览器直接点 /api/learn/... 会 404，
// 所以由 WebUI 代取后端文件再回给浏览器（带登录 Cookie 鉴权，与页面同一个域）。
app.MapGet("/api/learn/banks/{bankCode}/export", async (
    string bankCode, Baihua.Web.Services.IApiService api) =>
{
    var exported = await api.ExportLearnBankPackageAsync(bankCode);
    IResult result = exported is null
        ? Results.NotFound(new { error = "题库不存在或后端不可用" })
        : Results.File(exported.Value.Content, "application/json", exported.Value.FileName);
    return result;
}).RequireAuthorization();

// 请求统计 API
app.MapGet("/api/metrics/summary", (Baihua.Web.Services.RequestMetricsService metrics) =>
{
    var summary = metrics.GetSummary();
    return Results.Ok(summary);
}).RequireAuthorization("AdminOnly");

app.MapGet("/api/metrics/slowest", (Baihua.Web.Services.RequestMetricsService metrics, int count = 10) =>
{
    var requests = metrics.GetSlowestRequests(count);
    return Results.Ok(requests);
}).RequireAuthorization("AdminOnly");

app.MapGet("/api/metrics/frequent", (Baihua.Web.Services.RequestMetricsService metrics, int count = 10) =>
{
    var paths = metrics.GetMostFrequentPaths(count);
    return Results.Ok(paths);
}).RequireAuthorization("AdminOnly");

app.MapGet("/api/metrics/errors", (Baihua.Web.Services.RequestMetricsService metrics, int count = 10) =>
{
    var errors = metrics.GetRecentErrors(count);
    return Results.Ok(errors);
}).RequireAuthorization("AdminOnly");

app.MapPost("/api/metrics/clear", (Baihua.Web.Services.RequestMetricsService metrics) =>
{
    metrics.Clear();
    return Results.Ok(new { message = "统计数据已清空" });
}).RequireAuthorization("AdminOnly");

// 内部通知回调：供 Baihua 后端在状态变化时主动推送
// 来源校验与 cli-token 同策略：仅 loopback 与 BAIHUA_ADMIN_ALLOWED_NETS 显式配置的管理网段
// （容器部署时后端经容器网络访问 WebUI，需在 WebUI 侧配置该网段或经可信代理转发）
app.MapPost("/api/internal/notify-state-change", (HttpContext context, Baihua.Web.Hubs.StatusUpdateService status, IConfiguration configuration, [Microsoft.AspNetCore.Mvc.FromBody] NotifyStateChangeRequest request) =>
{
    if (!IsCliTokenSourceAllowed(context.Connection.RemoteIpAddress, configuration))
    {
        return Results.StatusCode(403);
    }
    if (request?.Type == "ai")
    {
        _ = status.NotifyAIStatusChangedAsync();
    }
    else if (request?.Type == "vault")
    {
        _ = status.NotifyVaultStatusChangedAsync();
    }
    return Results.Ok();
});

// Global exception handlers for better observability
AppDomain.CurrentDomain.UnhandledException += (s, e) =>
{
    try
    {
        var ex = e.ExceptionObject as Exception;
        var exLogger = app.Services.GetService<ILogger<Program>>();
        exLogger?.LogCritical(ex, "Unhandled domain exception occurred");
    }
    catch { }
};

TaskScheduler.UnobservedTaskException += (s, e) =>
{
    try
    {
        var exLogger = app.Services.GetService<ILogger<Program>>();
        exLogger?.LogError(e.Exception, "Unobserved task exception");
        e.SetObserved();
    }
    catch { }
};

// Log startup information
var logger = app.Services.GetRequiredService<ILogger<Program>>();
logger.LogInformation("========================================");
logger.LogInformation("WebUI Service Starting...");
logger.LogInformation("PID: {ProcessId}", Environment.ProcessId);
logger.LogInformation("Environment: {Environment}", app.Environment.EnvironmentName);
logger.LogInformation("========================================");

// Graceful shutdown logging
var cts = new CancellationTokenSource();
app.Lifetime.ApplicationStopping.Register(() =>
{
    logger.LogInformation("WebUI Service Stopping...");
    // 5秒后强制取消，确保快速退出
    cts.CancelAfter(TimeSpan.FromSeconds(5));
});

app.Lifetime.ApplicationStopped.Register(() =>
{
    logger.LogInformation("WebUI Service Stopped");
    cts.Dispose();
});

try
{
    app.Run();
}
catch (Exception ex)
{
    // Ensure unhandled startup/run exceptions are visible in console/logs
    try { var exLogger = app?.Services?.GetService<ILogger<Program>>(); exLogger?.LogCritical(ex, "Unhandled exception in WebUI Run"); } catch { }
    Console.Error.WriteLine("[WebUI] Unhandled exception: " + ex.ToString());
    throw;
}

public class NotifyStateChangeRequest
{
    public string Type { get; set; } = string.Empty;
}
