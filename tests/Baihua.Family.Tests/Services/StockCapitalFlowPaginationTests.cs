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
/// 出入金分页与采样截断。
///
/// 旧实现是「倒序 Take(200)」：第 201 条起的本金记录会静默消失，而本金又决定真实收益，
/// 所以这里用 250 条专门盯住这条边界。另外所有采样类端点以前都不回显截断，
/// 「恰好等于上限」还会误报，统一用 <see cref="StockSampling.Trim{T}"/> 后单测这个纯函数。
/// </summary>
public class StockCapitalFlowPaginationTests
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

    private static StockCapitalFlow Flow(int day, string type, decimal amount,
        string account = "招行", int hour = 10, string note = "")
        => new()
        {
            Account = account,
            Type = type,
            Amount = amount,
            FlowDate = Today.AddDays(-day).AddHours(hour),
            Note = note,
            CreatedAt = DateTime.UtcNow
        };

    // ---------- 旧 Take(200) 的回归边界 ----------

    [Fact]
    public async Task EmptyLedger_ReturnsZeroInsteadOfThrowing()
    {
        var factory = await NewDbAsync();
        var page = await NewService(factory).GetCapitalFlowsPageAsync(new StockCapitalFlowQuery());

        Assert.Empty(page.Items);
        Assert.Equal(0, page.Total);
        Assert.Equal(0, page.TotalPages);
        Assert.False(page.HasPrev);
        Assert.False(page.HasNext);
        Assert.Equal(0m, page.NetAmount);
    }

    [Fact]
    public async Task RowsBeyond200_AreNoLongerSilentlyDropped()
    {
        var factory = await NewDbAsync(db =>
        {
            for (var i = 0; i < 250; i++) db.StockCapitalFlows.Add(Flow(i % 240, "deposit", 100m));
        });

        // 旧实现 Take(200)：Total 会变成 200 或干脆查不到第 201 条以后的记录
        var page = await NewService(factory).GetCapitalFlowsPageAsync(
            new StockCapitalFlowQuery { Page = 3, PageSize = 100 });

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
            for (var i = 0; i < 30; i++) db.StockCapitalFlows.Add(Flow(i, "deposit", 100m));
        });

        var page = await NewService(factory).GetCapitalFlowsPageAsync(
            new StockCapitalFlowQuery { Page = 99, PageSize = 10 });

        Assert.Empty(page.Items);
        Assert.Equal(30, page.Total);
        Assert.Equal(3, page.TotalPages);
        Assert.False(page.HasNext);
    }

    // ---------- 入参归一化（与流水共用 StockPaging） ----------

    [Fact]
    public async Task PageZero_ClampsToOne_AndSaysSo()
    {
        var factory = await NewDbAsync(db => db.StockCapitalFlows.Add(Flow(0, "deposit", 100m)));

        var page = await NewService(factory).GetCapitalFlowsPageAsync(new StockCapitalFlowQuery { Page = 0 });

        Assert.Equal(1, page.Page);
        Assert.Single(page.Items);
        Assert.Contains("页码", page.Hint);
    }

    [Fact]
    public async Task PageSizeAboveMax_IsClamped_AndSaysSo()
    {
        var factory = await NewDbAsync(db => db.StockCapitalFlows.Add(Flow(0, "deposit", 100m)));

        var page = await NewService(factory).GetCapitalFlowsPageAsync(
            new StockCapitalFlowQuery { PageSize = 9999 });

        Assert.Equal(StockPaging.MaxPageSize, page.PageSize);
        Assert.Contains("每页最多", page.Hint);
    }

    [Fact]
    public async Task PageSizeZero_FallsBackToDefault()
    {
        var factory = await NewDbAsync(db => db.StockCapitalFlows.Add(Flow(0, "deposit", 100m)));

        var page = await NewService(factory).GetCapitalFlowsPageAsync(
            new StockCapitalFlowQuery { PageSize = 0 });

        Assert.Equal(StockPaging.DefaultPageSize, page.PageSize);
        Assert.Contains("默认", page.Hint);
    }

    [Fact]
    public async Task ReversedDateRange_IsSwapped_AndSaysSo()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockCapitalFlows.Add(Flow(5, "deposit", 100m));
            db.StockCapitalFlows.Add(Flow(0, "deposit", 200m));
        });

        var page = await NewService(factory).GetCapitalFlowsPageAsync(new StockCapitalFlowQuery
        {
            From = Today,
            To = Today.AddDays(-10)
        });

        Assert.Equal(2, page.Total);
        Assert.Contains("对调", page.Hint);
    }

    [Fact]
    public async Task CleanQuery_HasNoHint()
    {
        var factory = await NewDbAsync(db => db.StockCapitalFlows.Add(Flow(0, "deposit", 100m)));

        var page = await NewService(factory).GetCapitalFlowsPageAsync(new StockCapitalFlowQuery());

        Assert.Null(page.Hint);
    }

    [Fact]
    public void PagingRules_AreSharedWithTrades()
    {
        var from = Today;
        var to = Today.AddDays(-10);
        var trade = new StockTradeQuery { Page = 0, PageSize = 9999, From = from, To = to };
        var capital = new StockCapitalFlowQuery { Page = 0, PageSize = 9999, From = from, To = to };

        var (tq, tHint) = trade.Normalize();
        var (cq, cHint) = capital.Normalize();

        Assert.Equal(tHint, cHint);
        Assert.Equal(tq.Page, cq.Page);
        Assert.Equal(tq.PageSize, cq.PageSize);
        Assert.Equal(tq.From, cq.From);
        Assert.Equal(tq.To, cq.To);
    }

    // ---------- 过滤与闭区间 ----------

    [Fact]
    public async Task ToDate_IsInclusiveForIntradayRecords()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockCapitalFlows.Add(Flow(0, "deposit", 100m, hour: 9));   // 今天 09:00
            db.StockCapitalFlows.Add(Flow(-1, "deposit", 200m, hour: 9));  // 明天 09:00
        });

        var page = await NewService(factory).GetCapitalFlowsPageAsync(
            new StockCapitalFlowQuery { To = Today });

        // 若写成 <= to（当天零点），今天 09:00 那笔会被漏掉
        Assert.Equal(1, page.Total);
        Assert.Equal(100m, page.Items[0].Amount);
    }

    [Fact]
    public async Task AccountAndTypeFilters_Apply()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockCapitalFlows.Add(Flow(0, "deposit", 100m, account: "招行"));
            db.StockCapitalFlows.Add(Flow(0, "withdraw", 50m, account: "招行"));
            db.StockCapitalFlows.Add(Flow(0, "deposit", 300m, account: "华泰"));
        });

        var page = await NewService(factory).GetCapitalFlowsPageAsync(new StockCapitalFlowQuery
        {
            Account = "招行",
            Type = "DEPOSIT"
        });

        Assert.Equal(1, page.Total);
        Assert.Equal(100m, page.Items[0].Amount);
        Assert.Equal(100m, page.DepositAmount);
    }

    [Fact]
    public async Task Items_AreOrderedByDateThenIdDescending()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockCapitalFlows.Add(Flow(3, "deposit", 10m));
            db.StockCapitalFlows.Add(Flow(1, "deposit", 20m));
            db.StockCapitalFlows.Add(Flow(1, "deposit", 30m)); // 同日，Id 更大应排前面
        });

        var page = await NewService(factory).GetCapitalFlowsPageAsync(new StockCapitalFlowQuery());

        Assert.Equal(new[] { 30m, 20m, 10m }, page.Items.Select(i => i.Amount));
    }

    // ---------- 汇总口径 ----------

    [Fact]
    public async Task Transfers_DoNotCountTowardsNetCapital()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockCapitalFlows.Add(Flow(0, "deposit", 1000m));
            db.StockCapitalFlows.Add(Flow(0, "withdraw", 300m));
            db.StockCapitalFlows.Add(Flow(0, "transfer_in", 500m));
            db.StockCapitalFlows.Add(Flow(0, "transfer_out", 500m));
        });

        var page = await NewService(factory).GetCapitalFlowsPageAsync(new StockCapitalFlowQuery());

        Assert.Equal(4, page.Total);               // 转账仍是可见的流水
        Assert.Equal(1000m, page.DepositAmount);   // 但只是账户间搬钱，不改本金
        Assert.Equal(300m, page.WithdrawAmount);
        Assert.Equal(700m, page.NetAmount);
    }

    [Fact]
    public async Task Aggregates_UseFilteredTotal_NotCurrentPage()
    {
        var factory = await NewDbAsync(db =>
        {
            for (var i = 0; i < 30; i++) db.StockCapitalFlows.Add(Flow(i, "deposit", 100m));
            db.StockCapitalFlows.Add(Flow(0, "withdraw", 25m, account: "华泰"));
        });

        var svc = NewService(factory);
        var first = await svc.GetCapitalFlowsPageAsync(new StockCapitalFlowQuery { Page = 1, PageSize = 5 });
        var third = await svc.GetCapitalFlowsPageAsync(new StockCapitalFlowQuery { Page = 3, PageSize = 5 });

        // 翻页时汇总不能变，否则用户会以为账错了
        Assert.Equal(first.Total, third.Total);
        Assert.Equal(first.DepositAmount, third.DepositAmount);
        Assert.Equal(first.WithdrawAmount, third.WithdrawAmount);
        Assert.Equal(first.NetAmount, third.NetAmount);
        Assert.Equal(3000m, first.DepositAmount);
        Assert.Equal(25m, first.WithdrawAmount);
    }

    [Fact]
    public async Task Filter_AlsoNarrowsTheAggregate()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockCapitalFlows.Add(Flow(0, "deposit", 1000m, account: "招行"));
            db.StockCapitalFlows.Add(Flow(0, "deposit", 700m, account: "华泰"));
            db.StockCapitalFlows.Add(Flow(0, "withdraw", 200m, account: "华泰"));
        });

        var page = await NewService(factory).GetCapitalFlowsPageAsync(
            new StockCapitalFlowQuery { Account = "华泰" });

        Assert.Equal(2, page.Total);
        Assert.Equal(700m, page.DepositAmount);
        Assert.Equal(200m, page.WithdrawAmount);
        Assert.Equal(500m, page.NetAmount);
    }

    // ---------- 采样截断（纯函数，不触发行情加载） ----------

    [Fact]
    public void Sampling_ExactlyAtLimit_IsNotTruncated()
    {
        var rows = Enumerable.Range(0, 500).ToList();
        Assert.False(StockSampling.Trim(rows, 500));
        Assert.Equal(500, rows.Count);   // 旧逻辑用 >= 会误报截断
    }

    [Fact]
    public void Sampling_OneOverLimit_IsTruncatedAndTrimmed()
    {
        var rows = Enumerable.Range(0, 501).ToList();
        Assert.True(StockSampling.Trim(rows, 500));
        Assert.Equal(500, rows.Count);
        Assert.Equal(499, rows[^1]);
    }

    [Fact]
    public void Sampling_EmptyAndBelowLimit_AreNotTruncated()
    {
        Assert.False(StockSampling.Trim(new List<int>(), 500));
        var rows = Enumerable.Range(0, 7).ToList();
        Assert.False(StockSampling.Trim(rows, 500));
        Assert.Equal(7, rows.Count);
    }
}
