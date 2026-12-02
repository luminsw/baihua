using Baihua.Core.Security;
using Xunit;

namespace Baihua.Family.Tests.Services.Security;

public class DeviceTokenVerifierTests
{
    private const string DeviceToken = "f3c1a9e2b74d48c0a5e6f708192a3b4c";

    [Fact]
    public void IsAcceptable_ReturnsTrue_WhenTokenMatches()
    {
        Assert.True(DeviceTokenVerifier.IsAcceptable(DeviceToken, DeviceToken));
    }

    [Fact]
    public void IsAcceptable_ReturnsFalse_WhenTokenDiffers()
    {
        var other = "0000a9e2b74d48c0a5e6f708192a3b4c";
        Assert.False(DeviceTokenVerifier.IsAcceptable(other, DeviceToken));
    }

    [Fact]
    public void IsAcceptable_ReturnsFalse_WhenTokenMissing()
    {
        Assert.False(DeviceTokenVerifier.IsAcceptable(null, DeviceToken));
        Assert.False(DeviceTokenVerifier.IsAcceptable("", DeviceToken));
        Assert.False(DeviceTokenVerifier.IsAcceptable("   ", DeviceToken));
    }

    [Fact]
    public void IsAcceptable_ReturnsFalse_WhenDeviceHasNoToken()
    {
        // 设备未登记令牌（老旧授权记录）→ 不能仅凭 deviceId 通过
        Assert.False(DeviceTokenVerifier.IsAcceptable(DeviceToken, null));
        Assert.False(DeviceTokenVerifier.IsAcceptable(DeviceToken, ""));
    }

    [Fact]
    public void IsAcceptable_ReturnsFalse_WhenLengthDiffers()
    {
        Assert.False(DeviceTokenVerifier.IsAcceptable(DeviceToken + "x", DeviceToken));
        Assert.False(DeviceTokenVerifier.IsAcceptable(DeviceToken[..8], DeviceToken));
    }
}
