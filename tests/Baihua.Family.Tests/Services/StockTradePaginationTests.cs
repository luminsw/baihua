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
/// 流水分页与增量导出。
///
/// 这里重点盯两件容易做错、错了又不明显的事：
/// ① 汇总必须按「过滤后的全量」算——若按本页算，翻页时手续费和已实现会变，用户会当成账错；
/// ② 结束日期必须是闭区间——用「&lt;= to」会把 to 当天 09:30 的成交漏掉，而这种漏在 100 条里看不出来。
/// </summary>
public class StockTradePaginationTests
{
    private static readonly DateTime Today = DateTime.Today;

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

    private static StockTrade Trade(int day, string side, decimal shares, decimal price,
        decimal fee = 0m, decimal realized = 0m, string account = "招行", string code = "600036",
        int hour = 10)
        => new()
        {
            Code = code, Account = account, Side = side, Shares = shares, Price = price, Fee = fee,
            RealizedPnl = realized, TradeDate = Today.AddDays(-day).AddHours(hour),
            Note = "", CreatedAt = DateTime.UtcNow
        };

    // ---------- 分页边界 ----------

    [Fact]
    public async Task EmptyLedger_ReturnsZeroInsteadOfThrowing()
    {
        var factory = await NewDbAsync();
        var page = await NewService(factory).GetTradesPageAsync(new StockTradeQuery());

        Assert.Empty(page.Items);
        Assert.Equal(0, page.Total);
        Assert.Equal(0, page.TotalPages);
        Assert.False(page.HasPrev);
        Assert.False(page.HasNext);
    }

    [Fact]
    public async Task LastPage_HoldsTheRemainder()
    {
        var factory = await NewDbAsync(db =>
        {
            for (var i = 0; i < 250; i++) db.StockTrades.Add(Trade(i % 240, "buy", 100, 10m + i));
        });

        var page = await NewService(factory).GetTradesPageAsync(new StockTradeQuery { Page = 3, PageSize = 100 });

        Assert.Equal(250, page.Total);
        Assert.Equal(3, page.TotalPages);
        Assert.Equal(50, page.Items.Count);
        Assert.True(page.HasPrev);
        Assert.False(page.HasNext);
    }

    [Fact]
    public async Task PageBeyondEnd_ReturnsEmptyPageButKeepsTotal()
    {
        var factory = await NewDbAsync(db =>
        {
            for (var i = 0; i < 30; i++) db.StockTrades.Add(Trade(i, "buy", 100, 10m));
        });

        var page = await NewService(factory).GetTradesPageAsync(new StockTradeQuery { Page = 99, PageSize = 10 });

        Assert.Empty(page.Items);
        // 总数仍要报，否则前端会把「翻过头」显示成「这个条件没有流水」
        Assert.Equal(30, page.Total);
        Assert.Equal(3, page.TotalPages);
        Assert.False(page.HasNext);
    }

    [Fact]
    public async Task PageZero_ClampsToOne_AndSaysSo()
    {
        var factory = await NewDbAsync(db => db.StockTrades.Add(Trade(0, "buy", 100, 10m)));

        var page = await NewService(factory).GetTradesPageAsync(new StockTradeQuery { Page = 0 });

        Assert.Equal(1, page.Page);
        Assert.Single(page.Items);
        Assert.Contains("页码", page.Hint);
    }

    [Fact]
    public async Task PageSizeZero_FallsBackToDefault()
    {
        var factory = await NewDbAsync(db => db.StockTrades.Add(Trade(0, "buy", 100, 10m)));

        var page = await NewService(factory).GetTradesPageAsync(new StockTradeQuery { PageSize = 0 });

        Assert.Equal(StockTradeQuery.DefaultPageSize, page.PageSize);
        Assert.Contains("每页条数", page.Hint);
    }

    [Fact]
    public async Task PageSizeOverLimit_IsClampedAndExplained()
    {
        var factory = await NewDbAsync(db => db.StockTrades.Add(Trade(0, "buy", 100, 10m)));

        var page = await NewService(factory).GetTradesPageAsync(new StockTradeQuery { PageSize = 99999 });

        Assert.Equal(StockTradeQuery.MaxPageSize, page.PageSize);
        Assert.Contains("导出", page.Hint);
    }

    // ---------- 排序 ----------

