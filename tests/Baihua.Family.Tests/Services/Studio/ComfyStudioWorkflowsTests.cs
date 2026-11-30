using System.Text.Json;
using Baihua.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Baihua.Family.Tests.Services.Studio;

/// <summary>
/// 工作流模板装配（ComfyStudioWorkflows）测试：节点映射、参数夹取、默认负面词、
/// 模型替换表，以及"能力 → ComfyUI 端点"的单一来源。节点号写错只会在真机生成时
/// 才以 "工作流缺少节点 X" 暴露，这里用单测锁死。
/// </summary>
public sealed class ComfyStudioWorkflowsTests
{
    private static ComfyStudioWorkflows CreateWorkflows(Action<ComfyStudioOptions>? configure = null)
    {
        var options = new ComfyStudioOptions
        {
            ResourceDirectory = Path.Combine(StudioHost.RepoRoot(), "services", "Baihua.Core", "ComfyStudio")
        };
        configure?.Invoke(options);
        return new ComfyStudioWorkflows(
            NullLogger<ComfyStudioWorkflows>.Instance,
            Microsoft.Extensions.Options.Options.Create(options));
    }

    private static StudioGenerateParams Params(
        string prompt = "一只猫",
        string? negative = null,
        string? size = null,
        int? seconds = null,
        double? guidance = null,
        int? steps = null,
        int? seed = null,
        string? imageName = null)
        => new(prompt, negative, size, seconds, guidance, steps, seed, imageName);

    private static JsonElement Workflow(Dictionary<string, object> workflow) =>
        JsonDocument.Parse(JsonSerializer.Serialize(workflow, JsonSerializerOptions.Web)).RootElement;

    private static JsonElement Inputs(JsonElement wf, string node) =>
        wf.GetProperty(node).GetProperty("inputs");

    [Fact]
    public void ResourceDirectory_PointsAtShippedTemplates()
    {
        var workflows = CreateWorkflows();

        foreach (var (kind, file) in workflows.WorkflowFiles)
        {
            var path = Path.Combine(workflows.ResourceDirectory, "workflows", file);
            Assert.True(File.Exists(path), $"{kind} 的工作流模板缺失: {path}");
        }
        Assert.True(File.Exists(Path.Combine(workflows.ResourceDirectory, "presets.json")));
    }

    [Theory]
    [InlineData("text2image", "ov")]
    [InlineData("edit", "main")]
    [InlineData("t2v", "main")]
    [InlineData("i2v", "main")]
    public void EndpointFor_MapsCapabilityToComfyInstance(string kind, string expected)
    {
        Assert.Equal(expected, ComfyStudioWorkflows.EndpointFor(kind));
    }

