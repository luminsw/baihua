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
/// 第八轮：分板块交易单位 + 导入差异预览（DryRun）。
/// </summary>
public class StockTradingUnitAndImportDiffTests
{
    private const string Header = "证券代码\t证券名称\t股票余额\t可用余额\t冻结数量\t成本价\t市价";

    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbWithAsync(Action<FamilyDbContext> seed)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            seed(db);
            await db.SaveChangesAsync();
        }
        return factory;
    }

    private static StockPortfolioService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    private static StockHolding Holding(string code, decimal shares, decimal cost, string account)
        => new()
        {
            Code = code, Name = code, Shares = shares, CostPrice = cost, Account = account,
            OpenDate = new DateTime(2024, 1, 5), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };

    // ---------- 交易单位 ----------

    [Theory]
    [InlineData("600036", 100, true)]    // 主板：整手
    [InlineData("600036", 200, true)]
    [InlineData("600036", 150, false)]   // 主板零股非法
    [InlineData("688981", 200, true)]    // 科创板：200 起
    [InlineData("688981", 201, true)]    // 1 股递增
    [InlineData("688981", 150, false)]   // 不足 200
    [InlineData("830799", 100, true)]    // 北交所：100 起
    [InlineData("830799", 101, true)]    // 1 股递增
    [InlineData("830799", 50, false)]    // 不足 100
    [InlineData("920819", 300, true)]    // 北交所 92 新代码段
    [InlineData("300750", 250, false)]   // 创业板仍按整手
    public void TradingUnit_ValidatesByBoard(string code, decimal shares, bool ok)
    {
        var error = StockTradingUnit.Validate(shares, code);
        Assert.Equal(ok, error is null);
    }

    [Fact]
    public void TradingUnit_DescriptionsMentionBoard()
    {
        Assert.Contains("科创板", StockTradingUnit.Rule("688981"));
        Assert.Contains("北交所", StockTradingUnit.Rule("830799"));
        Assert.Contains("主板", StockTradingUnit.Rule("600036"));
        Assert.Equal(200m, StockTradingUnit.MinShares("688981"));
        Assert.Equal(1m, StockTradingUnit.Step("688981"));
        Assert.Equal(100m, StockTradingUnit.Step("600036"));
    }

    [Fact]
    public async Task AddAsync_StarMarket_Accepts201Shares_ButRejects99()
    {
        var factory = await NewDbWithAsync(_ => { });
        var svc = NewService(factory);

        var ok = await svc.AddAsync(new StockHoldingRequest { Code = "688981", Name = "中芯国际", Shares = 201m, CostPrice = 50m });
        Assert.True(ok.Success);

        var bad = await svc.AddAsync(new StockHoldingRequest { Code = "688981", Name = "中芯国际", Shares = 99m, CostPrice = 50m });
        Assert.False(bad.Success);
        Assert.Contains("200", bad.Message);
    }

    [Fact]
    public async Task AddAsync_BeijingStock_AcceptsOddShares()
    {
        var factory = await NewDbWithAsync(_ => { });
        var svc = NewService(factory);

        var ok = await svc.AddAsync(new StockHoldingRequest { Code = "830799", Name = "艾融软件", Shares = 137m, CostPrice = 20m });
        Assert.True(ok.Success);

        var bad = await svc.AddAsync(new StockHoldingRequest { Code = "830799", Name = "艾融软件", Shares = 99m, CostPrice = 20m });
        Assert.False(bad.Success);
        Assert.Contains("北交所", bad.Message);
    }

    [Fact]
    public async Task UpdateAsync_AllowsSnapshotCorrectionOfZeroLot()
    {
        // 送股后主板持仓可能变成 1037 股，修改应能以「快照修正」写入任意整数股
        var factory = await NewDbWithAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 40m, "招行")));
        var svc = NewService(factory);

        var result = await svc.UpdateAsync(1, new StockHoldingRequest { Shares = 1037m, CostPrice = 40m, Account = "招行" });

        Assert.True(result.Success);
        using var verify = factory.CreateDbContext();
        Assert.Equal(1037m, (await verify.StockHoldings.SingleAsync()).Shares);
    }

    // ---------- 导入差异预览 ----------

    [Fact]
    public async Task Import_DryRun_ReportsDiffWithoutWriting()
    {
        var factory = await NewDbWithAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 40m, "招行"));   // 会更新（2000/45）
            db.StockHoldings.Add(Holding("000858", 500m, 30m, "招行"));    // 不变
            db.StockHoldings.Add(Holding("601318", 800m, 50m, "招行"));    // 本次未出现 → 覆盖导入会删除
        });
        var svc = NewService(factory);

        var text = Header
            + "\n600036\t招商银行\t2000\t2000\t0\t45.00\t46.00"
            + "\n000858\t五粮液\t500\t500\t0\t30.00\t31.00"
            + "\n601899\t紫金矿业\t300\t300\t0\t12.00\t13.00";       // 新增
        var preview = await svc.ImportAsync(new StockImportRequest { Text = text, Replace = true, Account = "招行", DryRun = true });

        Assert.True(preview.Success);
        Assert.True(preview.DryRun);
        Assert.Equal(1, preview.Added);
        Assert.Equal(1, preview.Updated);
        Assert.Equal(1, preview.Removed);
        Assert.Equal(1, preview.Unchanged);
        Assert.Equal(0, preview.Imported);
        Assert.Contains("未写库", preview.Message);

        // 预览不能改库：仍是原来三条
        using var verify = factory.CreateDbContext();
        var rows = await verify.StockHoldings.OrderBy(h => h.Code).ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal(1000m, rows.Single(h => h.Code == "600036").Shares);
        Assert.DoesNotContain(rows, h => h.Code == "601899");
    }

    [Fact]
    public async Task Import_RealRun_ReportsSameDiffAndWrites()
    {
        var factory = await NewDbWithAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 40m, "招行")));
        var svc = NewService(factory);

        var text = Header
            + "\n600036\t招商银行\t2000\t2000\t0\t45.00\t46.00"
            + "\n601899\t紫金矿业\t300\t300\t0\t12.00\t13.00";
        var result = await svc.ImportAsync(new StockImportRequest { Text = text, Replace = true, Account = "招行" });

        Assert.True(result.Success);
        Assert.False(result.DryRun);
        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Removed);
        Assert.Equal(2, result.Imported);
        Assert.Contains("新增 1", result.Message);

        using var verify = factory.CreateDbContext();
        Assert.Equal(2, (await verify.StockHoldings.ToListAsync()).Count);
    }

    [Fact]
    public async Task Import_ParseErrors_CountedAsSkipped()
    {
        var factory = await NewDbWithAsync(_ => { });
        var svc = NewService(factory);

        var text = Header
            + "\n600036\t招商银行\t1000\t1000\t0\t45.00\t46.00"
            + "\nBADLINE\tnot enough columns";
        var result = await svc.ImportAsync(new StockImportRequest { Text = text, Account = "招行", DryRun = true });

        Assert.True(result.Success);
        Assert.Equal(result.Errors.Count, result.Skipped);
        Assert.True(result.Skipped > 0);
    }
}
