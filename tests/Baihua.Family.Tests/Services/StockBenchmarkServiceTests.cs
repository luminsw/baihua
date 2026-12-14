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
/// 基准指数日收盘采集。
///
/// 重点钉住两件容易悄悄错掉的事：
/// 1. **指数代码的市场归属**。现有行情链路按首位数字猜市场，会把 000300（沪深300）
///    判成深市，静默取到空数据——错的是数据本身，不报错，最难发现。
/// 2. **非交易日不落库**。周末取到的是上一交易日点位，落到当天日期上会把基准曲线拉平，
///    后续算相对收益时出现一段假的「零波动」。
///
/// 网络路径不在这里测（会打真实接口）；这里只覆盖纯逻辑与读写口径。
/// </summary>
public class StockBenchmarkServiceTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        return factory;
    }

    private static StockBenchmarkService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, NullLogger<StockBenchmarkService>.Instance);

    [Theory]
    [InlineData("000300.SH", "1.000300")] // 沪深300：沪市指数，必须是 1. 前缀
    [InlineData("399006.SZ", "0.399006")] // 创业板指：深市指数
    [InlineData("000905.SH", "1.000905")] // 中证500
    [InlineData("000001.SH", "1.000001")] // 上证指数
    [InlineData("399001.SZ", "0.399001")] // 深证成指
    public void 指数代码带后缀时按交易所定市场(string code, string expected)
        => Assert.Equal(expected, StockBenchmarkService.ToIndexSecId(code));

    [Theory]
    [InlineData("000300", "0.000300")] // 无后辍按首位兜底（与旧行情链路一致），所以调用方必须带后缀
    [InlineData("399006", "0.399006")]
    public void 无后缀时按首位兜底(string code, string expected)
        => Assert.Equal(expected, StockBenchmarkService.ToIndexSecId(code));

    [Theory]
    [InlineData("000300.SH", "sh000300")] // 腾讯源主用：沪市指数
    [InlineData("399006.SZ", "sz399006")] // 深市指数
    [InlineData("000001.SH", "sh000001")] // 上证指数
    [InlineData("399001.SZ", "sz399001")] // 深证成指
    public void 指数代码转腾讯代码(string code, string expected)
        => Assert.Equal(expected, StockBenchmarkService.ToTencentCode(code));

    [Fact]
    public async Task 周末不落库并给出原因()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        // 2026-12-12 是周六
        var result = await svc.CaptureAsync(new DateTime(2026, 12, 12));

        Assert.Equal(0, result.Captured);
        Assert.Contains(result.Notes, n => n.Contains("周末"));

        using var db = factory.CreateDbContext();
        Assert.Empty(db.StockBenchmarkDailies);
    }

    [Fact]
    public async Task 未来日期不落库()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var result = await svc.CaptureAsync(DateTime.Today.AddDays(3));

        Assert.Equal(0, result.Captured);
        Assert.Contains(result.Notes, n => n.Contains("未来"));
    }

    [Fact]
    public async Task 读取区间基准曲线按代码分组()
    {
        var factory = await NewDbAsync();
        var day1 = new DateTime(2026, 12, 10);
        var day2 = new DateTime(2026, 12, 11);

        using (var db = factory.CreateDbContext())
        {
            db.StockBenchmarkDailies.AddRange(
                new StockBenchmarkDaily { TradeDate = day1, Code = "000300.SH", Name = "沪深300", Close = 3989.75m, CreatedAt = DateTime.UtcNow },
                new StockBenchmarkDaily { TradeDate = day2, Code = "000300.SH", Name = "沪深300", Close = 4016.95m, CreatedAt = DateTime.UtcNow },
                new StockBenchmarkDaily { TradeDate = day1, Code = "399006.SZ", Name = "创业板指", Close = 2316.96m, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var series = await NewService(factory).GetSeriesAsync(day1, day2);

        Assert.Equal(2, series.Count);
        Assert.Equal(2, series["000300.SH"].Count);
        Assert.Single(series["399006.SZ"]);
        // 按日期升序，便于直接画曲线 / 对齐组合净值
        Assert.Equal(day1, series["000300.SH"][0].Date);
        Assert.Equal(4016.95m, series["000300.SH"][1].Close);
    }

    [Fact]
    public async Task 同一天同一指数只能有一行()
    {
        var factory = await NewDbAsync();
        var day = new DateTime(2026, 12, 11);

        using var db = factory.CreateDbContext();
        db.StockBenchmarkDailies.Add(new StockBenchmarkDaily
            { TradeDate = day, Code = "000300.SH", Name = "沪深300", Close = 3989.75m, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        db.StockBenchmarkDailies.Add(new StockBenchmarkDaily
            { TradeDate = day, Code = "000300.SH", Name = "沪深300", Close = 4016.95m, CreatedAt = DateTime.UtcNow });

        // 唯一索引兜底：重复插入必须失败，否则净值和相对收益会被算重
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
