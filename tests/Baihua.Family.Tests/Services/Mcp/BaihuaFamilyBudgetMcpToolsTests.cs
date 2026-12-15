using System.Text.Json;
using Baihua.Contracts;
using Baihua.Core.Services;
using Baihua.Data;
using Baihua.Family.Tests.Learning;
using Baihua.Family.Tests.TestDoubles;
using Baihua.Modules.Family.Services;
using Baihua.Modules.Family.Services.Mcp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services.Mcp;

/// <summary>
/// BaihuaFamilyTools 家庭记账 MCP 工具测试：
/// 记一笔 → 流水查询（年月筛选 / limit 夹取）→ 汇总统计，以及参数校验失败返回 ok=false。
/// 使用临时 BAIHUA_HOME 隔离，不触碰真实记账数据。
/// </summary>
[Collection(ProcessEnvCollection.Name)]
public class BaihuaFamilyBudgetMcpToolsTests : IDisposable
{
    private readonly string _tempHome;
    private readonly string? _oldHome;
    private readonly SqliteConnection _familyConn;
    private readonly FakeDbFactory<FamilyDbContext> _familyFactory;

    public BaihuaFamilyBudgetMcpToolsTests()
    {
        _oldHome = Environment.GetEnvironmentVariable("BAIHUA_HOME");
        _tempHome = Path.Combine(Path.GetTempPath(), "McpBudgetHome_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempHome);
        Environment.SetEnvironmentVariable("BAIHUA_HOME", _tempHome);
        BaihuaPaths.Reset();

        _familyConn = new SqliteConnection("DataSource=:memory:");
        _familyConn.Open();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(_familyConn).Options;
        using (var ctx = new FamilyDbContext(options)) ctx.Database.EnsureCreated();
        _familyFactory = new FakeDbFactory<FamilyDbContext>(() => new FamilyDbContext(options));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BAIHUA_HOME", _oldHome);
        BaihuaPaths.Reset();
        _familyConn.Dispose();
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    private BaihuaFamilyTools CreateTools() => new(
        new FamilyBudgetService(NullLogger<FamilyBudgetService>.Instance),
        new TaskManager(_familyFactory));

    private static JsonElement ParseJson(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Add_List_Summary_RoundTrip()
    {
        var tools = CreateTools();

        var addExpense = ParseJson(await tools.BudgetAddTransaction(
            "expense", 35.5m, "餐饮", "2026-12-15", "午饭"));
        Assert.True(addExpense.GetProperty("ok").GetBoolean());
        Assert.Equal("expense", addExpense.GetProperty("transaction").GetProperty("type").GetString());
        Assert.Equal(35.5m, addExpense.GetProperty("transaction").GetProperty("amount").GetDecimal());
        Assert.StartsWith("2026-12-15", addExpense.GetProperty("transaction").GetProperty("date").GetString());

        var addIncome = ParseJson(await tools.BudgetAddTransaction(
            "INCOME", 1000m, "工资", "2026-12-01T00:00:00+08:00"));
        Assert.True(addIncome.GetProperty("ok").GetBoolean());
        Assert.Equal("income", addIncome.GetProperty("transaction").GetProperty("type").GetString());

        var addNov = ParseJson(await tools.BudgetAddTransaction(
            "expense", 20m, "交通", "2026-11-20T00:00:00"));
        Assert.True(addNov.GetProperty("ok").GetBoolean());

        // 全量：日期倒序
        var all = ParseJson(await tools.BudgetListTransactions());
        Assert.True(all.GetProperty("ok").GetBoolean());
        Assert.Equal(3, all.GetProperty("total").GetInt32());
        Assert.Equal("餐饮", all.GetProperty("transactions")[0].GetProperty("category").GetString());

        // 按年月筛选
        var dec = ParseJson(await tools.BudgetListTransactions(year: 2026, month: 12));
        Assert.Equal(2, dec.GetProperty("total").GetInt32());

        // 只传年份筛全年
        var year = ParseJson(await tools.BudgetListTransactions(year: 2026));
        Assert.Equal(3, year.GetProperty("total").GetInt32());

        // limit 夹取与截断标记
        var limited = ParseJson(await tools.BudgetListTransactions(limit: 1));
        Assert.Equal(3, limited.GetProperty("total").GetInt32());
        Assert.Equal(1, limited.GetProperty("returned").GetInt32());
        Assert.True(limited.GetProperty("truncated").GetBoolean());

        // 月度汇总
        var summary = ParseJson(await tools.BudgetSummary(year: 2026, month: 12));
        Assert.Equal(2026, summary.GetProperty("year").GetInt32());
        Assert.Equal(12, summary.GetProperty("month").GetInt32());
        Assert.Equal(1000m, summary.GetProperty("monthIncome").GetDecimal());
        Assert.Equal(35.5m, summary.GetProperty("monthExpense").GetDecimal());
        Assert.Equal(964.5m, summary.GetProperty("monthBalance").GetDecimal());
        Assert.Equal(1000m, summary.GetProperty("totalIncome").GetDecimal());
        Assert.Equal(55.5m, summary.GetProperty("totalExpense").GetDecimal());
        var stats = summary.GetProperty("categoryStats");
        Assert.Equal(1, stats.GetArrayLength());
        Assert.Equal("餐饮", stats[0].GetProperty("category").GetString());

        // 持久化落盘：新服务实例（清空内存缓存）仍能读到 3 条
        var reloadedTools = CreateTools();
        var reloaded = ParseJson(await reloadedTools.BudgetListTransactions());
        Assert.Equal(3, reloaded.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Add_Validation_ReturnsOkFalse_AndWritesNothing()
    {
        var tools = CreateTools();

        var badType = ParseJson(await tools.BudgetAddTransaction("transfer", 10m, "餐饮"));
        Assert.False(badType.GetProperty("ok").GetBoolean());
        Assert.Contains("income", badType.GetProperty("error").GetString());

        var zeroAmount = ParseJson(await tools.BudgetAddTransaction("expense", 0m, "餐饮"));
        Assert.False(zeroAmount.GetProperty("ok").GetBoolean());

        var negativeAmount = ParseJson(await tools.BudgetAddTransaction("expense", -5m, "餐饮"));
        Assert.False(negativeAmount.GetProperty("ok").GetBoolean());

        var emptyCategory = ParseJson(await tools.BudgetAddTransaction("expense", 10m, "  "));
        Assert.False(emptyCategory.GetProperty("ok").GetBoolean());

        var badDate = ParseJson(await tools.BudgetAddTransaction("expense", 10m, "餐饮", date: "not-a-date"));
        Assert.False(badDate.GetProperty("ok").GetBoolean());
        Assert.Contains("date", badDate.GetProperty("error").GetString());

        var tooOld = ParseJson(await tools.BudgetAddTransaction("expense", 10m, "餐饮", date: "1999-12-31"));
        Assert.False(tooOld.GetProperty("ok").GetBoolean());
        Assert.Contains("2000-2100", tooOld.GetProperty("error").GetString());

        var tooNew = ParseJson(await tools.BudgetAddTransaction("expense", 10m, "餐饮", date: "2101-01-01"));
        Assert.False(tooNew.GetProperty("ok").GetBoolean());
        Assert.Contains("2000-2100", tooNew.GetProperty("error").GetString());

        var yearOne = ParseJson(await tools.BudgetAddTransaction("expense", 10m, "餐饮", date: "0001-01-01"));
        Assert.False(yearOne.GetProperty("ok").GetBoolean());

        var yearMax = ParseJson(await tools.BudgetAddTransaction("expense", 10m, "餐饮", date: "9999-12-31"));
        Assert.False(yearMax.GetProperty("ok").GetBoolean());

        var list = ParseJson(await tools.BudgetListTransactions());
        Assert.Equal(0, list.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task List_MonthOnlyDefaultsToCurrentYear_AndRejectsInvalidPeriod()
    {
        var tools = CreateTools();
        var currentYear = DateTime.Today.Year;
        await tools.BudgetAddTransaction("expense", 10m, "餐饮", $"{currentYear}-03-05");
        await tools.BudgetAddTransaction("expense", 20m, "餐饮", $"{currentYear - 1}-03-06");
        await tools.BudgetAddTransaction("expense", 30m, "餐饮", $"{currentYear}-04-07");

        var marchOnly = ParseJson(await tools.BudgetListTransactions(month: 3));
        Assert.True(marchOnly.GetProperty("ok").GetBoolean());
        Assert.Equal(1, marchOnly.GetProperty("total").GetInt32());
        Assert.Equal(10m, marchOnly.GetProperty("transactions")[0].GetProperty("amount").GetDecimal());

        var fullYear = ParseJson(await tools.BudgetListTransactions(year: currentYear));
        Assert.Equal(2, fullYear.GetProperty("total").GetInt32());

        var badMonth = ParseJson(await tools.BudgetListTransactions(month: 13));
        Assert.False(badMonth.GetProperty("ok").GetBoolean());
        Assert.Contains("月份", badMonth.GetProperty("error").GetString());

        var badYear = ParseJson(await tools.BudgetListTransactions(year: 1999));
        Assert.False(badYear.GetProperty("ok").GetBoolean());
        Assert.Contains("年份", badYear.GetProperty("error").GetString());

        var badSummaryMonth = ParseJson(await tools.BudgetSummary(month: 13));
        Assert.False(badSummaryMonth.GetProperty("ok").GetBoolean());
        Assert.Contains("月份", badSummaryMonth.GetProperty("error").GetString());

        var badSummaryYear = ParseJson(await tools.BudgetSummary(year: 2101));
        Assert.False(badSummaryYear.GetProperty("ok").GetBoolean());
        Assert.Contains("年份", badSummaryYear.GetProperty("error").GetString());
    }
}
