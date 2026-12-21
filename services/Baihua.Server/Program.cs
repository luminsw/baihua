using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using System.Threading.RateLimiting;
using Baihua.Contracts;
using Baihua.Contracts.Devices;
using Baihua.Contracts.Logging;
using Baihua.Contracts.Metrics;
using Baihua.Core;
using Baihua.Core.Hubs;
using Baihua.Core.Modules;
using Baihua.Core.Notifications;
using Baihua.Core.Security;
using Baihua.Core.Services;
using Baihua.Core.Services.Strategies;
using Baihua.Data;
using Baihua.Modules.Ai;
using Baihua.Modules.Family;
using Baihua.Modules.Family.Services;
using Baihua.Modules.Family.Services.Mcp;
using Baihua.Modules.Vault;
using Baihua.Server.Middleware;
using Baihua.Server.OpenTelemetry;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.AspNetCore;
using Serilog;

// =====================================================================================
// 百花服务器（Baihua.Server）—— 单一后端进程
//
// 合并前：ai(8791) / vault(8790) / family(8788) 三个服务 + 三个数据库 + 服务间 HTTP 互调。
// 合并后：一个进程（默认 8788）+ 一个数据库（baihua），业务按模块组织在 Baihua.Modules.*，
//        模块之间只经 Baihua.Core.Modules 下的接口在进程内直调。
// 本文件只负责：配置与日志/遥测管线、按模块装配依赖、映射端点。
// =====================================================================================

// 控制台/日志输出编码固定 UTF-8（.NET 默认跟随控制台代码页）：
// native cell 用 `cmd >> server.log` 重定向 stdout/stderr，而计划任务启动的进程会拿到系统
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

// 单实例互斥：避免同机重复启动抢占端口（测试环境用 BAIHUA_SKIP_MUTEX 跳过）
Mutex? singleInstanceMutex = null;
if (!builder.Configuration.GetValue<bool>("BAIHUA_SKIP_MUTEX", false))
{
    var createdNew = false;
    try
    {
        singleInstanceMutex = new Mutex(true, "Baihua_Server_Mutex", out createdNew);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[FATAL] Mutex creation failed: {ex.Message}");
    }

    if (!createdNew)
    {
        Console.WriteLine("Another Baihua.Server instance is already running. Exiting to avoid port conflicts.");
        return;
    }
}

// 监听地址：Kestrel 端点配置 > 命令行 --urls > ASPNETCORE_URLS > 默认 8788。
// 端点配置存在时交给 Kestrel 自行绑定，避免同时 UseUrls 触发 "Overriding address(es)" 警告。
if (string.IsNullOrWhiteSpace(builder.Configuration["Kestrel:Endpoints:Http:Url"]))
{
    var urls = builder.Configuration["urls"]
        ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
        ?? "http://0.0.0.0:8788";
    builder.WebHost.UseUrls(urls);
}

// 模块清单（新增业务模块只需在此追加一行）
IBaihuaModule[] modules = [new FamilyModule(), new AiModule(), new VaultModule()];

// 需要"已配对设备"才能访问的知识库路径（移动端同步/下载/推送）。
// 合并前这些路径由 family 转发到 vault 时附加 Bearer Token，现改为进程内注入。
string[] vaultMobilePaths =
[
    "/mg/manifest", "/mg/file", "/mg/file_chunk", "/mg/cards", "/mg/package",
    "/mg/vaults", "/mg/verify-token", "/mg/note-count",
    "/mg/learn/",
    "/api/sync/",
    "/vault/manifest", "/vault/file", "/vault/file_chunk",
    "/mobile-vaults/push", "/mobile-vaults/unpush"
];

// ---------------- 控制器 / JSON / 全局异常 ----------------
builder.Services.AddLocalization();
// 模块化架构：ApiController 分布在各模块程序集（Baihua.Modules.*）。
// AddControllers() 默认只把「入口程序集 + deps 中登记的引用程序集」加入 ApplicationPartManager，
// 在 .NET 10 下依赖上下文不再覆盖项目引用，必须显式注册，否则所有 /api/* 都会落到 SPA fallback。
var mvcBuilder = builder.Services.AddControllers(options =>
    {
        options.Filters.Add<Baihua.Server.Filters.GlobalExceptionFilter>();
    })
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
        options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
    })
    .ConfigureApiBehaviorOptions(options =>
    {
        // 统一使用 { error: "中文错误消息" }，禁用 ProblemDetails 包装
        options.SuppressMapClientErrors = true;
    });

foreach (var module in modules)
{
    mvcBuilder.AddApplicationPart(module.GetType().Assembly);
}
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new Microsoft.OpenApi.OpenApiInfo
    {
        Title = "Baihua API",
        Version = "v1",
        Description = "百花服务器（家庭 / AI / 知识库 三模块合一）"
    });
});

