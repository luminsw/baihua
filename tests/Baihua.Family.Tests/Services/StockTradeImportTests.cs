using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 成交明细导入：解析（日期/方向/价格/数量/手续费，成交金额列自动跳过）与落库（建仓、加仓摊薄、卖出结转、去重、DryRun）。
/// 与「持仓导入」的分工：持仓导入只对齐数量成本、不生成流水；这里生成流水，所以能和 /reconciliation 对上。
/// </summary>
public class StockTradeImportTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync(
        Action<FamilyDbContext>? seed = null)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            seed?.Invoke(db);
            await db.SaveChangesAsync();
        }
        return factory;
    }

    private static StockPortfolioService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    // ---- 解析器 ----

    [Fact]
    public void Parser_TabSeparatedBuy_ReadsAllFields()
    {
        var (rows, errors) = StockTradeParser.Parse("2026-12-08\t600036\t招商银行\t买入\t10.50\t200\t5.00");

        var row = Assert.Single(rows);
        Assert.Empty(errors);
        Assert.Equal("600036", row.Code);
        Assert.Equal("buy", row.Side);
        Assert.Equal(10.5m, row.Price);
        Assert.Equal(200m, row.Shares);
        Assert.Equal(5m, row.Fee);
        Assert.Equal(new DateTime(2026, 12, 8), row.TradeDate);
        Assert.True(row.DateParsed);
    }

    [Fact]
    public void Parser_SellWithAmountColumn_SkipsAmountAndUsesNextFee()
    {
        // 券商常把「成交金额」放在价格/数量之后：1000 × 11 = 11000 会被误认成手续费，必须跳过
        var (rows, errors) = StockTradeParser.Parse("2026-12-08  600036  卖出  11.00  1000  11000  12.30");

        var row = Assert.Single(rows);
        Assert.Empty(errors);
        Assert.Equal("sell", row.Side);
        Assert.Equal(11m, row.Price);
        Assert.Equal(1000m, row.Shares);
        Assert.Equal(12.3m, row.Fee);
    }

    [Fact]
    public void Parser_SkipsHeaderAndMenuLines_AndReportsBadRows()
    {
        var text = "成交日期\t证券代码\t成交数量\t成交价格\t成交金额\n" +
                   "资金股票  当日成交\n" +
                   "2026-12-08  600036  买入  10.00  100\n" +
                   "随便一行没有代码";
        var (rows, errors) = StockTradeParser.Parse(text);

        var row = Assert.Single(rows);
        Assert.Equal("600036", row.Code);
        Assert.Null(row.Fee);
        Assert.Single(errors);   // 只有「找不到 6 位代码」这一行报错
        Assert.Contains("6 位证券代码", errors[0]);
    }

    // ---- 落库 ----

    [Fact]
    public async Task Import_BuyCreatesHolding_AndDeductsCash()
    {
        var factory = await NewDbAsync(db => db.StockAccountCashes.Add(new StockAccountCash
        {
            Account = "招行", Cash = 100000m, UpdatedAt = DateTime.UtcNow
        }));
        var svc = NewService(factory);

        var result = await svc.ImportTradesAsync(new StockTradeImportRequest
        {
            Account = "招行",
            Text = "2026-12-08\t600036\t招商银行\t买入\t10.00\t200\t5.00"
        });

        Assert.True(result.Success);
        Assert.Equal(1, result.Applied);

        using var db2 = factory.CreateDbContext();
        var h = Assert.Single(db2.StockHoldings);
        Assert.Equal(200m, h.Shares);
        // 成本含买入费：(200 × 10 + 5) / 200 = 10.025
        Assert.Equal(10.025m, h.CostPrice);
        Assert.Equal(new DateTime(2026, 12, 8), h.OpenDate.Date);
        // 现金扣「成交金额 + 费用」
        var cash = Assert.Single(db2.StockAccountCashes);
        Assert.Equal(100000m - 2005m, cash.Cash);
    }

    [Fact]
    public async Task Import_SecondBuy_MergesWeightedCost()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.ImportTradesAsync(new StockTradeImportRequest
        {
            Account = "招行",
            Text = "2026-12-08\t600036\t招商银行\t买入\t10.00\t200\t0"
        });

        var second = await svc.ImportTradesAsync(new StockTradeImportRequest
        {
            Account = "招行",
            Text = "2026-12-09\t600036\t招商银行\t买入\t12.00\t300\t0"
        });

        Assert.Equal(1, second.Applied);
        using var db2 = factory.CreateDbContext();
        var h = Assert.Single(db2.StockHoldings);
        Assert.Equal(500m, h.Shares);
        // (200×10 + 300×12) / 500 = 11.2
        Assert.Equal(11.2m, h.CostPrice);
    }

    [Fact]
    public async Task Import_SellWithoutHolding_IsRejected()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var result = await svc.ImportTradesAsync(new StockTradeImportRequest
        {
            Account = "招行",
            Text = "2026-12-08\t600036\t卖出\t11.00\t100\t0"
        });

        Assert.Equal(0, result.Applied);
        Assert.Equal(1, result.Rejected);
        Assert.Contains("没有 600036 持仓", result.Rows[0].Message);

        using var db2 = factory.CreateDbContext();
        Assert.Empty(db2.StockHoldings);
        Assert.Empty(db2.StockTrades);
    }

    [Fact]
    public async Task Import_SellExceedingHolding_IsRejected_ButPartialSellApplies()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.ImportTradesAsync(new StockTradeImportRequest
        {
            Account = "招行",
            Text = "2026-12-08\t600036\t买入\t10.00\t200\t0\n2026-12-09\t600036\t卖出\t11.00\t300\t0"
        });

        // 同一份文本里「先买后卖」按日期排序处理：买 200 成功，卖 300 超过持仓 → 拒绝
        var result = await svc.ImportTradesAsync(new StockTradeImportRequest
        {
            Account = "招行",
            Text = "2026-12-10\t600036\t卖出\t11.00\t150\t0"
        });

        Assert.Equal(1, result.Applied);
        using var db2 = factory.CreateDbContext();
        Assert.Equal(50m, Assert.Single(db2.StockHoldings).Shares);
        // 卖出流水带上实现盈亏：(11 − 10) × 150 − 0 = 150
        var sell = Assert.Single(db2.StockTrades.Where(t => t.Side == "sell"));
        Assert.Equal(150m, sell.RealizedPnl);
    }

    [Fact]
    public async Task Import_SameTextTwice_SkipsDuplicates()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        var text = "2026-12-08\t600036\t买入\t10.00\t200\t5.00";

        var first = await svc.ImportTradesAsync(new StockTradeImportRequest { Account = "招行", Text = text });
        Assert.Equal(1, first.Applied);

        var second = await svc.ImportTradesAsync(new StockTradeImportRequest { Account = "招行", Text = text });
        Assert.Equal(0, second.Applied);
        Assert.Equal(1, second.Skipped);

        using var db2 = factory.CreateDbContext();
        Assert.Single(db2.StockTrades);
        Assert.Equal(200m, Assert.Single(db2.StockHoldings).Shares);
    }

    [Fact]
    public async Task Import_DifferentFee_IsNotTreatedAsDuplicate()
    {
        // 同日同价同量但费用不同的两笔真实成交不能被误吞（旧去重键不含费用）
        var factory = await NewDbAsync(db => db.StockTrades.Add(new StockTrade
        {
            Code = "600036", Account = "招行", Side = "buy", Shares = 200m, Price = 10m,
            Fee = 1m, RealizedPnl = 0m, TradeDate = new DateTime(2026, 12, 8), CreatedAt = DateTime.UtcNow
        }));
        var svc = NewService(factory);

        var result = await svc.ImportTradesAsync(new StockTradeImportRequest
        {
            Account = "招行", Text = "2026-12-08\t600036\t买入\t10.00\t200\t5.00"
        });

        Assert.Equal(1, result.Applied);
        Assert.Equal(0, result.Skipped);
        using var db2 = factory.CreateDbContext();
        Assert.Equal(2, await db2.StockTrades.CountAsync());
    }

    [Fact]
    public async Task Import_DryRun_WritesNothing()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var result = await svc.ImportTradesAsync(new StockTradeImportRequest
        {
            Account = "招行",
            DryRun = true,
            Text = "2026-12-08\t600036\t买入\t10.00\t200\t5.00"
        });

        Assert.True(result.DryRun);
        Assert.Equal(1, result.Applied);   // 预览里能看到「将记 1 笔」
        using var db2 = factory.CreateDbContext();
        Assert.Empty(db2.StockHoldings);
        Assert.Empty(db2.StockTrades);
    }

    [Fact]
    public async Task ImportedTrades_ReconcileWithHoldings()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.ImportTradesAsync(new StockTradeImportRequest
        {
            Account = "招行",
            Text = "2026-12-08\t600036\t买入\t10.00\t200\t0"
        });
        await svc.ImportTradesAsync(new StockTradeImportRequest
        {
            Account = "招行",
            Text = "2026-12-09\t600036\t卖出\t11.00\t100\t0"
        });

        var recon = await svc.GetReconciliationAsync();

        var item = Assert.Single(recon.Items);
        Assert.Equal("ok", item.Status);
        Assert.Equal(100m, item.HoldingShares);
        Assert.Equal(100m, item.LedgerShares);
    }
}
