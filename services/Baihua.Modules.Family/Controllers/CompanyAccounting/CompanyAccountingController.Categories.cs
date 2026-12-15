using Baihua.Contracts.CompanyAccounting;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.CompanyAccounting;

public partial class CompanyAccountingController
{
    /// <summary>当前账套可用分类（预置 + 自定义）</summary>
    [HttpGet("categories")]
    [ProducesResponseType(typeof(CompanyCategoryListDto), 200)]
    public Task<IActionResult> GetCategories(CancellationToken ct)
        => RunAsync(async () => Ok(await _service.GetCategoriesAsync(ct)), "获取分类失败");

    /// <summary>新增自定义分类</summary>
    [HttpPost("categories")]
    [ProducesResponseType(typeof(CompanyCategoryDto), 200)]
    public Task<IActionResult> CreateCategory([FromBody] CompanyCategoryRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.CreateCategoryAsync(request, ct)), "新建分类失败");

    /// <summary>删除自定义分类（历史流水保留原分类）</summary>
    [HttpDelete("categories/{id:guid}")]
    public Task<IActionResult> DeleteCategory(Guid id, CancellationToken ct)
        => RunAsync(async () =>
        {
            await _service.DeleteCategoryAsync(id, ct);
            return Ok(new { ok = true });
        }, "删除分类失败");
}