// SignalR：保持 PascalCase 载荷（WebUI 侧大小写不敏感消费）
builder.Services.AddSignalR()
    .AddJsonProtocol(options => options.PayloadSerializerOptions.PropertyNamingPolicy = null);

// ---------------- 单一数据库：三个模块各自的 DbContext ----------------
// 表结构由 Baihua.Data.DatabaseInitializer 统一初始化（一个库，多上下文）
builder.Services.AddDbContext<FamilyDbContext>(options =>
{
    DbConnections.Configure(options);
}, ServiceLifetime.Scoped, ServiceLifetime.Singleton);
builder.Services.AddDbContextFactory<FamilyDbContext>(options =>
{
    DbConnections.Configure(options);
}, ServiceLifetime.Singleton);

builder.Services.AddDbContext<VaultDbContext>(options =>
{
    DbConnections.Configure(options);
}, ServiceLifetime.Scoped, ServiceLifetime.Singleton);
builder.Services.AddDbContextFactory<VaultDbContext>(options =>
{
    DbConnections.Configure(options);
}, ServiceLifetime.Singleton);

builder.Services.AddDbContext<AIDbContext>(options =>
{
    DbConnections.Configure(options);
}, ServiceLifetime.Scoped, ServiceLifetime.Singleton);
builder.Services.AddDbContextFactory<AIDbContext>(options =>
{
    DbConnections.Configure(options);
}, ServiceLifetime.Singleton);

// 共享服务（Core，各模块均可注入）
// SizeLimit 为内存缓存总字节预算；打包包按条目大小计入，超限由缓存按滑动过期/LRU 回收。
builder.Services.AddMemoryCache(o =>
{
    o.SizeLimit = 64 * 1024 * 1024;
});
builder.Services.AddDistributedMemoryCache();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("WebUI", c => c.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddHttpClient("OllamaLibrary", c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddHttpClient("ComputePool");
builder.Services.AddHttpClient("SystemHealth", c =>
{
    c.Timeout = TimeSpan.FromSeconds(1);
    c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Baihua/1.0");
});

// AI 配置与密钥（API Key 只在本进程内加解密）
builder.Services.AddDataProtection();
builder.Services.AddSingleton<ApiKeyProtectionService>();
builder.Services.AddSingleton<DataEncryptionService>();
builder.Services.AddSingleton<AiSettingsService>();
builder.Services.AddSingleton<AiCategorySettingsService>();
builder.Services.AddSingleton<AiConfigService>();
builder.Services.AddSingleton<IAiConfigService>(sp => sp.GetRequiredService<AiConfigService>());
builder.Services.AddSingleton<MigrationService>();
builder.Services.AddAiClientServices();

// 家庭/知识库共享域服务
builder.Services.AddSingleton<TaskManager>();
builder.Services.AddSingleton<DeviceService>();
builder.Services.AddSingleton<ServerAddressService>();
builder.Services.AddSingleton<RequestSignatureService>();
builder.Services.AddSingleton<WebUINotificationService>();
builder.Services.AddSingleton<WebUiSessionSyncService>();
builder.Services.AddSingleton<IVaultNameResolver, VaultNameResolver>();
builder.Services.AddSingleton<VaultSettingsService>();
builder.Services.AddSingleton<VaultNoteIndexer>();
builder.Services.AddSingleton<EmbeddingService>();
builder.Services.AddSingleton<SystemHealthService>();
builder.Services.AddSingleton<HardwareInfoService>();
builder.Services.AddSingleton<CapabilityService>();
builder.Services.AddSingleton<ServiceMetrics>();
builder.Services.AddSingleton<ISyncAuthorizationStrategy, FamilySyncAuthorizationStrategy>();

// 本地推理运行时（OVMS / OpenVINO）
builder.Services.Configure<Baihua.AI.Provider.OpenVino.OmsOptions>(
    builder.Configuration.GetSection("OpenVinoOms"));
builder.Services.AddSingleton<Baihua.AI.Provider.ILocalRuntimeManager, Baihua.AI.Provider.OpenVino.OpenVinoRuntimeManager>();

// ---------------- 模块装配 ----------------
foreach (var module in modules)
{
    module.RegisterServices(builder.Services, builder.Configuration, builder.Environment);
}

// ---------------- MCP（供 DSH / Claude Desktop / Cursor 等客户端） ----------------
builder.Services.AddMcpServer()
    .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
    .WithTools<BaihuaVaultTools>()
    .WithTools<BaihuaFamilyTools>()
    .WithTools<BaihuaLocalModelTools>()
    .WithTools<BaihuaLearnTools>()
    .WithTools<BaihuaStudioTools>()
    .WithTools<BaihuaStockTools>()
    .WithTools<BaihuaCompanyTools>();

// ---------------- 限流 / 健康检查 / CORS ----------------
// 配对码防暴力破解。
// 分区键优先用 X-Device-Id（客户端签名的同时会带上该头），没有才退回来源 IP —— 原因：
// 经反向代理/端口转发部署时（Linux 系统 nginx、Windows 前面还有 netsh portproxy），
// RemoteIpAddress 可能是代理/节点地址而非真实客户端 IP，若按 IP 分区，家里所有手机
// 会共用一个 5 次/小时的桶：每台设备每次同步结束都会调 /mg/register-device，
// 多设备家庭很容易在第 6 次被 429。按设备分区后，限流真正落在"每个设备"上。
builder.Services.AddRateLimiter(options =>
{
    // 限流超限返回 429 而非默认 503（与 Baihua.Web 一致），避免被客户端/监控误判为服务故障。
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("pair", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: ResolvePairPartitionKey(httpContext),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromHours(1)
            }));

    // /mg/auth/config：按设备分区（无设备头时退回来源 IP）。
    // 该端点无需签名即可访问，是 deviceId 枚举/密钥探测的唯一入口；
    // 正常客户端健康检查约 6 次/分钟，这里留 5 倍余量。
    options.AddPolicy("auth-config", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: ResolvePairPartitionKey(httpContext),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1)
            }));
});