    [Fact]
    public void EndpointFor_UnknownKind_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => ComfyStudioWorkflows.EndpointFor("video3d"));
    }

    [Fact]
    public void Build_ReturnsSameEndpointAsEndpointFor()
    {
        var workflows = CreateWorkflows();

        foreach (var kind in new[] { "text2image", "t2v", "i2v" })
        {
            var (_, endpoint) = workflows.Build(kind, Params(imageName: "in.png"));
            Assert.Equal(ComfyStudioWorkflows.EndpointFor(kind), endpoint);
        }
        var (_, editEndpoint) = workflows.Build("edit", Params(imageName: "in.png"));
        Assert.Equal(ComfyStudioWorkflows.MainEndpoint, editEndpoint);
    }

    // ---------------- 文生图 ----------------

    [Theory]
    [InlineData(null, 512)]
    [InlineData("384", 384)]
    [InlineData("640", 640)]
    [InlineData("768", 768)]
    [InlineData("1024", 768)]  // 超过上限夹到 768
    [InlineData("100", 384)]   // 低于下限夹到 384
    [InlineData("abc", 512)]   // 非法档位回落默认
    public void BuildText2Image_ClampsSize(string? size, int expected)
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("text2image", Params(size: size)).Workflow);

        Assert.Equal(expected, Inputs(wf, "1").GetProperty("width").GetInt32());
        Assert.Equal(expected, Inputs(wf, "1").GetProperty("height").GetInt32());
    }

    [Theory]
    [InlineData(null, 8)]
    [InlineData(0, 1)]
    [InlineData(4, 4)]
    [InlineData(99, 16)]
    public void BuildText2Image_ClampsSteps(int? steps, int expected)
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("text2image", Params(steps: steps)).Workflow);

        Assert.Equal(expected, Inputs(wf, "4").GetProperty("steps").GetInt32());
    }

    [Fact]
    public void BuildText2Image_InjectsPromptSeedAndDefaultNegative()
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("text2image", Params(prompt: "赛博朋克柴犬", seed: 1234)).Workflow);

        Assert.Equal("赛博朋克柴犬", Inputs(wf, "2").GetProperty("text").GetString());
        Assert.Equal(ComfyStudioWorkflows.DefaultNegative, Inputs(wf, "3").GetProperty("text").GetString());
        Assert.Equal(1234, Inputs(wf, "4").GetProperty("seed").GetInt32());
    }

    [Fact]
    public void BuildText2Image_UsesCustomNegative()
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("text2image", Params(negative: "低质量")).Workflow);

        Assert.Equal("低质量", Inputs(wf, "3").GetProperty("text").GetString());
    }

    // ---------------- 图生图 ----------------

    [Fact]
    public void BuildEdit_WithoutImage_Throws()
    {
        var workflows = CreateWorkflows();

        var ex = Assert.Throws<InvalidOperationException>(() => workflows.Build("edit", Params()));
        Assert.Contains("图生图需要上传图片", ex.Message);
    }

    [Theory]
    [InlineData(null, 2.5)]
    [InlineData(0.1, 1.0)]
    [InlineData(3.0, 3.0)]
    [InlineData(9.0, 5.0)]
    public void BuildEdit_ClampsGuidance(double? guidance, double expected)
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("edit", Params(imageName: "in.png", guidance: guidance)).Workflow);

        Assert.Equal(expected, Inputs(wf, "9").GetProperty("guidance").GetDouble(), 3);
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData(0, 1)]
    [InlineData(12, 12)]
    [InlineData(100, 40)]
    public void BuildEdit_ClampsSteps(int? steps, int expected)
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("edit", Params(imageName: "in.png", steps: steps)).Workflow);

        Assert.Equal(expected, Inputs(wf, "11").GetProperty("steps").GetInt32());
    }

    // ---------------- 文生视频 ----------------

    [Theory]
    [InlineData(null, 49)]
    [InlineData(2, 33)]
    [InlineData(3, 49)]
    [InlineData(99, 49)]
    public void BuildT2v_ConvertsSecondsToFrameCount(int? seconds, int expectedLength)
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("t2v", Params(seconds: seconds)).Workflow);

        Assert.Equal(expectedLength, Inputs(wf, "7").GetProperty("length").GetInt32());
        Assert.Equal(480, Inputs(wf, "7").GetProperty("width").GetInt32());
        Assert.Equal(320, Inputs(wf, "7").GetProperty("height").GetInt32());
        Assert.Equal(42, Inputs(wf, "8").GetProperty("seed").GetInt32()); // 默认 seed=42
    }

    // ---------------- 图生视频 ----------------

    [Fact]
    public void BuildI2v_WithoutImage_Throws()
    {
        var workflows = CreateWorkflows();

        var ex = Assert.Throws<InvalidOperationException>(() => workflows.Build("i2v", Params()));
        Assert.Contains("图生视频需要上传起始图片", ex.Message);
    }

    [Fact]
    public void BuildI2v_ForcesSeed42_EvenWhenSeedSupplied()
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("i2v", Params(imageName: "start.png", seed: 7, seconds: 2)).Workflow);

        // 固定 seed=42：规避随机种子造成的块状伪影（见 docs/COMFY_MULTIMODAL.md）
        Assert.Equal(42, Inputs(wf, "9").GetProperty("seed").GetInt32());
        Assert.Equal("start.png", Inputs(wf, "8").GetProperty("image").GetString());
        Assert.Equal(33, Inputs(wf, "7").GetProperty("length").GetInt32());
    }

    [Fact]
    public void Build_UnknownKind_Throws()
    {
        var workflows = CreateWorkflows();

        Assert.Throws<InvalidOperationException>(() => workflows.Build("video3d", Params()));
    }

    // ---------------- 模型替换表 ----------------

    [Fact]
    public void Build_AppliesModelOverrides()
    {
        var workflows = CreateWorkflows(o => o.ModelOverrides = new Dictionary<string, string>
        {
            ["flux1-dev-kontext_fp8_scaled.safetensors"] = "my-kontext.safetensors"
        });

        var wf = Workflow(workflows.Build("edit", Params(imageName: "cat.png")).Workflow);

        Assert.Equal("my-kontext.safetensors", Inputs(wf, "1").GetProperty("unet_name").GetString());
        // 替换表只针对模型文件；用户上传的图片名必须原样保留（不能被替换表改写）
        Assert.Equal("cat.png", Inputs(wf, "4").GetProperty("image").GetString());
    }

    [Fact]
    public void Build_DoesNotMutateTemplateBetweenCalls()
    {
        var workflows = CreateWorkflows();

        var first = Workflow(workflows.Build("text2image", Params(prompt: "第一个")).Workflow);
        var second = Workflow(workflows.Build("text2image", Params(prompt: "第二个")).Workflow);

        Assert.Equal("第一个", Inputs(first, "2").GetProperty("text").GetString());
        Assert.Equal("第二个", Inputs(second, "2").GetProperty("text").GetString());
    }

    [Fact]
    public void PresetsFile_HasGroupsForEditableCapabilities()
    {
        var workflows = CreateWorkflows();
        var presetsPath = Path.Combine(workflows.ResourceDirectory, "presets.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(presetsPath));

        // 工作台页面用 presetGroup.Groups 渲染灵感库；至少 edit / text2image 必须有内容
        foreach (var kind in new[] { "text2image", "edit" })
        {
            Assert.True(doc.RootElement.TryGetProperty(kind, out var cap), $"presets.json 缺少 {kind}");
            Assert.True(cap.GetProperty("groups").GetArrayLength() > 0, $"presets.json 的 {kind} 没有分组");
        }
    }
}
