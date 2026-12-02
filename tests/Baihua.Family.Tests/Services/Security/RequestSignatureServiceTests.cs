using Baihua.Core.Models;
using Baihua.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Baihua.Core.Security;
using Baihua.Data;
using Baihua.Modules.Family.Services;
using Xunit;

namespace Baihua.Family.Tests.Services.Security;

public class RequestSignatureServiceTests
{
    private const string TestSecret = "test-secret-key-12345";

    private RequestSignatureService CreateService(string? secret = null, bool? replayProtection = null)
    {
        var config = new Dictionary<string, string?>
        {
            { "MobileAuth:SharedSecret", secret }
        };
        if (replayProtection.HasValue)
        {
            config["MobileAuth:ReplayProtection"] = replayProtection.Value.ToString();
        }
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(config)
            .Build();

        var serverAddressServiceMock = new Mock<ServerAddressService>(
            new Mock<IDbContextFactory<FamilyDbContext>>().Object,
            NullLogger<ServerAddressService>.Instance,
            configuration
        );

        return new RequestSignatureService(serverAddressServiceMock.Object, configuration, NullLogger<RequestSignatureService>.Instance);
    }

    [Fact]
    public void VerifySignature_ReturnsFalse_WhenNotConfigured()
    {
        var service = CreateService(null);
        var result = service.VerifySignature("GET", "/api/test", null, "1234567890:signature");
        Assert.False(result);
    }

    [Fact]
    public void VerifySignature_ReturnsFalse_WhenMissingSignatureHeader()
    {
        var service = CreateService(TestSecret);
        var result = service.VerifySignature("GET", "/api/test", null, null);
        Assert.False(result);
    }

    [Fact]
    public void VerifySignature_ReturnsFalse_WhenInvalidSignatureFormat()
    {
        var service = CreateService(TestSecret);
        var result = service.VerifySignature("GET", "/api/test", null, "invalid");
        Assert.False(result);
    }

    [Fact]
    public void VerifySignature_ReturnsFalse_WhenTimestampOutOfRange()
    {
        var service = CreateService(TestSecret);
        var pastTimestamp = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
        var signature = service.ComputeSignature("GET", "/api/test", null, pastTimestamp);
        var result = service.VerifySignature("GET", "/api/test", null, $"{pastTimestamp}:{signature}");
        Assert.False(result);
    }