static string ResolvePairPartitionKey(HttpContext httpContext)
{
    var remoteIp = httpContext.Connection.RemoteIpAddress;
    if (remoteIp is not null && remoteIp.IsIPv4MappedToIPv6)
        remoteIp = remoteIp.MapToIPv4();

    // 仅 loopback（同机调用 / portproxy / 受信反代）才采信 X-Device-Id 分区：
    // 非 loopback 来源（局域网直连等）改用真实来源 IP，防止用随机 X-Device-Id 轮换绕过限流。
    if (remoteIp is not null && System.Net.IPAddress.IsLoopback(remoteIp))
    {
        var deviceId = httpContext.Request.Headers["X-Device-Id"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(deviceId))
            return $"dev:{deviceId}";
    }

    return $"ip:{remoteIp?.ToString() ?? "unknown"}";
}

builder.Services.AddHealthChecks()
    .AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy());

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.SetIsOriginAllowed(origin =>
            {
                if (Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                {
                    if (uri.Host is "localhost" or "127.0.0.1" or "::1")
                        return true;
                    // 局域网 IP（192.168.x.x / 10.x.x.x / 172.16-31.x.x）：移动端原生 WebSocket 会带 Origin
                    if (IsPrivateIpAddress(uri.Host))
                        return true;
                }
                // 无 Origin 头的原生请求（如 ArkTS webSocket）放行
                return string.IsNullOrEmpty(origin);
            })
            .AllowAnyMethod()
            .AllowAnyHeader()
            .AllowCredentials();
    });
});

// ---------------- 日志 ----------------
builder.Logging.ClearProviders();
// 控制台只保留 Serilog 一个 provider（见下方 WriteTo.Console）：
// AddConsole() 与 Serilog 都写 stdout，native cell 会把 stdout 重定向进 server.log，
// 于是每条日志出现两次（`info: Category[0]` + 缩进消息、`[HH:mm:ss LVL] 消息` 交替），日志体积翻倍。
builder.Logging.AddDebug();

// 结构化 JSON Lines 文件日志（所有类别共享 Writer）
// 写在 $BAIHUA_HOME/logs（发布目录之外：macOS/Linux 的 bh build/deploy 会整体替换 bin/server，目录内的日志会丢）
var logsDir = BaihuaPaths.Logs;
var fileLogMinLevel = builder.Environment.IsDevelopment() ? LogLevel.Debug : LogLevel.Information;
// 用工厂注册让 DI 持有 provider 并在停机时 Dispose（刷出队列里剩余日志行）
builder.Logging.Services.AddSingleton<ILoggerProvider>(_ => new JsonLineLoggerProvider(
    logsDir, "baihua-server", retentionDays: 7,
    globalMinimumLevel: fileLogMinLevel,
    categoryFilters: new Dictionary<string, LogLevel>
    {
        { "Microsoft.AspNetCore", LogLevel.Warning },
        { "System.Net.Http", LogLevel.Warning },
        { "Microsoft.EntityFrameworkCore", LogLevel.Warning },
        { "Microsoft.Extensions.Http", LogLevel.Warning },
        { "Baihua", LogLevel.Information },
    }));

