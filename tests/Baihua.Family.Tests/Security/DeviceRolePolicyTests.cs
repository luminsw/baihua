using Baihua.Contracts.Devices;
using Baihua.Core.Security;
using Xunit;

namespace Baihua.Family.Tests.Security;

public class DeviceRolePolicyTests
{
    [Fact]
    public void Guest_cannot_access_webui_or_upload_or_backup_or_manage()
    {
        Assert.False(DeviceRolePolicy.CanAccessWebUi(DeviceRoles.Guest));
        Assert.False(DeviceRolePolicy.HasCapability(DeviceRoles.Guest, DeviceCapability.VaultWrite));
        Assert.False(DeviceRolePolicy.HasCapability(DeviceRoles.Guest, DeviceCapability.DeviceBackup));
        Assert.False(DeviceRolePolicy.HasCapability(DeviceRoles.Guest, DeviceCapability.DeviceManage));

        // 访客仍可使用移动端基础功能
        Assert.True(DeviceRolePolicy.HasCapability(DeviceRoles.Guest, DeviceCapability.VaultSync));
        Assert.True(DeviceRolePolicy.HasCapability(DeviceRoles.Guest, DeviceCapability.AiChat));
        Assert.True(DeviceRolePolicy.HasCapability(DeviceRoles.Guest, DeviceCapability.Learn));
    }

    [Fact]
    public void Family_can_use_all_mobile_features_and_webui_but_cannot_manage_devices()
    {
        Assert.True(DeviceRolePolicy.CanAccessWebUi(DeviceRoles.Family));
        Assert.True(DeviceRolePolicy.HasCapability(DeviceRoles.Family, DeviceCapability.VaultSync));
        Assert.True(DeviceRolePolicy.HasCapability(DeviceRoles.Family, DeviceCapability.VaultWrite));
        Assert.True(DeviceRolePolicy.HasCapability(DeviceRoles.Family, DeviceCapability.AiChat));
        Assert.True(DeviceRolePolicy.HasCapability(DeviceRoles.Family, DeviceCapability.Learn));
        Assert.True(DeviceRolePolicy.HasCapability(DeviceRoles.Family, DeviceCapability.DeviceBackup));
        Assert.False(DeviceRolePolicy.HasCapability(DeviceRoles.Family, DeviceCapability.DeviceManage));
    }

    [Fact]
    public void Admin_has_all_capabilities()
    {
        foreach (var cap in Enum.GetValues<DeviceCapability>())
        {
            Assert.True(DeviceRolePolicy.HasCapability(DeviceRoles.Admin, cap), $"admin should have {cap}");
        }
        Assert.True(DeviceRolePolicy.CanAccessWebUi(DeviceRoles.Admin));
    }

    [Fact]
    public void Unknown_or_empty_role_normalizes_to_family()
    {
        Assert.Equal(DeviceRoles.Family, DeviceRoles.Normalize(null));
        Assert.Equal(DeviceRoles.Family, DeviceRoles.Normalize(""));
        Assert.Equal(DeviceRoles.Family, DeviceRoles.Normalize("root"));
        Assert.Equal(DeviceRoles.Guest, DeviceRoles.Normalize(" Guest "));
        Assert.True(DeviceRoles.IsValid("admin"));
        Assert.False(DeviceRoles.IsValid("root"));
        Assert.False(DeviceRoles.IsValid(null));
    }

    [Fact]
    public void CapabilityRules_map_mobile_paths()
    {
        Assert.Equal(DeviceCapability.AiChat, DeviceCapabilityRules.GetRequiredCapability("/api/ai/chat/completion"));
        Assert.Equal(DeviceCapability.WebUiAccess, DeviceCapabilityRules.GetRequiredCapability("/mg/webui/session"));
        Assert.Equal(DeviceCapability.DeviceBackup, DeviceCapabilityRules.GetRequiredCapability("/mg/device-backup"));
        Assert.Equal(DeviceCapability.VaultWrite, DeviceCapabilityRules.GetRequiredCapability("/mobile-vaults/push"));
        Assert.Equal(DeviceCapability.VaultWrite, DeviceCapabilityRules.GetRequiredCapability("/mobile-vaults/unpush"));
        Assert.Equal(DeviceCapability.VaultSync, DeviceCapabilityRules.GetRequiredCapability("/mg/manifest"));
        Assert.Equal(DeviceCapability.Learn, DeviceCapabilityRules.GetRequiredCapability("/mg/learn/banks"));
        Assert.Equal(DeviceCapability.VaultSync, DeviceCapabilityRules.GetRequiredCapability("/api/vaults/abc/notes-batch"));
        Assert.Equal(DeviceCapability.WebUiAccess, DeviceCapabilityRules.GetRequiredCapability("/mg/pair/code"));
        Assert.Equal(DeviceCapability.DeviceManage, DeviceCapabilityRules.GetRequiredCapability("/mg/pair/code/refresh"));

        // 设备管理路径需要 DeviceManage，但客户端自助解绑对所有角色开放
        Assert.Equal(DeviceCapability.DeviceManage, DeviceCapabilityRules.GetRequiredCapability("/mg/devices/pending"));
        Assert.Equal(DeviceCapability.DeviceManage, DeviceCapabilityRules.GetRequiredCapability("/mg/devices/role"));
        Assert.Equal(DeviceCapability.None, DeviceCapabilityRules.GetRequiredCapability("/mg/devices/revoke"));

        // WebUI 管理端设备接口同样要求设备管理能力（回环 WebUI 调用由中间件单独放行）
        Assert.Equal(DeviceCapability.DeviceManage, DeviceCapabilityRules.GetRequiredCapability("/api/devices/authorized"));
        Assert.Equal(DeviceCapability.DeviceManage, DeviceCapabilityRules.GetRequiredCapability("/api/devices/role"));
        Assert.Equal(DeviceCapability.DeviceManage, DeviceCapabilityRules.GetRequiredCapability("/api/devices/revoke"));
    }
}
