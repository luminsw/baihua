using Baihua.Contracts.Draw;
using Xunit;

namespace Baihua.Family.Tests.Services.Studio;

/// <summary>
/// OOM 后的"停哪个服务"建议（StudioServiceHints）：只建议其它实例，不把出错任务自己用的
/// 那个实例（:8189 的图生图/视频生成同属 comfy-main）算进来，也不重复提示同一个端口。
/// </summary>
public sealed class StudioServiceHintsTests
{
    private static List<StudioServiceStatusDto> Services(bool allReady = true) =>
    [
        new() { Key = "text2image", Label = "文生图", Port = 8188, Ready = allReady, Group = "comfy-ov" },
        new() { Key = "edit", Label = "图生图", Port = 8189, Ready = allReady, Group = "comfy-main" },
        new() { Key = "video", Label = "视频生成", Port = 8189, Ready = allReady, Group = "comfy-main" },
        new() { Key = "vision", Label = "视觉理解", Port = 8000, Ready = allReady, Group = "ovms" }
    ];

    private static List<StudioCapabilityDto> Capabilities() =>
    [
        new() { Kind = "text2image", Service = "text2image" },
        new() { Kind = "edit", Service = "edit" },
        new() { Kind = "t2v", Service = "video" },
        new() { Kind = "i2v", Service = "video" },
        new() { Kind = "vision", Service = "vision" },
        new() { Kind = "video2text", Service = "vision" }
    ];

    [Fact]
    public void BuildViews_MergesSharedInstanceIntoOneCard()
    {
        var views = StudioServiceHints.BuildViews(Services());

        Assert.Equal(3, views.Count);
        Assert.Equal(["text2image", "edit", "vision"], views.Select(v => v.Key).ToArray());

        var shared = views.Single(v => v.Key == "edit");
        Assert.Equal(8189, shared.Port);
        Assert.Equal("图生图 / 视频生成", shared.Label);
        Assert.Equal(["edit", "video"], shared.Keys);
        Assert.True(shared.Ready);

        Assert.Equal("文生图", views.Single(v => v.Key == "text2image").Label);
        Assert.Equal("视觉理解", views.Single(v => v.Key == "vision").Label);
    }

    [Fact]
    public void BuildViews_NotReadyInstance_ShowsNotReady()
    {
        var services = Services(allReady: false);
        services.Single(s => s.Key == "video").Ready = true; // 同一实例任一侧就绪即视为就绪

        var shared = StudioServiceHints.BuildViews(services).Single(v => v.Key == "edit");

        Assert.True(shared.Ready);
    }

    [Fact]
    public void BuildViews_NullOrEmpty_ReturnsEmpty()
    {
        Assert.Empty(StudioServiceHints.BuildViews(null));
        Assert.Empty(StudioServiceHints.BuildViews(Array.Empty<StudioServiceStatusDto>()));
    }

    [Fact]
    public void EditOom_SuggestsOtherInstances_NotItsOwnPort()
    {
        var suggestions = StudioServiceHints.SuggestStops(Services(), Capabilities(), "edit");

        Assert.Equal(["text2image", "vision"], suggestions.Select(s => s.Key).OrderBy(k => k).ToArray());
        Assert.DoesNotContain(suggestions, s => s.Port == 8189);
    }

    [Fact]
    public void VideoOom_BehavesLikeEdit_SinceSameInstance()
    {
        var suggestions = StudioServiceHints.SuggestStops(Services(), Capabilities(), "i2v");

        Assert.DoesNotContain(suggestions, s => s.Port == 8189);
        Assert.Contains(suggestions, s => s.Key == "text2image");
    }

    [Fact]
    public void Text2ImageOom_SuggestsMainInstanceOnlyOnce_PlusVision()
    {
        var suggestions = StudioServiceHints.SuggestStops(Services(), Capabilities(), "text2image");

        Assert.DoesNotContain(suggestions, s => s.Key == "text2image");
        // :8189 的图生图/视频生成是同一个实例，只提示一次
        Assert.Single(suggestions.Where(s => s.Port == 8189));
        Assert.Contains(suggestions, s => s.Key == "vision");
    }

    [Fact]
    public void VisionOom_SuggestsComfyInstances()
    {
        var suggestions = StudioServiceHints.SuggestStops(Services(), Capabilities(), "vision");

        Assert.DoesNotContain(suggestions, s => s.Key == "vision");
        Assert.Contains(suggestions, s => s.Port == 8188);
        Assert.Contains(suggestions, s => s.Port == 8189);
    }

    [Fact]
    public void OnlyReadyServicesAreSuggested()
    {
        var services = Services(allReady: false);
        services.Single(s => s.Key == "text2image").Ready = true;

        var suggestions = StudioServiceHints.SuggestStops(services, Capabilities(), "edit");

        Assert.Equal(["text2image"], suggestions.Select(s => s.Key).ToArray());
    }

    [Fact]
    public void UnknownKind_DoesNotExcludeAnyInstance()
    {
        var suggestions = StudioServiceHints.SuggestStops(Services(), Capabilities(), "unknown-kind");

        Assert.Equal(3, suggestions.Count); // 8188 + 8189（去重）+ 8000
    }

    [Theory]
    [InlineData(null)]
    public void NullServices_ReturnsEmpty(IEnumerable<StudioServiceStatusDto>? services)
    {
        Assert.Empty(StudioServiceHints.SuggestStops(services, Capabilities(), "edit"));
    }
}