builder.Logging.SetMinimumLevel(builder.Environment.IsDevelopment() ? LogLevel.Debug : LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);

// Serilog 是**唯一**的控制台 provider。除了上面的 Microsoft.Extensions.Logging 管线过滤，
// Serilog 自己还必须显式 Override：只靠 AddFilter 时实测 EF Core / ASP.NET Core 的 Info
// 仍会被 WriteTo.Console 输出（server.log 曾出现 700+ 行 Executed DbCommand）。
// FromLogContext 让 BeginScope 里的 CorrelationId 进入控制台日志（输出模板 {CorrelationId}）。
var consoleLogLevel = builder.Environment.IsDevelopment()
    ? Serilog.Events.LogEventLevel.Debug
    : Serilog.Events.LogEventLevel.Information;
var serilogConfig = new Serilog.LoggerConfiguration()
    .MinimumLevel.Is(consoleLogLevel)
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("System.Net.Http", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Extensions.Http", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "Baihua.Server")
    .WriteTo.Console(outputTemplate:
        "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] [{CorrelationId}] {SourceContext}: {Message:lj}{NewLine}{Exception}");
builder.Logging.AddSerilog(serilogConfig.CreateLogger(), dispose: true);

// OpenObserve 配置（结构化日志 + 指标 + 链路）：环境变量 > 配置文件 > appsettings，
// 配置文件在 $BAIHUA_HOME/config/logsink.config.json（发布目录之外，设置页保存后可跨部署保留）。
var ooConfig = LogSinkConfigStore.Resolve(builder.Configuration);

var openobserveEnabled = builder.Configuration.GetValue<bool?>("OpenObserve:Enabled") ?? true;
var ooBaseUrl = string.IsNullOrWhiteSpace(ooConfig.WebUrl) ? "http://localhost:5082" : ooConfig.WebUrl.TrimEnd('/');
builder.Services.AddOpenObserveTelemetry(
    serviceName: "Baihua.Server",
    meterNames: new[] { AiMetricsService.MeterName, ServiceMetrics.MeterName, StockMetricsService.MeterName },
    webUrl: ooBaseUrl,
    user: ooConfig.User,
    password: ooConfig.Password,
    enabled: openobserveEnabled,
    environmentName: builder.Environment.EnvironmentName);

// ---------------- 反向代理 / 管理网段 ----------------
builder.Services.Configure<ForwardedHeadersOptions>(options =>
    AdminNetworkPolicy.ConfigureForwardedHeaders(options, builder.Configuration));

var adminAllowedNets = AdminNetworkPolicy.ParseNets(
    builder.Configuration[AdminNetworkPolicy.AdminAllowedNetsEnv]);

var app = builder.Build();

// ---------------- 中间件管线 ----------------
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "Baihua API V1");
        c.RoutePrefix = "swagger";
    });
}

app.UseForwardedHeaders();
app.UseCorrelationId();
app.UseServiceMetrics();
app.UseHealthChecks("/health");
app.UseRateLimiter();
app.UseCors("AllowAll");

// 本地化：仅中文（zh-CN）。固定 SupportedCultures 可确保浏览器发送 Accept-Language: en 也不切走中文
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new RequestCulture("zh-CN"),
    SupportedCultures = new[] { new CultureInfo("zh-CN") },
    SupportedUICultures = new[] { new CultureInfo("zh-CN") }
});

