using Baihua.Contracts;
using Baihua.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

[Collection(ProcessEnvCollection.Name)]
public class LocalRuntimeSettingsServiceTests
{
    [Fact]
    public void DefaultsOff_AndPersistsAcrossInstances()
    {
        var oldHome = Environment.GetEnvironmentVariable("BAIHUA_HOME");
        var temp = Path.Combine(Path.GetTempPath(), "baihua-local-runtime-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("BAIHUA_HOME", temp);
        BaihuaPaths.Reset();
        try
        {
            var first = new LocalRuntimeSettingsService(NullLogger<LocalRuntimeSettingsService>.Instance);
            Assert.False(first.GetAutoStart());

            first.SetAutoStart(true);
            var reloaded = new LocalRuntimeSettingsService(NullLogger<LocalRuntimeSettingsService>.Instance);
            Assert.True(reloaded.GetAutoStart());
            Assert.Contains("\"autoStart\":true", File.ReadAllText(Path.Combine(temp, "local-runtime-settings.json")));

            reloaded.SetAutoStart(false);
            Assert.False(new LocalRuntimeSettingsService(NullLogger<LocalRuntimeSettingsService>.Instance).GetAutoStart());
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAIHUA_HOME", oldHome);
            BaihuaPaths.Reset();
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    public static TheoryData<string, string?> ManagedRuntimePortCases()
    {
        var cases = new TheoryData<string, string?>();
        // LocalRuntimeService.Definitions 按平台定义受管运行时：
        // macOS = MLX / MLX-VLM，Windows / Linux = OVMS（:8000）。
        if (OperatingSystem.IsMacOS())
        {
            cases.Add("http://127.0.0.1:8010/v1", "mlx");
            cases.Add("http://127.0.0.1:8011/v1", "mlx-vlm");
            cases.Add("http://127.0.0.1:8000/v1", null);
        }
        else
        {
            cases.Add("http://127.0.0.1:8000/v1", "ovms");
            cases.Add("http://127.0.0.1:8010/v1", null);
            cases.Add("http://127.0.0.1:8011/v1", null);
        }
        cases.Add("http://127.0.0.1:11434/v1", null);
        return cases;
    }

    [Theory]
    [MemberData(nameof(ManagedRuntimePortCases))]
    public void ResolveRuntimeIdForBaseUrl_MatchesManagedRuntimePorts(string baseUrl, string? expected)
    {
        Assert.Equal(expected, LocalRuntimeService.ResolveRuntimeIdForBaseUrl(baseUrl));
    }
}