    [Fact]
    public void VerifySignature_ReturnsTrue_WhenValidSignature()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = service.ComputeSignature("GET", "/api/test", null, timestamp);
        var result = service.VerifySignature("GET", "/api/test", null, $"{timestamp}:{signature}");
        Assert.True(result);
    }

    [Fact]
    public void VerifySignature_ReturnsTrue_WithRequestBody()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var body = "{\"name\":\"test\",\"value\":123}";
        var signature = service.ComputeSignature("POST", "/api/test", body, timestamp);
        var result = service.VerifySignature("POST", "/api/test", body, $"{timestamp}:{signature}");
        Assert.True(result);
    }

    [Fact]
    public void VerifySignature_ReturnsFalse_WithWrongBody()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = service.ComputeSignature("POST", "/api/test", "{\"name\":\"test\"}", timestamp);
        var result = service.VerifySignature("POST", "/api/test", "{\"name\":\"different\"}", $"{timestamp}:{signature}");
        Assert.False(result);
    }

    [Fact]
    public void VerifySignature_ReturnsFalse_WithWrongSecret()
    {
        var service = CreateService(TestSecret);
        var otherService = CreateService("different-secret");
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = otherService.ComputeSignature("GET", "/api/test", null, timestamp);
        var result = service.VerifySignature("GET", "/api/test", null, $"{timestamp}:{signature}");
        Assert.False(result);
    }

    [Fact]
    public void ComputeSignature_ProducesSameResultForSameInputs()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sig1 = service.ComputeSignature("GET", "/api/test", "body", timestamp);
        var sig2 = service.ComputeSignature("GET", "/api/test", "body", timestamp);
        Assert.Equal(sig1, sig2);
    }

    [Fact]
    public void ComputeSignature_DifferentMethod_ProducesDifferentResult()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sig1 = service.ComputeSignature("GET", "/api/test", null, timestamp);
        var sig2 = service.ComputeSignature("POST", "/api/test", null, timestamp);
        Assert.NotEqual(sig1, sig2);
    }

    [Fact]
    public void ComputeSignature_DifferentPath_ProducesDifferentResult()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sig1 = service.ComputeSignature("GET", "/api/test1", null, timestamp);
        var sig2 = service.ComputeSignature("GET", "/api/test2", null, timestamp);
        Assert.NotEqual(sig1, sig2);
    }

    // ── 防重放 ──

    [Fact]
    public void VerifySignature_ReplayedRequest_IsRejected()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var body = "{\"vaultId\":\"v1\"}";
        var signature = service.ComputeSignature("POST", "/mobile-vaults/push", body, timestamp);
        var header = $"{timestamp}:{signature}";

        Assert.True(service.VerifySignature("POST", "/mobile-vaults/push", body, header));
        // 同一 timestamp + 同一签名再次出现 = 重放
        Assert.False(service.VerifySignature("POST", "/mobile-vaults/push", body, header));
    }

    [Fact]
    public void VerifySignature_NewTimestamp_SameRequest_IsAccepted()
    {
        var service = CreateService(TestSecret);
        var body = "{\"vaultId\":\"v1\"}";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var first = service.ComputeSignature("POST", "/mobile-vaults/push", body, now);
        var second = service.ComputeSignature("POST", "/mobile-vaults/push", body, now - 1);

        Assert.True(service.VerifySignature("POST", "/mobile-vaults/push", body, $"{now}:{first}"));
        Assert.True(service.VerifySignature("POST", "/mobile-vaults/push", body, $"{now - 1}:{second}"));
    }

    [Fact]
    public void VerifySignature_ReplayProtectionDisabled_AllowsRepeat()
    {
        var service = CreateService(TestSecret, replayProtection: false);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = service.ComputeSignature("GET", "/mg/manifest", null, timestamp);
        var header = $"{timestamp}:{signature}";

        Assert.True(service.VerifySignature("GET", "/mg/manifest", null, header));
        Assert.True(service.VerifySignature("GET", "/mg/manifest", null, header));
    }

    [Fact]
    public void VerifySignature_MalformedBase64_ReturnsFalseWithoutThrowing()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var result = service.VerifySignature("GET", "/api/test", null, $"{timestamp}:not-base64@@@");
        Assert.False(result);
    }

    // ── 每设备派生密钥 ──

    [Fact]
    public void DeriveDeviceSecret_IsDeterministic_AndDeviceSpecific()
    {
        var service = CreateService(TestSecret);

        var a1 = service.DeriveDeviceSecret("device-a");
        var a2 = service.DeriveDeviceSecret("device-a");
        var b = service.DeriveDeviceSecret("device-b");

        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);
        Assert.NotEqual(TestSecret, a1);
    }

    [Fact]
    public void DeriveDeviceSecret_DiffersAcrossServers()
    {
        var server1 = CreateService("secret-one");
        var server2 = CreateService("secret-two");

        Assert.NotEqual(server1.DeriveDeviceSecret("device-a"), server2.DeriveDeviceSecret("device-a"));
    }

    [Fact]
    public void VerifySignature_AcceptsDeviceSecret_OnBusinessPath()
    {
        var service = CreateService(TestSecret);
        var deviceSecret = service.DeriveDeviceSecret("device-a");
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = service.ComputeSignature("GET", "/mg/manifest", null, timestamp, deviceSecret);

        Assert.True(service.VerifySignature("GET", "/mg/manifest", null, $"{timestamp}:{signature}", "device-a", allowRootSecret: false));
    }

    [Fact]
    public void VerifySignature_RejectsRootSecret_OnBusinessPath()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = service.ComputeSignature("GET", "/mg/manifest", null, timestamp, TestSecret);

        // 根密钥只能用于配对引导，不能用于业务接口
        Assert.False(service.VerifySignature("GET", "/mg/manifest", null, $"{timestamp}:{signature}", "device-a", allowRootSecret: false));
    }

    [Fact]
    public void VerifySignature_RejectsOtherDeviceSecret()
    {
        var service = CreateService(TestSecret);
        var otherSecret = service.DeriveDeviceSecret("device-b");
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = service.ComputeSignature("GET", "/mg/manifest", null, timestamp, otherSecret);

        Assert.False(service.VerifySignature("GET", "/mg/manifest", null, $"{timestamp}:{signature}", "device-a", allowRootSecret: false));
    }

    [Fact]
    public void VerifySignature_RejectsBusinessPath_WithoutDeviceId()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = service.ComputeSignature("GET", "/mg/manifest", null, timestamp, TestSecret);

        Assert.False(service.VerifySignature("GET", "/mg/manifest", null, $"{timestamp}:{signature}", null, allowRootSecret: false));
    }

    [Fact]
    public void VerifySignature_AcceptsRootSecret_OnBootstrapPath()
    {
        var service = CreateService(TestSecret);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = service.ComputeSignature("POST", "/mg/pair", "{}", timestamp, TestSecret);

        Assert.True(service.VerifySignature("POST", "/mg/pair", "{}", $"{timestamp}:{signature}", "device-a", allowRootSecret: true));
    }
}
