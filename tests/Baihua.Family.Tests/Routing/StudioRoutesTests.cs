using Baihua.Family.Tests.TestDoubles;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Baihua.Family.Tests.Routing;

/// <summary>
/// 生成工作室路由回归。
///
/// 背景：页面上四个启/停按钮走 <c>POST /api/studio/service/{name}/{action}</c>；但属性路由里
/// <c>{action}</c> 是保留 token，会按"动作名"匹配（该动作名为 Service），于是 /start、/stop
/// 全部 404 —— 按钮点了只会报错（2026-11-30 实机日志：service/text2image/stop → 404）。
/// 现已拆成 <c>service/{name}/start</c> 与 <c>service/{name}/stop</c> 两条显式路由，这里锁死。
/// </summary>
[Collection("Routing")]
public sealed class StudioRoutesTests
{
    [Fact]
    public void StudioServiceStartStopEndpoints_Exist_AndNoReservedActionToken()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), "baihua-studio-routes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHome);
        var oldHome = Environment.GetEnvironmentVariable("BAIHUA_HOME");
        Environment.SetEnvironmentVariable("BAIHUA_HOME", tempHome);
        Baihua.Contracts.BaihuaPaths.Reset();

        try
        {
            using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("BAIHUA_SKIP_MUTEX", "true");
                    builder.UseSetting("BAIHUA_SKIP_ACCESS_CONTROL", "true");
                    builder.ConfigureServices(services =>
                    {
                        var dbPath = Path.Combine(tempHome, "baihua.db");
                        TestSqliteDb.ConfigureSqlite(services, dbPath, dbPath);
                    });
                });

            using var _ = factory.CreateClient(); // 触发宿主构建（端点在此注册）

            var endpoints = factory.Services.GetServices<EndpointDataSource>()
                .SelectMany(ds => ds.Endpoints)
                .OfType<RouteEndpoint>()
                .ToList();

            var patterns = endpoints
                .Select(e => new
                {
                    Pattern = (e.RoutePattern.RawText ?? string.Empty).Trim('/'),
                    Methods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? Array.Empty<string>()
                })
                .ToList();

            var studioPatterns = patterns
                .Where(p => p.Pattern.StartsWith("api/studio", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.NotEmpty(studioPatterns);

            // 启/停两条显式路由必须存在，且是 POST
            foreach (var expected in new[] { "api/studio/service/{name}/start", "api/studio/service/{name}/stop" })
            {
                var match = studioPatterns.FirstOrDefault(p =>
                    string.Equals(p.Pattern, expected, StringComparison.OrdinalIgnoreCase));
                Assert.True(match != null, $"缺少路由 {expected}；现有 studio 路由：\n  " +
                                          string.Join("\n  ", studioPatterns.Select(p => p.Pattern)));
                Assert.Contains("POST", match!.Methods);
            }

            // 不得再用保留 token {action}（否则 /start、/stop 都会匹配不到 → 404）
            var withReservedToken = studioPatterns
                .Where(p => (p.Pattern.Contains("{action}", StringComparison.OrdinalIgnoreCase) ||
                             p.Pattern.Contains("{controller}", StringComparison.OrdinalIgnoreCase)) )
                .Select(p => p.Pattern)
                .ToList();
            Assert.True(withReservedToken.Count == 0,
                "studio 路由不能使用保留 token {action}/{controller}（按动作名/控制器名匹配，会导致 404）：\n  " +
                string.Join("\n  ", withReservedToken));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAIHUA_HOME", oldHome);
            Baihua.Contracts.BaihuaPaths.Reset();
            try { Directory.Delete(tempHome, recursive: true); } catch { }
        }
    }
}