// 移动端请求签名验证（HMAC）
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value?.ToLowerInvariant() ?? "";
    var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
    var signatureService = context.RequestServices.GetService<RequestSignatureService>();

    var mobileApiPaths = new[]
    {
        "/vault/manifest", "/vault/file", "/vault/file_chunk",
        "/api/vaults",
        "/api/sync/notes", "/api/sync/system", "/api/sync",
        "/mobile-vaults/push", "/mobile-vaults/unpush",
        "/mg/manifest", "/mg/file", "/mg/file_chunk", "/mg/cards", "/mg/package",
        "/mg/vaults", "/mg/pair",
        "/mg/verify-token", "/mg/note-count",
        "/mg/devices",
        "/mg/device-backup",
        "/mg/learn/",
        "/mg/webui/session",
        "/api/ai/chat"
    };

    // 初始化流程（设备注册、密钥获取、算力广播等）无需 HMAC 签名
    var publicApiPaths = new[]
    {
        "/mg/register-device",
        "/mg/auth/config",
        "/mg/capabilities",
        "/mg/ai/",
        "/mg/pool/",
        "/mg/benchmark/run",
        "/mg/model-store"
    };

    // 配对引导路径：此时设备还没有专属密钥，只能用二维码里的根密钥签名
    var bootstrapPaths = new[] { "/mg/pair" };

    // WebUI 服务端浏览知识库走 /api/vaults/{id}/browse（回环调用、不带 HMAC）；
    // 只有 loopback/管理网段才允许免签名，否则局域网可借 /browse 绕过签名读取知识库列表
    var isTrustedBrowse = path.Contains("/browse")
        && AdminNetworkPolicy.IsAllowed(context.Connection.RemoteIpAddress, adminAllowedNets);
    var isPublicPath = publicApiPaths.Any(p => path.StartsWith(p));

    // /mg/register-device 保持公开（新设备注册没有密钥可签），但若请求带了签名，
    // 这里先验证并记录结果：控制器给已授权设备补发凭据时，需要设备令牌或有效签名，
    // 不能仅凭公开的 deviceId 领取 accessToken / sharedSecret。
    if (signatureService != null && path == "/mg/register-device"
        && !string.IsNullOrEmpty(context.Request.Headers["X-Mobile-Signature"].FirstOrDefault()))
    {
        string? regBody = null;
        if (context.Request.ContentLength > 0 &&
            (context.Request.Method == "POST" || context.Request.Method == "PUT" || context.Request.Method == "PATCH"))
        {
            context.Request.EnableBuffering();
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
            regBody = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;
        }
        var regSignatureHeader = context.Request.Headers["X-Mobile-Signature"].FirstOrDefault();
        var regDeviceId = context.Request.Headers["X-Device-Id"].FirstOrDefault();
        context.Items["MobileSignatureVerified"] = signatureService.VerifySignature(
            context.Request.Method,
            context.Request.Path + context.Request.QueryString,
            regBody,
            regSignatureHeader,
            regDeviceId,
            allowRootSecret: true);
    }

    if (signatureService != null &&
        mobileApiPaths.Any(p => path.StartsWith(p)) &&
        !isTrustedBrowse &&
        !isPublicPath)
    {
        string? body = null;
        if (context.Request.ContentLength > 0 &&
            (context.Request.Method == "POST" || context.Request.Method == "PUT" || context.Request.Method == "PATCH"))
        {
            context.Request.EnableBuffering();
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
            body = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;
        }

        var signatureHeader = context.Request.Headers["X-Mobile-Signature"].FirstOrDefault();
        var requestDeviceId = context.Request.Headers["X-Device-Id"].FirstOrDefault();
        // 只有配对引导路径接受根密钥；业务接口必须用该设备的派生密钥
        var isBootstrapPath = bootstrapPaths.Any(p => path.StartsWith(p));
        if (!signatureService.VerifySignature(
                context.Request.Method,
                context.Request.Path + context.Request.QueryString,
                body,
                signatureHeader,
                requestDeviceId,
                allowRootSecret: isBootstrapPath))
        {
            logger.LogWarning("[Signature] 签名校验失败: {Path}", path);
            context.Response.StatusCode = 401;
            await context.Response.WriteAsJsonAsync(new { error = "Invalid request signature" });
            return;
        }
    }

    await next();
});

