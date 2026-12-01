using Baihua.Core.Services;
using Xunit;

namespace Baihua.Family.Tests.Services.Studio;

/// <summary>
/// 提示词英译的完整性判定：线上免费模型偶发半截返回（"Group photo," / "…, big"），
/// 半截指令会被 FLUX Kontext 当成无指令、把参考图原样重建，必须在提交前拦下重试。
/// </summary>
public sealed class ComfyStudioPromptTranslatorTests
{
    private const string Source = "合影，服装用婚纱照，背景海边日出，表情大笑";

    [Theory]
    [InlineData("Group photo,")]
    [InlineData("Group photo, wearing wedding attire")]
    [InlineData("Group photo, wedding attire, seaside sunrise background, big")]
    public void IncompleteTranslation_IsRejected(string translated)
    {
        Assert.False(ComfyStudioPromptTranslator.IsCompleteTranslation(Source, translated));
    }

    [Theory]
    [InlineData("Group photo, wedding attire, seaside sunrise background, everyone laughing.")]
    [InlineData("Turn the photo into a watercolor painting, keep the composition.")]
    public void CompleteTranslation_IsAccepted(string translated)
    {
        Assert.True(ComfyStudioPromptTranslator.IsCompleteTranslation(Source, translated));
    }

    [Fact]
    public void ShortSource_NotPenalized()
    {
        Assert.True(ComfyStudioPromptTranslator.IsCompleteTranslation("一只猫", "A cat"));
    }
}
