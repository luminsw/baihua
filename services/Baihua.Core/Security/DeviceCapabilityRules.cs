using Baihua.Contracts.Devices;

namespace Baihua.Core.Security;

/// <summary>
/// 移动端请求路径 → 所需能力（角色权限中间件使用）。
/// </summary>
public static class DeviceCapabilityRules
{
    public static DeviceCapability GetRequiredCapability(string path)
    {
        if (string.IsNullOrEmpty(path)) return DeviceCapability.None;
        var p = path.ToLowerInvariant();

        if (p.StartsWith("/api/ai/chat")) return DeviceCapability.AiChat;
        if (p.StartsWith("/mg/webui/session")) return DeviceCapability.WebUiAccess;
        // 配对码可用于添加/授权新设备，不应让访客读取；刷新配对码属于设备管理。
        if (p.StartsWith("/mg/pair/code/refresh")) return DeviceCapability.DeviceManage;
        if (p.StartsWith("/mg/pair/code")) return DeviceCapability.WebUiAccess;

        if (p == "/mg/devices" || p.StartsWith("/mg/devices/"))
        {
            // 客户端删除服务器时的自助解绑对任意已授权设备开放
            if (p.StartsWith("/mg/devices/revoke")) return DeviceCapability.None;
            return DeviceCapability.DeviceManage;
        }

        // WebUI 管理端设备接口（/api/devices/*）：设备清单、授权、撤销、改角色等
        // 都属于设备管理能力。WebUI 同机回环调用由下方中间件单独放行，局域网设备直连则按角色校验。
        if (p == "/api/devices" || p.StartsWith("/api/devices/"))
            return DeviceCapability.DeviceManage;

        if (p.StartsWith("/mobile-vaults/push") || p.StartsWith("/mobile-vaults/unpush"))
            return DeviceCapability.VaultWrite;
        if (p.StartsWith("/mg/device-backup")) return DeviceCapability.DeviceBackup;

        // 知识库同步/读取类路径：所有角色都可使用
        if (p.StartsWith("/mg/manifest") || p.StartsWith("/mg/file") || p.StartsWith("/mg/file_chunk")
            || p.StartsWith("/mg/cards") || p.StartsWith("/mg/vaults") || p.StartsWith("/mg/verify-token")
            || p.StartsWith("/mg/note-count") || p.StartsWith("/api/sync/")
            || p.StartsWith("/api/vaults")
            || p.StartsWith("/vault/manifest") || p.StartsWith("/vault/file") || p.StartsWith("/vault/file_chunk"))
            return DeviceCapability.VaultSync;

        if (p.StartsWith("/mg/learn/")) return DeviceCapability.Learn;

        return DeviceCapability.None;
    }

    public static string GetDeniedMessage(DeviceCapability capability, string? role)
    {
        var roleName = DeviceRoles.GetDisplayName(role);
        var feature = capability switch
        {
            DeviceCapability.WebUiAccess => "访问 WebUI",
            DeviceCapability.DeviceManage => "管理设备",
            DeviceCapability.DeviceBackup => "备份设备",
            DeviceCapability.VaultWrite => "向服务器上传知识库",
            DeviceCapability.Learn => "使用题库学习",
            DeviceCapability.AiChat => "使用 AI 对话",
            DeviceCapability.VaultSync => "同步知识库",
            _ => "使用该功能"
        };
        return $"权限不足：{roleName}设备无权{feature}";
    }
}