// 已配对移动端的设备授权与角色权限（原 family→vault / family→ai 两个转发中间件的职责，合并后进程内完成）：
// - /api/ai/chat/*、/mg/webui/session、知识库同步/下载等路径：必须来自已授权设备（HMAC 只证明"持有共享密钥"，不代表"已配对"）
// - 按设备角色（admin / family / guest）校验所需能力，无权限返回 403
// - 知识库同步/下载路径：把设备的 AccessToken 以 Bearer 形式注入请求，供知识库模块的
//   ISyncAuthorizationStrategy 校验（原实现靠转发时附加 Authorization 头）
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "";
    var requiredCapability = DeviceCapabilityRules.GetRequiredCapability(path);
    // WebUI 服务端（同机回环）调用 /api/vaults 别名浏览/批量取笔记，不携带移动端设备头；
    // 局域网设备走该别名时必须走已授权设备校验；被撤销的设备不能再用旧派生密钥访问。
    var remoteIp = context.Connection.RemoteIpAddress;
    if (remoteIp != null && remoteIp.IsIPv4MappedToIPv6) remoteIp = remoteIp.MapToIPv4();
    var isLoopbackRequest = remoteIp != null && System.Net.IPAddress.IsLoopback(remoteIp);
    if (isLoopbackRequest && path.StartsWith("/api/vaults", StringComparison.OrdinalIgnoreCase))
        requiredCapability = DeviceCapability.None;
    // WebUI 服务端（同机回环）代管理员调用设备管理接口；角色校验在 WebUI 侧完成。
    // 非回环请求（局域网设备直连）仍要求 DeviceManage 能力，家庭成员/访客会被拒绝。
    if (isLoopbackRequest && (path.Equals("/api/devices", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/api/devices/", StringComparison.OrdinalIgnoreCase)))
        requiredCapability = DeviceCapability.None;
    var isDevicesPath = path.StartsWith("/mg/devices", StringComparison.OrdinalIgnoreCase);
    var needsDeviceAuth = path.StartsWith("/api/ai/chat", StringComparison.OrdinalIgnoreCase)
        || requiredCapability != DeviceCapability.None
        || isDevicesPath;
    var isVaultSyncPath = vaultMobilePaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    if (!needsDeviceAuth && !isVaultSyncPath)
    {
        await next();
        return;
    }

    var deviceService = context.RequestServices.GetService<DeviceService>();
    var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
    var deviceId = context.Request.Headers["X-Device-Id"].FirstOrDefault();

    if (string.IsNullOrEmpty(deviceId))
    {
        logger.LogWarning("[AUTH-DIAG] 拒绝未携带设备标识的请求: {Path}", path);
        context.Response.StatusCode = 401;
        await context.Response.WriteAsJsonAsync(new { error = "Device identity missing. Please re-pair the device." });
        return;
    }

    var authorizedDevice = deviceService?.GetAuthorizedDeviceById(deviceId);
    if (authorizedDevice == null || string.IsNullOrEmpty(authorizedDevice.AccessToken))
    {
        logger.LogWarning("[AUTH-DIAG] 拒绝未授权设备 {DeviceId}: {Path}", deviceId, path);
        context.Response.StatusCode = 401;
        await context.Response.WriteAsJsonAsync(new { error = "Device not authorized. Please complete pairing first." });
        return;
    }

    if (requiredCapability != DeviceCapability.None &&
        !DeviceRolePolicy.HasCapability(authorizedDevice.Role, requiredCapability))
    {
        var role = DeviceRoles.Normalize(authorizedDevice.Role);
        logger.LogWarning("[Role] 拒绝设备 {DeviceId}（{Role}）访问 {Path}：需要 {Capability}",
            deviceId, role, path, requiredCapability);
        context.Response.StatusCode = 403;
        await context.Response.WriteAsJsonAsync(new
        {
            error = DeviceCapabilityRules.GetDeniedMessage(requiredCapability, role),
            role
        });
        return;
    }

    // 知识库路径：为下游授权策略注入 Bearer Token（进程内等价于原转发行为）
    if (isVaultSyncPath && !context.Request.Headers.ContainsKey("Authorization"))
    {
        context.Request.Headers.Authorization = "Bearer " + authorizedDevice.AccessToken;
    }

    await next();
});

// 访问控制：非公开路径仅允许本机 / BAIHUA_ADMIN_ALLOWED_NETS 放行网段
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value?.ToLowerInvariant() ?? "";
    var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();

    // 测试环境跳过 loopback 限制（TestServer 无真实 socket）
    if (builder.Configuration.GetValue<bool>("BAIHUA_SKIP_ACCESS_CONTROL", false))
    {
        await next();
        return;
    }

    var remoteIp = context.Connection.RemoteIpAddress;

    var publicPaths = new[]
    {
        "/health", "/api/health", "/swagger",
        "/ws/devices",
        "/vault/manifest", "/vault/file", "/vault/file_chunk",
        "/api/vaults",
        "/api/sync/notes", "/api/sync/system", "/api/sync",
        "/api/discovery", "/mg/discovery",
        "/mobile-vaults/push", "/mobile-vaults/unpush",
        "/mg/vaults", "/mg/manifest", "/mg/file", "/mg/file_chunk", "/mg/cards", "/mg/package",
        "/mg/note-count",
        "/mg/learn/",
        "/mg/pair", "/mg/pair/check",
        "/mg/register-device",
        "/mg/auth/config", "/mg/verify-token",
        "/mg/devices/revoke",
        "/mg/device-backup",
        "/mg/webui/session",
        "/mg/server-msg/inbox",

        // MCP 端点自带 token 鉴权（见下方中间件），不能被访问控制提前 403
        "/mcp",

        // 算力池：对端访问，各端点自校验（X-Server-Token / Bearer）
        "/mg/capabilities",
        "/mg/ai/",
        "/mg/pool/",
        "/mg/benchmark/run",
        "/mg/model-store",

        // AI 对话代理：已配对移动端经 HMAC 鉴权后访问
        "/api/ai/chat",
    };

    if (publicPaths.Any(p => path.StartsWith(p)))
    {
        await next();
        return;
    }

    if (AdminNetworkPolicy.IsAllowed(remoteIp, adminAllowedNets))
    {
        await next();
        return;
    }

    logger.LogWarning("[AccessControl] Blocked non-local request from {RemoteIP}: {Path}", remoteIp?.ToString(), path);
    context.Response.StatusCode = 403;
    await context.Response.WriteAsJsonAsync(new
    {
        error = "Admin API is restricted to local access only. Please use the WebUI."
    });
});

