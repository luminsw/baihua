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
        IReadOnlyList<string>? imageNames = null,
        string? model = null)
        => new(prompt, negative, size, seconds, guidance, steps, seed, imageNames ?? Array.Empty<string>(), model);

    private static JsonElement Workflow(Dictionary<string, object> workflow) =>
        JsonDocument.Parse(JsonSerializer.Serialize(workflow, JsonSerializerOptions.Web)).RootElement;

    private static JsonElement Inputs(JsonElement wf, string node) =>
        wf.GetProperty(node).GetProperty("inputs");

    private static bool HasNode(JsonElement wf, string classType) =>
        wf.EnumerateObject().Any(p => p.Value.GetProperty("class_type").GetString() == classType);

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
    public void BuildEdit_WithMultipleImages_FeedsEditPlusSlots()
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("edit",
            Params(imageNames: ["ref1.png", "ref2.png", "ref3.png"], prompt: "中文指令")).Workflow);

        // 主图走模板节点 4 LoadImage → 5 Scale；中文 prompt 直接进 EditPlus 节点 7（不英译）
        Assert.Equal("ref1.png", Inputs(wf, "4").GetProperty("image").GetString());
        Assert.Equal("中文指令", Inputs(wf, "7").GetProperty("prompt").GetString());
        Assert.Equal("5", Inputs(wf, "7").GetProperty("image1")[0].GetString());

        // 第二、三张：110/111 与 120/121，分别接到 EditPlus 的 image2 / image3
        Assert.Equal("ref2.png", Inputs(wf, "110").GetProperty("image").GetString());
        Assert.Equal("110", Inputs(wf, "111").GetProperty("image")[0].GetString());
        Assert.Equal("111", Inputs(wf, "7").GetProperty("image2")[0].GetString());
        Assert.Equal("121", Inputs(wf, "7").GetProperty("image3")[0].GetString());

        // KSampler：latent 来自 VAEEncode(6)，positive 来自 EditPlus(7)
        Assert.Equal("6", Inputs(wf, "9").GetProperty("latent_image")[0].GetString());
        Assert.Equal("7", Inputs(wf, "9").GetProperty("positive")[0].GetString());
    }

    [Fact]
    public void BuildEdit_DownscalesReferences_ToConfiguredMaxSide()
    {
        // 默认 768：控制参考图缩放与 latent 尺寸，避免 16GB XPU 上 OOM
        var wf = Workflow(CreateWorkflows().Build("edit", Params(imageNames: ["a.png", "b.png"])).Workflow);

        Assert.Equal("ImageScaleToMaxDimension", wf.GetProperty("5").GetProperty("class_type").GetString());
        Assert.Equal(768, Inputs(wf, "5").GetProperty("largest_size").GetInt32());
        Assert.Equal("ImageScaleToMaxDimension", wf.GetProperty("111").GetProperty("class_type").GetString());
        Assert.Equal(768, Inputs(wf, "111").GetProperty("largest_size").GetInt32());
    }

    [Fact]
    public void BuildEdit_AlignsMaxSideTo16()
    {
        var wf = Workflow(CreateWorkflows(o => o.EditImageMaxSide = 777)
            .Build("edit", Params(imageNames: ["a.png"])).Workflow);

        Assert.Equal(768, Inputs(wf, "5").GetProperty("largest_size").GetInt32());
    }

    [Fact]
    public void BuildEdit_ClampsMaxSide()
    {
        var low = Workflow(CreateWorkflows(o => o.EditImageMaxSide = 10)
            .Build("edit", Params(imageNames: ["a.png"])).Workflow);
        var high = Workflow(CreateWorkflows(o => o.EditImageMaxSide = 99999)
            .Build("edit", Params(imageNames: ["a.png"])).Workflow);

        Assert.Equal(384, Inputs(low, "5").GetProperty("largest_size").GetInt32());
        Assert.Equal(1280, Inputs(high, "5").GetProperty("largest_size").GetInt32());
    }

    [Fact]
    public void BuildEdit_WithSingleImage_KeepsTemplateTopology()
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("edit", Params(imageNames: ["only.png"])).Workflow);

        Assert.Equal("only.png", Inputs(wf, "4").GetProperty("image").GetString());
        Assert.Equal("7", Inputs(wf, "9").GetProperty("positive")[0].GetString());
        Assert.Equal("5", Inputs(wf, "7").GetProperty("image1")[0].GetString());
        // 没有多余的多参考图节点
        Assert.False(wf.TryGetProperty("110", out _));
    }

    [Fact]
    public void Build_ReturnsSameEndpointAsEndpointFor()
    {
        var workflows = CreateWorkflows();

        foreach (var kind in new[] { "text2image", "t2v", "i2v" })
        {
            var (_, endpoint) = workflows.Build(kind, Params(imageNames: ["in.png"]));
            Assert.Equal(ComfyStudioWorkflows.EndpointFor(kind), endpoint);
        }
        var (_, editEndpoint) = workflows.Build("edit", Params(imageNames: ["in.png"]));
        Assert.Equal(ComfyStudioWorkflows.MainEndpoint, editEndpoint);
    }

    // ---------------- 文生图 ----------------

    [Theory]
    [InlineData(null, 768)]    // 默认 768（512 下细节不足）
    [InlineData("384", 384)]
    [InlineData("640", 640)]
    [InlineData("768", 768)]
    [InlineData("1024", 768)]  // 超过上限夹到 768
    [InlineData("100", 384)]   // 低于下限夹到 384
    [InlineData("abc", 768)]   // 非法档位回落默认
    public void BuildText2Image_ClampsSize(string? size, int expected)
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("text2image", Params(size: size)).Workflow);

        Assert.Equal(expected, Inputs(wf, "1").GetProperty("width").GetInt32());
        Assert.Equal(expected, Inputs(wf, "1").GetProperty("height").GetInt32());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(99)]
    public void BuildText2Image_AlwaysUsesOfficialEightSteps(int? steps)
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("text2image", Params(steps: steps)).Workflow);

        // OVQwen21TurboSampling 的 steps 选项只有 [8]，传别的值 ComfyUI 会校验失败
        Assert.Equal(8, Inputs(wf, "4").GetProperty("steps").GetInt32());
    }

    [Theory]
    [InlineData("道祖老子登临老君山，仙气飘飘", true)]
    [InlineData("一只猫", true)]
    [InlineData("风景，8K 超清", false)]  // 已自带画质词，不重复追加
    public void EnhanceText2ImagePrompt_AppendsSuffixToShortPrompts(string prompt, bool enhanced)
    {
        var result = ComfyStudioWorkflows.EnhanceText2ImagePrompt(prompt);

        Assert.Equal(enhanced, result.Contains(ComfyStudioWorkflows.Text2ImageQualitySuffix, StringComparison.Ordinal));
        Assert.StartsWith(prompt.TrimEnd('，', '。'), result);
    }

    [Fact]
    public void EnhanceText2ImagePrompt_SkipsLongOrAlreadyEnhancedPrompts()
    {
        var longPrompt = new string('山', 70);
        Assert.Equal(longPrompt, ComfyStudioWorkflows.EnhanceText2ImagePrompt(longPrompt));
        Assert.Equal("风景，8K 超清", ComfyStudioWorkflows.EnhanceText2ImagePrompt("风景，8K 超清"));
        Assert.Equal("电影级画面", ComfyStudioWorkflows.EnhanceText2ImagePrompt("电影级画面"));
        Assert.Equal("", ComfyStudioWorkflows.EnhanceText2ImagePrompt(""));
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

    [Fact]
    public void BuildEdit_UsesFixedCfgOne()
    {
        // Qwen-Image-Edit 官方推荐 cfg=1（反向提示词不生效），不再有 FluxGuidance 节点
        var wf = Workflow(CreateWorkflows()
            .Build("edit", Params(imageNames: ["in.png"], guidance: 9.0)).Workflow);
        Assert.Equal(1.0, Inputs(wf, "9").GetProperty("cfg").GetDouble(), 3);
    }

    [Theory]
    [InlineData(null, "qwen-image-edit.json")]
    [InlineData("qwen", "qwen-image-edit.json")]
    [InlineData("QWEN", "qwen-image-edit.json")]
    [InlineData("flux", "flux-kontext-edit.json")]
    [InlineData("FLUX", "flux-kontext-edit.json")]
    [InlineData("未知模型", "qwen-image-edit.json")]
    public void BuildEdit_SelectsWorkflowByModel(string? model, string expectedName)
    {
        var wf = Workflow(CreateWorkflows()
            .Build("edit", Params(imageNames: ["in.png"], model: model)).Workflow);

        // Qwen 路径有 Lightning LoRA 节点 12 / CLIPLoader(qwen_image)；
        // FLUX 路径是 DualCLIPLoader(flux) + FluxGuidance，无节点 12。
        var isFlux = expectedName == "flux-kontext-edit.json";
        Assert.Equal(!isFlux, HasNode(wf, "LoraLoaderModelOnly"));
        Assert.Equal(isFlux, HasNode(wf, "DualCLIPLoader"));
        Assert.Equal(isFlux ? 20 : 8, Inputs(wf, isFlux ? "11" : "9").GetProperty("steps").GetInt32());
    }

    [Fact]
    public void BuildEdit_FluxUsesPromptAndGuidance()
    {
        var wf = Workflow(CreateWorkflows()
            .Build("edit", Params(imageNames: ["in.png"], guidance: 3.5, steps: 12, model: "flux")).Workflow);

        Assert.Equal("一只猫", Inputs(wf, "7").GetProperty("text").GetString());
        Assert.Equal(3.5, Inputs(wf, "9").GetProperty("guidance").GetDouble(), 3);
        Assert.Equal(12, Inputs(wf, "11").GetProperty("steps").GetInt32());
        Assert.Equal("in.png", Inputs(wf, "4").GetProperty("image").GetString());
    }

    [Fact]
    public void BuildEdit_FluxChainsReferenceLatents()
    {
        var wf = Workflow(CreateWorkflows()
            .Build("edit", Params(imageNames: ["a.png", "b.png", "c.png"], model: "flux")).Workflow);

        Assert.Equal("b.png", Inputs(wf, "110").GetProperty("image").GetString());
        Assert.Equal("c.png", Inputs(wf, "120").GetProperty("image").GetString());
        Assert.Equal("113", Inputs(wf, "123").GetProperty("conditioning")[0].GetString());
        // 三张参考图串联后，FluxGuidance 的 conditioning 指向最后一节 123
        Assert.Equal("123", Inputs(wf, "9").GetProperty("conditioning")[0].GetString());
    }

    [Fact]
    public void IsFluxModel_IsCaseInsensitive()
    {
        Assert.True(ComfyStudioWorkflows.IsFluxModel("flux"));
        Assert.True(ComfyStudioWorkflows.IsFluxModel("FLUX"));
        Assert.False(ComfyStudioWorkflows.IsFluxModel("qwen"));
        Assert.False(ComfyStudioWorkflows.IsFluxModel(null));
    }

    [Fact]
    public void BuildEdit_AppliesLightningLora()
    {
        var wf = Workflow(CreateWorkflows()
            .Build("edit", Params(imageNames: ["in.png"])).Workflow);

        Assert.Equal("LoraLoaderModelOnly", wf.GetProperty("12").GetProperty("class_type").GetString());
        Assert.Equal("Qwen-Image-Edit-2509-Lightning-8steps-V1.0-bf16.safetensors",
            Inputs(wf, "12").GetProperty("lora_name").GetString());
        Assert.Equal(1.0, Inputs(wf, "12").GetProperty("strength_model").GetDouble(), 3);
        // KSampler 的模型来自 LoRA 节点，LoRA 的模型来自 UNETLoader
        Assert.Equal("12", Inputs(wf, "9").GetProperty("model")[0].GetString());
        Assert.Equal("1", Inputs(wf, "12").GetProperty("model")[0].GetString());
    }

    [Theory]
    [InlineData(null, 8)]
    [InlineData(0, 4)]
    [InlineData(12, 12)]
    [InlineData(100, 16)]
    public void BuildEdit_ClampsSteps(int? steps, int expected)
    {
        var workflows = CreateWorkflows();

        var wf = Workflow(workflows.Build("edit", Params(imageNames: ["in.png"], steps: steps)).Workflow);

        Assert.Equal(expected, Inputs(wf, "9").GetProperty("steps").GetInt32());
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

        var wf = Workflow(workflows.Build("i2v", Params(imageNames: ["start.png"], seed: 7, seconds: 2)).Workflow);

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
            ["qwen_image_edit_2509_fp8_e4m3fn.safetensors"] = "my-qwen-edit.safetensors"
        });

        var wf = Workflow(workflows.Build("edit", Params(imageNames: ["cat.png"])).Workflow);

        Assert.Equal("my-qwen-edit.safetensors", Inputs(wf, "1").GetProperty("unet_name").GetString());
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
