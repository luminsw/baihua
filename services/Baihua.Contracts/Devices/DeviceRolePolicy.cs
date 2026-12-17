namespace Baihua.Contracts.Devices;

/// <summary>
/// 移动设备角色：管理员 / 家庭成员 / 访客。
/// </summary>
public static class DeviceRoles
{
    public const string Admin = "admin";
    public const string Family = "family";
    public const string Guest = "guest";

    public static readonly string[] All = [Admin, Family, Guest];

    /// <summary>空值或未知角色一律回退为家庭成员。</summary>
    public static string Normalize(string? role)
    {
        if (string.IsNullOrWhiteSpace(role)) return Family;
        var normalized = role.Trim().ToLowerInvariant();
        return normalized is Admin or Family or Guest ? normalized : Family;
    }

    public static bool IsValid(string? role) =>
        !string.IsNullOrWhiteSpace(role) &&
        Array.IndexOf(All, role.Trim().ToLowerInvariant()) >= 0;

    public static string GetDisplayName(string? role) => Normalize(role) switch
    {
        Admin => "管理员",
        Family => "家庭成员",
        Guest => "访客",
        _ => "家庭成员"
    };
}

/// <summary>
/// 移动端功能能力位。
/// </summary>
[Flags]
public enum DeviceCapability
{
    None = 0,
    VaultSync = 1,
    VaultWrite = 2,
    AiChat = 4,
    Learn = 8,
    DeviceBackup = 16,
    DeviceManage = 32,
    WebUiAccess = 64
}

/// <summary>
/// 角色 → 能力矩阵（服务端权威定义）。
/// 管理员：全部能力；
/// 家庭成员：除设备管理外的全部移动端能力（含 WebUI）；
/// 访客：仅移动端基础功能（知识库同步读取、AI 对话、学习题库），不能访问 WebUI、不能上传知识库、不能备份设备、不能管理设备。
/// </summary>
public static class DeviceRolePolicy
{
    public static DeviceCapability GetCapabilities(string? role) => DeviceRoles.Normalize(role) switch
    {
        DeviceRoles.Admin =>
            DeviceCapability.VaultSync | DeviceCapability.VaultWrite | DeviceCapability.AiChat |
            DeviceCapability.Learn | DeviceCapability.DeviceBackup | DeviceCapability.DeviceManage |
            DeviceCapability.WebUiAccess,
        DeviceRoles.Family =>
            DeviceCapability.VaultSync | DeviceCapability.VaultWrite | DeviceCapability.AiChat |
            DeviceCapability.Learn | DeviceCapability.DeviceBackup | DeviceCapability.WebUiAccess,
        DeviceRoles.Guest =>
            DeviceCapability.VaultSync | DeviceCapability.AiChat | DeviceCapability.Learn,
        _ => DeviceCapability.VaultSync
    };

    public static bool HasCapability(string? role, DeviceCapability capability) =>
        capability == DeviceCapability.None ||
        (GetCapabilities(role) & capability) == capability;

    public static bool CanAccessWebUi(string? role) =>
        HasCapability(role, DeviceCapability.WebUiAccess);
}