    [Fact]
    public async Task OrdersByDateDescendingThenIdDescending()
    {
        var factory = await NewDbAsync(db =>
        {
            // 同一天早录入的 id 小，倒序时应该排在后面
            db.StockTrades.Add(Trade(1, "buy", 100, 10m));
            db.StockTrades.Add(Trade(1, "sell", 100, 11m));
            db.StockTrades.Add(Trade(0, "buy", 200, 12m));
        });

        var page = await NewService(factory).GetTradesPageAsync(new StockTradeQuery());

        Assert.Equal(3, page.Items.Count);
        Assert.Equal(Today, page.Items[0].TradeDate.Date);       // 最新的一天在最前
        Assert.Equal("sell", page.Items[1].Side);                 // 同日按 Id 倒序
        Assert.Equal("buy", page.Items[2].Side);
    }

    // ---------- 过滤 ----------

    [Fact]
    public async Task FiltersByAccountAndCode_Together()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockTrades.Add(Trade(0, "buy", 100, 10m, account: "招行", code: "600036"));
            db.StockTrades.Add(Trade(0, "buy", 100, 10m, account: "招行", code: "000001"));
            db.StockTrades.Add(Trade(0, "buy", 100, 10m, account: "华泰", code: "600036"));
        });

        var page = await NewService(factory).GetTradesPageAsync(
            new StockTradeQuery { Account = "招行", Code = "600036" });

        Assert.Equal(1, page.Total);
        Assert.Equal("600036", page.Items[0].Code);
    }

    [Fact]
    public async Task EndDate_IsInclusiveForIntradayTrades()
    {
        var factory = await NewDbAsync(db =>
        {
            var day = Today.AddDays(-3);
            db.StockTrades.Add(new StockTrade
            {
                Code = "600036", Account = "招行", Side = "buy", Shares = 100, Price = 10m,
                TradeDate = day.AddHours(9).AddMinutes(30), CreatedAt = DateTime.UtcNow
            });
            db.StockTrades.Add(new StockTrade
            {
                Code = "600036", Account = "招行", Side = "sell", Shares = 100, Price = 11m,
                TradeDate = day.AddDays(1).AddHours(9), CreatedAt = DateTime.UtcNow
            });
        });

        var page = await NewService(factory).GetTradesPageAsync(
            new StockTradeQuery { To = Today.AddDays(-3) });

        // 只到 -3 日：当天 09:30 的买入要在里面，次日 09:00 的卖出不能进来
        Assert.Equal(1, page.Total);
        Assert.Equal("buy", page.Items[0].Side);
    }

    [Fact]
    public async Task ReversedRange_IsSwappedWithHint()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockTrades.Add(Trade(5, "buy", 100, 10m));
            db.StockTrades.Add(Trade(1, "buy", 100, 10m));
            db.StockTrades.Add(Trade(30, "buy", 100, 10m));
        });

        var page = await NewService(factory).GetTradesPageAsync(new StockTradeQuery
        {
            From = Today.AddDays(-1),
            To = Today.AddDays(-5)
        });

        Assert.Equal(2, page.Total);           // -5..-1 两天都在区间内，-30 不在
        Assert.Contains("对调", page.Hint);
    }

    // ---------- 汇总口径 ----------

    [Fact]
    public async Task Summary_CoversWholeFilteredSet_NotJustCurrentPage()
    {
        var factory = await NewDbAsync(db =>
        {
            // 250 笔买入，每笔 100 股 × 10 元、费用 5 元 → 全量买入额 250000、费用 1250
            for (var i = 0; i < 250; i++)
                db.StockTrades.Add(Trade(i, "buy", 100, 10m, fee: 5m));
        });

        var page2 = await NewService(factory).GetTradesPageAsync(
            new StockTradeQuery { Page = 2, PageSize = 100 });

        Assert.Equal(100, page2.Items.Count);
        Assert.Equal(250_000m, page2.BuyAmount);
        Assert.Equal(1_250m, page2.Fee);
    }

    [Fact]
    public async Task Summary_IgnoresAdjustRowsInAmountButCountsThem()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockTrades.Add(Trade(0, "buy", 100, 10m, fee: 5m));
            db.StockTrades.Add(Trade(1, "sell", 100, 12m, fee: 6m, realized: 200m));
            // 送转：股数变、价格 0，不是买卖额
            db.StockTrades.Add(new StockTrade
            {
                Code = "600036", Account = "招行", Side = "adjust", Shares = 50, Price = 0m,
                TradeDate = Today.AddDays(-2), CreatedAt = DateTime.UtcNow
            });
        });

        var page = await NewService(factory).GetTradesPageAsync(new StockTradeQuery());

        Assert.Equal(3, page.Total);
        Assert.Equal(1_000m, page.BuyAmount);
        Assert.Equal(1_200m, page.SellAmount);
        Assert.Equal(11m, page.Fee);
        Assert.Equal(200m, page.RealizedPnl);
    }

    // ---------- 增量导出 ----------

    private static StockTrade OldTrade(DateTime createdAt, string side = "buy")
        => new()
        {
            Code = "600036", Account = "招行", Side = side, Shares = 100, Price = 10m,
            TradeDate = Today.AddDays(-10), CreatedAt = createdAt
        };

    [Fact]
    public async Task FullExport_MarksItselfAsFull_AndKeepsEverything()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockTrades.Add(OldTrade(DateTime.UtcNow.AddDays(-40)));
            db.StockTrades.Add(OldTrade(DateTime.UtcNow.AddDays(-1)));
        });

        var ledger = await NewService(factory).GetExportAsync();

        Assert.Equal(ExportModes.Full, ledger.Mode);
        Assert.Null(ledger.Since);
        Assert.Equal(2, ledger.Trades.Count);
    }

    [Fact]
    public async Task IncrementalExport_OnlyCarriesRecordsAfterSince()
    {
        var since = DateTime.UtcNow.AddDays(-7);
        var factory = await NewDbAsync(db =>
        {
            db.StockTrades.Add(OldTrade(DateTime.UtcNow.AddDays(-40)));
            db.StockTrades.Add(OldTrade(DateTime.UtcNow.AddDays(-3)));
            db.StockTrades.Add(OldTrade(DateTime.UtcNow.AddDays(-1), "sell"));
        });

        var ledger = await NewService(factory).GetExportAsync(since);

        Assert.Equal(ExportModes.Incremental, ledger.Mode);
        Assert.Equal(since, ledger.Since);
        Assert.Equal(2, ledger.Trades.Count);
        // 持仓/现金是「当前状态」，增量时仍取全量，否则恢复出来是残缺账本
        Assert.Contains(ledger.Warnings, w => w.Contains("增量档"));
    }

    [Fact]
    public async Task IncrementalExport_ReconciliationStillSeesOldTrades()
    {
        // 只按增量窗口对账，会把老持仓全判成「没有买入流水」——这里确认对账吃的是全量
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "测试股", Shares = 100, CostPrice = 10m, Account = "招行",
                OpenDate = Today.AddDays(-60), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockTrades.Add(OldTrade(DateTime.UtcNow.AddDays(-40)));
        });

        var ledger = await NewService(factory).GetExportAsync(DateTime.UtcNow.AddDays(-1));

        Assert.Empty(ledger.Trades);
        Assert.DoesNotContain(ledger.Warnings, w => w.Contains("缺买入流水"));
    }

    // ---------- 恢复护栏 ----------

    private static StockLedgerExportDto IncrementalLedger() => new()
    {
        Source = "baihua-stock-ledger",
        Version = 1,
        Mode = ExportModes.Incremental,
        Since = DateTime.UtcNow.AddDays(-7),
        ExportedAt = DateTime.Now
    };

    [Fact]
    public async Task Restore_RejectsIncrementalAsReplace()
    {
        var factory = await NewDbAsync();

        var result = await NewService(factory).RestoreAsync(new StockLedgerRestoreRequest
        {
            Ledger = IncrementalLedger(),
            Mode = "replace",
            Confirm = false
        });

        Assert.False(result.Success);
        Assert.Contains("增量", result.Message);
        Assert.Contains("merge", result.Message);
    }

    [Fact]
    public async Task Restore_RejectsIncrementalWhenModeOmitted()
    {
        // 不填 mode 时默认是 replace，同样必须拦住——这是用户最可能踩的一条路
        var factory = await NewDbAsync();

        var result = await NewService(factory).RestoreAsync(new StockLedgerRestoreRequest
        {
            Ledger = IncrementalLedger(),
            Confirm = false
        });

        Assert.False(result.Success);
        Assert.Contains("merge", result.Message);
    }

    [Fact]
    public async Task Restore_AllowsIncrementalAsMerge()
    {
        var factory = await NewDbAsync();

        var result = await NewService(factory).RestoreAsync(new StockLedgerRestoreRequest
        {
            Ledger = IncrementalLedger(),
            Mode = "merge",
            Confirm = false
        });

        // 合法组合：不该因为「是增量档」被拒（数据为空时也不会写坏）
        Assert.DoesNotContain("增量备份", result.Message);
    }
}
