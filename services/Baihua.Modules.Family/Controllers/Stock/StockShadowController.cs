using Baihua.Contracts.Stock;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.Stock;

/// <summary>
/// 影子模拟盘 API：虚拟组合的交易记录、组合总览、快照/净值。
/// 与真实账本完全隔离（独立表），零风险前向验证策略。
/// </summary>
[ApiController]
[Route("api/stock/shadow")]
public class StockShadowController : ControllerBase
{
    private readonly StockShadowService _shadow;
    private readonly ILogger<StockShadowController> _logger;

    public StockShadowController(StockShadowService shadow, ILogger<StockShadowController> logger)
    {
        _shadow = shadow;
        _logger = logger;
    }

    /// <summary>影子盘配置（本金 / 现金 / 启动日期）</summary>
    [HttpGet("config")]
    [ProducesResponseType(typeof(StockShadowConfigDto), 200)]
    public async Task<IActionResult> GetConfig(CancellationToken ct)
        => Ok(await _shadow.GetConfigAsync(ct));

    /// <summary>更新配置（已有持仓时不能改本金）</summary>
    [HttpPut("config")]
    [ProducesResponseType(typeof(StockShadowResult), 200)]
    public async Task<IActionResult> UpdateConfig([FromBody] StockShadowConfigDto request, CancellationToken ct)
        => Ok(await _shadow.UpdateConfigAsync(request.InitialCapital, ct));

    /// <summary>影子盘组合总览（含实时行情、规则结论）</summary>
    [HttpGet("portfolio")]
    [ProducesResponseType(typeof(StockShadowPortfolioDto), 200)]
    public async Task<IActionResult> GetPortfolio(CancellationToken ct)
        => Ok(await _shadow.GetPortfolioAsync(ct));

    /// <summary>记录一笔虚拟交易（buy / sell）</summary>
    [HttpPost("trade")]
    [ProducesResponseType(typeof(StockShadowResult), 200)]
    public async Task<IActionResult> RecordTrade([FromBody] StockShadowTradeRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _shadow.RecordTradeAsync(request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "影子盘记交易失败");
            return StatusCode(500, new StockShadowResult { Error = ex.Message });
        }
    }

    /// <summary>拍日终快照（同日重记）</summary>
    [HttpPost("snapshot")]
    [ProducesResponseType(typeof(StockShadowResult), 200)]
    public async Task<IActionResult> TakeSnapshot(CancellationToken ct)
        => Ok(await _shadow.TakeSnapshotAsync(ct));

    /// <summary>净值曲线（快照序列）</summary>
    [HttpGet("nav")]
    [ProducesResponseType(typeof(List<StockShadowSnapshotDto>), 200)]
    public async Task<IActionResult> GetNav(CancellationToken ct)
        => Ok(await _shadow.GetNavAsync(ct));

    /// <summary>交易流水</summary>
    [HttpGet("trades")]
    [ProducesResponseType(typeof(List<StockShadowTradeDto>), 200)]
    public async Task<IActionResult> GetTrades(CancellationToken ct)
        => Ok(await _shadow.GetTradesAsync(ct));
}