app.UseAuthorization();

// MCP /mcp 鉴权：回环 + 管理网段免鉴权，否则要求 BAIHUA_AI_EXTERNAL_TOKEN（Bearer / X-Server-Token / ?token=）
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/mcp"))
    {
        var remoteIp = context.Connection.RemoteIpAddress;
        var allowed = AdminNetworkPolicy.ParseNets(Environment.GetEnvironmentVariable(AdminNetworkPolicy.AdminAllowedNetsEnv));
        if (remoteIp is null || !AdminNetworkPolicy.IsAllowed(remoteIp, allowed))
        {
            var expected = context.RequestServices.GetRequiredService<IConfiguration>()["BAIHUA_AI_EXTERNAL_TOKEN"] ?? "";
            var ok = false;
            if (!string.IsNullOrEmpty(expected))
            {
                var auth = context.Request.Headers.Authorization.FirstOrDefault();
                if (!string.IsNullOrEmpty(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    ok = DeviceTokenVerifier.IsAcceptable(auth["Bearer ".Length..].Trim(), expected);
                if (!ok)
                    ok = DeviceTokenVerifier.IsAcceptable(context.Request.Headers["X-Server-Token"].FirstOrDefault(), expected);
                if (!ok)
                {
                    var q = context.Request.Query["token"].FirstOrDefault() ?? context.Request.Query["x-server-token"].FirstOrDefault();
                    ok = DeviceTokenVerifier.IsAcceptable(q, expected);
                }
            }
            else
            {
                // 没配 token 就不放行：能走到这里说明请求既不是回环也不在管理网段
                // （只可能是 BAIHUA_SKIP_ACCESS_CONTROL 之类的部署），静默放行等于把账本写面敞开
                context.RequestServices.GetRequiredService<ILogger<Program>>()
                    .LogWarning("[MCP] BAIHUA_AI_EXTERNAL_TOKEN 未配置，拒绝来自 {RemoteIP} 的 /mcp 请求", remoteIp?.ToString());
            }

            if (!ok)
            {
                context.Response.StatusCode = 401;
                await context.Response.WriteAsJsonAsync(new { error = "unauthorized" });
                return;
            }
        }
    }
    await next();
});

app.MapControllers();

// 百花 MCP streamable-http 端点（鉴权见上方中间件）
app.MapMcp("/mcp");

// 根路径健康检查（快速探活）
app.MapGet("/health", (ServerAddressService sas) =>
{
    var settings = sas.GetSettings();
    return Results.Ok(new
    {
        status = "healthy",
        timestamp = DateTime.UtcNow.ToString("o"),
        message = "Baihua Server is running",
        serverId = settings.ServerInstanceId,
        serverName = settings.DisplayName
    });
});

// WebSocket（SignalR 与移动端 /ws/devices 均需要），随后映射各模块端点
app.UseWebSockets();
foreach (var module in modules)
{
    module.MapEndpoints(app);
}

// ---------------- 数据库与模块初始化 ----------------
// SQLite 文件初始化期间可能因磁盘或文件锁暂时失败，启动期重试并显式记录错误。
var logger = app.Services.GetRequiredService<ILogger<Program>>();

// 启动最早处自检：进程完整性级别 + 临时目录写探针。
// Low IL（多因构建产物目录被打了 Low 标签）会让「读正常、写全被拒」，先把原因摆进日志。
Baihua.Core.Security.WindowsIntegrityGuard.LogSelfCheck(
    logger, app.Services.GetRequiredService<IHostEnvironment>().ContentRootPath);

