using Baihua.Core.Modules;
using Baihua.Core.Services;
using Baihua.Modules.Vault.Services;
using Baihua.Modules.Vault.Services.Uplink;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Baihua.Modules.Vault;

/// <summary>知识库模块装配（原先由独立的 Baihua.Vault 服务在自己的 Program.cs 中注册）。</summary>
public sealed class VaultModule : IBaihuaModule
{
    /// <inheritdoc />
    public string Name => "Vault";

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        // 检索/笔记读写：控制器与跨模块调用（MCP 工具）共用同一实现
        services.AddSingleton<IVaultQueryService, VaultQueryService>();

        // 百花 → 花阁 上行（管理员直传）：绑定凭据、清单扫描、签名客户端与任务编排
        services.AddHttpClient("BaihuaUplink", client =>
        {
            client.Timeout = TimeSpan.FromMinutes(5);
        });
        services.AddSingleton<UplinkTargetStore>();
        services.AddSingleton<UplinkClient>();
        services.AddSingleton<VaultUplinkService>();

        // 知识库索引调度：合并为单进程后只在这里注册一次（原先靠"只有 Vault 服务注册"来避免重复索引）
        services.AddHostedService<VaultIndexSchedulerService>();
    }
}
