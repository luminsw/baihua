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
/// 持仓计划（计划持到 / 目标价 / 退出条件）。
///
/// 这组用例盯的是「计划归谁写、什么时候不许动」，而不是行情：
/// 1) 表单保存带 UpdatePlan=true 才写；粘贴/成交导入不带，不能把用户写的计划顺手清掉；
/// 2) 三项全空 = 取消计划；账户迁移要把计划一起搬走；删持仓要把计划一并删掉；
/// 3) 到期只把 hold 提升成 review（提醒复核），不会自己变成 reduce/sell；
/// 4) 计划摊平在导出 JSON 的持仓行里，replace 恢复一起换、老备份（没这三项）恢复出来就是没计划。
/// </summary>
public class StockHoldingPlanTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync(Action<FamilyDbContext>? seed = null)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        seed?.Invoke(db);
        await db.SaveChangesAsync();
        return factory;
    }

    private static StockPortfolioService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    private static StockHoldingRequest Req(
        decimal shares = 100m, decimal cost = 10m, string account = "招行",
        bool updatePlan = false, DateTime? holdUntil = null, decimal? target = null, string? exitNote = null)
        => new()
        {
            Code = "600036", Shares = shares, CostPrice = cost, Account = account,
            OpenDate = DateTime.Today,
            UpdatePlan = updatePlan,
            PlanHoldUntil = holdUntil,
            PlanTargetPrice = target,
            PlanExitNote = exitNote
        };

    [Fact]
    public async Task Add_WithPlan_WritesPlanRow()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var r = await svc.AddAsync(Req(updatePlan: true,
            holdUntil: new DateTime(2027, 6, 30), target: 45.5m, exitNote: "季报毛利率跌破 30% 就走"));
        Assert.True(r.Success);

        using var db = factory.CreateDbContext();
        var plan = await db.StockHoldingPlans.SingleAsync();
        Assert.Equal("600036", plan.Code);
        Assert.Equal("招行", plan.Account);
        Assert.Equal(new DateTime(2027, 6, 30), plan.HoldUntil);
        Assert.Equal(45.5m, plan.TargetPrice);
        Assert.Equal("季报毛利率跌破 30% 就走", plan.ExitNote);
    }

    [Fact]
    public async Task Add_WithoutUpdatePlan_LeavesNoPlanRow()
    {
        // 粘贴导入、成交导入走的是同一条 Add 路径但不带 UpdatePlan：
        // 「录一笔成交」不该顺手造一条计划出来
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        await svc.AddAsync(Req(updatePlan: false, holdUntil: new DateTime(2027, 6, 30)));

        using var db = factory.CreateDbContext();
        Assert.Equal(0, db.StockHoldingPlans.Count());
    }

    [Fact]
    public async Task Update_WithoutUpdatePlan_KeepsExistingPlan()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.AddAsync(Req(updatePlan: true, holdUntil: new DateTime(2027, 6, 30), target: 45m));

        using (var db = factory.CreateDbContext())
        {
            var id = db.StockHoldings.Single().Id;
            // 不带 UpdatePlan 的更新（导入/对账修正）只改股数，计划必须原样留着
            var r = await svc.UpdateAsync(id, Req(shares: 300m, updatePlan: false));
            Assert.True(r.Success);
        }

        using (var db = factory.CreateDbContext())
        {
            Assert.Equal(300m, db.StockHoldings.Single().Shares);
            var plan = db.StockHoldingPlans.Single();
            Assert.Equal(new DateTime(2027, 6, 30), plan.HoldUntil);
            Assert.Equal(45m, plan.TargetPrice);
        }
    }

    [Fact]
    public async Task Update_WithUpdatePlanAndAllEmpty_ClearsPlan()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.AddAsync(Req(updatePlan: true, holdUntil: new DateTime(2027, 6, 30), exitNote: "涨到 45 分批"));

        int id;
        using (var db = factory.CreateDbContext()) id = db.StockHoldings.Single().Id;

        var r = await svc.UpdateAsync(id, Req(updatePlan: true));
        Assert.True(r.Success);

        using (var db = factory.CreateDbContext())
            Assert.Equal(0, db.StockHoldingPlans.Count());   // 三项全空 = 撤掉计划，不留空行
    }

    [Fact]
    public async Task Update_AccountChanged_MovesPlanToNewAccount()
    {
        // 换个券商就把退出条件丢了，等于计划白写
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.AddAsync(Req(updatePlan: true, exitNote: "逻辑破坏就走"));

        int id;
        using (var db = factory.CreateDbContext()) id = db.StockHoldings.Single().Id;

        var r = await svc.UpdateAsync(id, Req(account: "华泰", updatePlan: false));
        Assert.True(r.Success);

        using (var db = factory.CreateDbContext())
        {
            var plan = db.StockHoldingPlans.Single();
            Assert.Equal("华泰", plan.Account);
            Assert.Equal("逻辑破坏就走", plan.ExitNote);
        }
    }

    [Fact]
    public async Task Delete_RemovesPlanToo()
    {
        // 留着计划会在同代码再买入时显示上一轮的「计划持到 2026-06」，比没有计划更误导
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.AddAsync(Req(updatePlan: true, holdUntil: new DateTime(2027, 6, 30)));

        int id;
        using (var db = factory.CreateDbContext()) id = db.StockHoldings.Single().Id;

        var r = await svc.DeleteAsync(id);
        Assert.True(r.Success);

        using (var db = factory.CreateDbContext())
        {
            Assert.Equal(0, db.StockHoldings.Count());
            Assert.Equal(0, db.StockHoldingPlans.Count());
        }
    }

    [Fact]
    public async Task Portfolio_PlanDue_PromotesHoldToReview_AndKeepsExitConditions()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 100m, CostPrice = 10m, Account = "招行",
                OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockHoldingPlans.Add(new StockHoldingPlan
            {
                Code = "600036", Account = "招行",
                HoldUntil = DateTime.Today.AddDays(-1),   // 昨天到期
                TargetPrice = 99m,
                ExitNote = "季报转弱就走",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
        });
        var svc = NewService(factory);

        var portfolio = await svc.GetPortfolioAsync();

        var row = Assert.Single(portfolio.Holdings);
        Assert.True(row.PlanDue);
        Assert.Equal("季报转弱就走", row.PlanExitNote);
        Assert.Equal(99m, row.PlanTargetPrice);
        // 到期不是卖出信号：只把 hold 提到 review
        Assert.Equal("review", row.Action);
        Assert.Contains(row.Alerts, a => a.Contains("计划持有期已到") && a.Contains("复核"));
        Assert.Contains(portfolio.Warnings, w => w.Contains("1 只标的到了计划持有期"));
    }

    [Fact]
    public async Task Portfolio_FuturePlan_IsSilent()
    {
        // 没到期就别在页面上吵：不该出现 PlanDue，也不该把 hold 改成 review
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 100m, CostPrice = 10m, Account = "招行",
                OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockHoldingPlans.Add(new StockHoldingPlan
            {
                Code = "600036", Account = "招行", HoldUntil = DateTime.Today.AddDays(30),
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
        });

        var row = Assert.Single((await NewService(factory).GetPortfolioAsync()).Holdings);

        Assert.False(row.PlanDue);
        Assert.NotEqual("review", row.Action);
        Assert.Equal(DateTime.Today.AddDays(30), row.PlanHoldUntil);
        Assert.DoesNotContain(row.Alerts, a => a.Contains("计划持有期已到"));
    }

    [Fact]
    public async Task Export_FlattensPlanIntoHoldingRow()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.AddAsync(Req(updatePlan: true,
            holdUntil: new DateTime(2027, 6, 30), target: 45.5m, exitNote: "涨到 45 分批"));
        // 同代码不同账户、没有计划：导出的那一行三项必须为空，不能互相串
        await svc.AddAsync(new StockHoldingRequest
        {
            Code = "600036", Shares = 200m, CostPrice = 11m, Account = "华泰", OpenDate = DateTime.Today
        });

        var e = await svc.GetExportAsync();

        Assert.Equal(2, e.Holdings.Count);
        var withPlan = e.Holdings.Single(h => h.Account == "招行");
        Assert.Equal(new DateTime(2027, 6, 30), withPlan.PlanHoldUntil);
        Assert.Equal(45.5m, withPlan.PlanTargetPrice);
        Assert.Equal("涨到 45 分批", withPlan.PlanExitNote);
        var noPlan = e.Holdings.Single(h => h.Account == "华泰");
        Assert.Null(noPlan.PlanHoldUntil);
        Assert.Null(noPlan.PlanTargetPrice);
        Assert.Null(noPlan.PlanExitNote);
    }

    [Fact]
    public async Task Restore_Replace_WritesPlansFromBackup()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.AddAsync(Req(updatePlan: true, holdUntil: new DateTime(2027, 6, 30), exitNote: "原计划"));
        var exported = await svc.GetExportAsync();

        // 清空后再灌回去：计划要跟着持仓一起回来
        var restored = await svc.RestoreAsync(new StockLedgerRestoreRequest { Confirm = true, Ledger = exported });
        Assert.True(restored.Applied);

        using var db = factory.CreateDbContext();
        var plan = db.StockHoldingPlans.Single();
        Assert.Equal(new DateTime(2027, 6, 30), plan.HoldUntil);
        Assert.Equal("原计划", plan.ExitNote);
    }

    [Fact]
    public async Task Restore_Replace_OldBackupWithoutPlanFields_ClearsStalePlans()
    {
        // 老备份没有计划字段：替换语义下持仓换成了备份里的，旧计划必须一起消失，
        // 否则界面上会出现「A 股票显示 B 时期的计划」
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.AddAsync(Req(updatePlan: true, holdUntil: new DateTime(2027, 6, 30)));

        var oldStyle = new StockLedgerExportDto
        {
            Holdings = new()
            {
                new StockHoldingExportRow
                {
                    Code = "600036", Name = "招商银行", Shares = 100m, CostPrice = 10m, Account = "招行",
                    OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
                }
            }
        };

        var r = await svc.RestoreAsync(new StockLedgerRestoreRequest { Confirm = true, Ledger = oldStyle });
        Assert.True(r.Applied);

        using var db = factory.CreateDbContext();
        Assert.Equal(1, db.StockHoldings.Count());
        Assert.Equal(0, db.StockHoldingPlans.Count());
    }

    [Fact]
    public async Task Restore_Merge_KeepsDbPlanWhenHoldingSkipped()
    {
        // merge + keep：持仓「库里优先」，计划同理——库里的计划不动，备份里的计划不覆盖
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.AddAsync(Req(updatePlan: true, holdUntil: new DateTime(2027, 6, 30), exitNote: "库里的"));

        var incoming = new StockLedgerExportDto
        {
            Holdings = new()
            {
                new StockHoldingExportRow
                {
                    Code = "600036", Name = "招商银行", Shares = 100m, CostPrice = 10m, Account = "招行",
                    OpenDate = DateTime.Today,
                    PlanExitNote = "备份里的",
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
                }
            }
        };

        var r = await svc.RestoreAsync(new StockLedgerRestoreRequest { Confirm = true, Mode = "merge", Ledger = incoming });
        Assert.True(r.Applied);
        Assert.Equal(1, r.Skipped["holdings"]);

        using var db = factory.CreateDbContext();
        Assert.Equal("库里的", db.StockHoldingPlans.Single().ExitNote);
    }
}