{
    // SQLite 是本地文件：启动期失败通常只有"文件被占用/权限/磁盘满"几类，重试几次足够。
    // 全部失败时**直接退出**（systemd 会记为 failed），而不是带着没有表的库对外服务。
    const int maxAttempts = 5;
    var initialized = false;
    for (var attempt = 1; attempt <= maxAttempts; attempt++)
    {
        try
        {
            using var scope = app.Services.CreateScope();
            var report = await DatabaseInitializer.InitializeAsync(scope.ServiceProvider, logger);
            logger.LogInformation("数据库 {Database}（{Path}）初始化（第 {Attempt} 次尝试）：{Results}",
                DbConnections.DatabaseName, DbConnections.DatabasePath, attempt, string.Join("；", report.Messages));

            if (report.AllFailed)
            {
                if (attempt < maxAttempts)
                {
                    var retryDelay = TimeSpan.FromSeconds(attempt);
                    logger.LogWarning("数据库 {Database} 初始化全部失败（第 {Attempt}/{Max} 次），{Delay}s 后重试：{Messages}",
                        DbConnections.DatabaseName, attempt, maxAttempts, retryDelay.TotalSeconds,
                        string.Join("；", report.Messages));
                    await Task.Delay(retryDelay);
                    continue;
                }

                throw new InvalidOperationException(
                    $"数据库 {DbConnections.DatabasePath} 初始化失败：{string.Join("；", report.Messages)}");
            }

            initialized = true;
            if (!report.AllSucceeded)
            {
                logger.LogWarning("数据库 {Database} 部分表结构未就绪（服务继续启动）：{Messages}",
                    DbConnections.DatabaseName, string.Join("；", report.Messages));
            }

            // API Key 历史数据迁移（幂等）
            try
            {
                var aiDb = scope.ServiceProvider.GetRequiredService<AIDbContext>();
                scope.ServiceProvider.GetRequiredService<MigrationService>().MigrateApiKeysIfNeeded(aiDb);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "API Key 迁移失败（不影响启动）");
            }
            break;
        }
        catch (Exception ex) when (attempt < maxAttempts)
        {
            var delay = TimeSpan.FromSeconds(attempt);
            logger.LogWarning("数据库初始化异常（第 {Attempt}/{Max} 次）：{Message}；{Delay}s 后重试",
                attempt, maxAttempts, ex.Message, delay.TotalSeconds);
            await Task.Delay(delay);
        }
    }

    if (!initialized)
    {
        throw new InvalidOperationException($"数据库 {DbConnections.DatabasePath} 未能初始化，进程退出。");
    }
}

foreach (var module in modules)
{
    try
    {
        await module.InitializeAsync(app.Services);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "模块 {Module} 初始化失败", module.Name);
    }
}

// ---------------- 启动信息与生命周期 ----------------
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    try { logger.LogCritical(e.ExceptionObject as Exception, "Unhandled domain exception occurred"); } catch { }
};
TaskScheduler.UnobservedTaskException += (_, e) =>
{
    try { logger.LogError(e.Exception, "Unobserved task exception"); e.SetObserved(); } catch { }
};

var startupMonitor = Baihua.Modules.Family.Services.StartupMonitor.Instance;
startupMonitor.RecordStartup();

logger.LogInformation("===========================================");
logger.LogInformation("Baihua Server Starting...（模块：{Modules}）", string.Join(", ", modules.Select(m => m.Name)));
logger.LogInformation("Start time: {StartTime}", startupMonitor.StartTime.ToString("yyyy-MM-dd HH:mm:ss"));
logger.LogInformation("PID: {ProcessId}", Environment.ProcessId);
logger.LogInformation("Content Root: {ContentRoot}", app.Services.GetRequiredService<IHostEnvironment>().ContentRootPath);
logger.LogInformation("Environment: {Environment}", app.Environment.EnvironmentName);
logger.LogInformation("Database: {Database} ({Path})", DbConnections.DatabaseName, DbConnections.DatabasePath);
logger.LogInformation("Health: /health    Swagger: /swagger    MCP: /mcp");
logger.LogInformation("===========================================");

app.Lifetime.ApplicationStarted.Register(() =>
{
    _ = Task.Run(async () =>
    {
        try
        {
            var healthService = app.Services.GetRequiredService<SystemHealthService>();
            var report = await healthService.GetHealthReportAsync();
            var healthMessage = report.Status == "healthy"
                ? $"Health: {report.HealthScore}%"
                : $"Health: {report.HealthScore}% (Issues: {string.Join(", ", report.Components.Where(c => c.Status != "healthy").Select(c => c.Name))})";
            logger.LogInformation("System Status: {Status} - {HealthMessage}", report.Status, healthMessage);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "后台启动自检未完成");
        }
    });
});

app.Lifetime.ApplicationStopping.Register(() => logger.LogInformation("Baihua Server Stopping..."));
app.Lifetime.ApplicationStopped.Register(() => logger.LogInformation("Baihua Server Stopped"));

try
{
    app.Run();
}
catch (Exception ex)
{
    try { app.Services.GetService<ILogger<Program>>()?.LogCritical(ex, "Host terminated unexpectedly"); } catch { }
    throw;
}
finally
{
    try
    {
        singleInstanceMutex?.ReleaseMutex();
        singleInstanceMutex?.Dispose();
    }
    catch { }
}

static bool IsPrivateIpAddress(string host)
{
    if (System.Net.IPAddress.TryParse(host, out var ip))
    {
        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4)
        {
            if (bytes[0] == 10) return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            if (bytes[0] == 127) return true;
        }
    }
    return false;
}
