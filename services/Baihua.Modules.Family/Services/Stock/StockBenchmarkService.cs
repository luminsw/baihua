using System.Globalization;
using System.Text;
using System.Text.Json;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 基准指数日收盘采集：给「我有没有跑赢大盘」提供可复算的基准曲线。
///
/// 设计取舍：
/// 1. **只写 <see cref="StockBenchmarkDaily"/>，不碰任何已有表**。基准是市场级数据，
///    与按账户的日快照正交；独立表还让建表走 DatabaseInitializer 的「补缺失表」路径，
///    不必对已有账本库做 ALTER。
/// 2. **采集失败绝不影响快照**。基准是增强项，没取到就留空，
///    事后可补录——绝不能让「基准接口挂了」变成「今天没记快照」。
/// 3. 行情走**腾讯主源 + 东财兜底**，且指数代码自带市场映射：
///    现有行情链路的 <c>ToSecId</c> 按首位数字猜市场，会把 <c>000300</c> 判成深市（0.000300），
///    拿指数代码去套会静默取到空数据。两条链路的映射规则不同，不能复用。
/// </summary>
public class StockBenchmarkService
{
    /// <summary>默认跟踪的基准：沪深300（大盘）+ 创业板指（成长）。
    /// 与「A 股权益组合常用对照」一致，且覆盖用户持仓的两个主要风格。</summary>
    private static readonly (string Code, string Name)[] DefaultBenchmarks =
    [
        ("000300.SH", "沪深300"),
        ("399006.SZ", "创业板指")
    ];

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36" } }
    };

    private readonly IDbContextFactory<FamilyDbContext> _dbFactory;
    private readonly ILogger<StockBenchmarkService> _logger;

    public StockBenchmarkService(
        IDbContextFactory<FamilyDbContext> dbFactory,
        ILogger<StockBenchmarkService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    /// <summary>本次采集结果：成功写入的条数与失败原因（失败不影响调用方）</summary>
    public sealed record CaptureResult(int Captured, int Skipped, IReadOnlyList<string> Notes)
    {
        public static CaptureResult None(string why) => new(0, 0, [why]);
    }

    /// <summary>
    /// 采集指定日期的基准收盘（幂等：同一天重复调用会刷新收盘点位）。
    /// 周末直接跳过——非交易日取到的是上一交易日的点位，落到当天日期上会污染曲线。
    /// </summary>
    public async Task<CaptureResult> CaptureAsync(DateTime date, CancellationToken ct = default)
    {
        var day = date.Date;
        if (day == default) return CaptureResult.None("日期为空，跳过基准采集");
        if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return CaptureResult.None($"{day:yyyy-MM-dd} 是周末，跳过基准采集");
        if (day > DateTime.Today)
            return CaptureResult.None("不能采集未来日期的基准");

        var quotes = await FetchAsync(DefaultBenchmarks.Select(b => b.Code), ct);
        if (quotes.Count == 0)
            return CaptureResult.None("基准行情接口未返回数据（网络或接口变更），本次留空，可事后补录");

        var notes = new List<string>();
        var captured = 0;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.StockBenchmarkDailies
            .Where(b => b.TradeDate == day)
            .ToListAsync(ct);

        foreach (var (code, name) in DefaultBenchmarks)
        {
            if (!quotes.TryGetValue(code, out var close) || close <= 0m)
            {
                notes.Add($"{code} 未取到有效收盘点位");
                continue;
            }

            var row = existing.FirstOrDefault(b => string.Equals(b.Code, code, StringComparison.Ordinal));
            if (row == null)
            {
                db.StockBenchmarkDailies.Add(new StockBenchmarkDaily
                {
                    TradeDate = day,
                    Code = code,
                    Name = name,
                    Close = close,
                    CreatedAt = DateTime.UtcNow
                });
            }
            else
            {
                // 盘中重记会先写当时点位、收盘后重记覆盖为收盘价——与组合快照同一个语义
                row.Close = close;
                row.CreatedAt = DateTime.UtcNow;
            }

            captured++;
        }

        if (captured > 0)
        {
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("基准收盘已记录 {Date}：{Count} 条", day, captured);
        }

        return new CaptureResult(captured, DefaultBenchmarks.Length - captured, notes);
    }

    /// <summary>一条基准的日收盘序列（按日期升序）</summary>
    public sealed record BenchmarkSeries(
        string Code,
        string Name,
        IReadOnlyList<(DateTime Date, decimal Close)> Points);

    /// <summary>回填的时间跨度上限（天）：基准曲线用于对比，两三年足够，再长只是拖慢接口</summary>
    public const int MaxBackfillDays = 400;

    /// <summary>
    /// 回填历史基准收盘（只补空缺，**不覆盖已有行**）。
    ///
    /// 为什么不覆盖：已有行可能是当天盘中采集的实时值，用前复权历史去覆盖会引入
    /// 「复权口径」与「实时口径」混用；而缺口行本来就是空的，补进去只会变好。
    /// </summary>
    public async Task<CaptureResult> BackfillAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        var start = from.Date;
        var end = to.Date;
        if (start > end) (start, end) = (end, start);
        if (end > DateTime.Today) end = DateTime.Today;
        if ((end - start).TotalDays > MaxBackfillDays) start = end.AddDays(-MaxBackfillDays);
        if (start > end) return CaptureResult.None("回填区间无效");

        // 多取几天，避免区间首日因节假日落在窗口外
        var fetchDays = (int)(end - start).TotalDays + 10;
        var notes = new List<string>();
        var inserted = 0;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.StockBenchmarkDailies
            .Where(b => b.TradeDate >= start && b.TradeDate <= end)
            .ToListAsync(ct);
        var have = existing
            .Select(b => (b.Code, Date: b.TradeDate.Date))
            .ToHashSet();

        foreach (var (code, name) in DefaultBenchmarks)
        {
            var history = await FetchHistoryAsync(code, fetchDays, ct);
            if (history.Count == 0)
            {
                notes.Add($"{code} 历史 K 线未取到（三个源均失败），本次跳过");
                continue;
            }

            var inRange = history.Where(h => h.Date >= start && h.Date <= end).ToList();
            foreach (var (date, close) in inRange)
            {
                if (have.Contains((code, date))) continue;
                db.StockBenchmarkDailies.Add(new StockBenchmarkDaily
                {
                    TradeDate = date,
                    Code = code,
                    Name = name,
                    Close = close,
                    CreatedAt = DateTime.UtcNow
                });
                inserted++;
            }

            notes.Add($"{code} 区间内 {inRange.Count} 个交易日，补入 {inRange.Count(h => !have.Contains((code, h.Date)))} 条");
        }

        if (inserted > 0)
        {
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("基准回填完成 {From}~{To}：补入 {Count} 条", start, end, inserted);
        }

        return new CaptureResult(inserted, 0, notes);
    }

    /// <summary>
    /// 取指数历史日收盘：腾讯 → 腾讯 proxy → 东财，逐个尝试。
    /// 复用 <see cref="StockKlineSources"/> 的地址构造与解析——它对已带 sh/sz 前缀的代码原样放行，
    /// 所以 <c>sh000300</c> 能直接走个股那套解析，不必另写一份。
    /// </summary>
    private async Task<List<(DateTime Date, decimal Close)>> FetchHistoryAsync(
        string code, int days, CancellationToken ct)
    {
        var symbol = ToTencentCode(code);   // sh000300
        var secId = ToIndexSecId(code);     // 1.000300

        var sources = new (string Name, string Url, bool IsEastmoney)[]
        {
            ("腾讯", StockKlineSources.BuildTencentUrl(symbol, days), false),
            ("腾讯 proxy", StockKlineSources.BuildTencentProxyUrl(symbol, days), false),
            ("东财", StockKlineSources.BuildEastmoneyUrl(secId, days), true)
        };

        foreach (var (name, url, isEastmoney) in sources)
        {
            try
            {
                using var resp = await Http.GetAsync(url, ct);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(ct);
                var rows = isEastmoney
                    ? StockKlineSources.ParseEastmoney(json)
                    : StockKlineSources.ParseTencent(json, symbol);

                if (rows is not { Count: > 0 }) continue;

                var parsed = ParseCloses(rows);
                if (parsed.Count > 0) return parsed;

                _logger.LogInformation("基准历史 {Code} 在 {Source} 返回了 {Rows} 行但无有效收盘", code, name, rows.Count);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "取基准历史失败（{Source}，{Code}）", name, code);
            }
        }

        return new List<(DateTime, decimal)>();
    }

    /// <summary>
    /// 把 K 线行解析成 (日期, 收盘)。东财与腾讯的行都是 <c>日期,开盘,收盘,最高,最低,...</c>，
    /// 收盘固定在下标 2——两个源位置一致，所以不用区分来源。
    /// </summary>
    public static List<(DateTime Date, decimal Close)> ParseCloses(IEnumerable<string> rows)
    {
        var result = new List<(DateTime, decimal)>();
        foreach (var row in rows)
        {
            var parts = row.Split(',');
            if (parts.Length < 3) continue;
            if (!DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;
            if (!decimal.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var close))
                continue;
            if (close <= 0m) continue;
            result.Add((date.Date, close));
        }
        return result;
    }

    /// <summary>读取一段时间内的基准曲线，供「组合 vs 大盘」叠图</summary>
    public async Task<List<BenchmarkSeries>> GetSeriesAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        var start = from.Date;
        var end = to.Date;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.StockBenchmarkDailies.AsNoTracking()
            .Where(b => b.TradeDate >= start && b.TradeDate <= end)
            .OrderBy(b => b.TradeDate)
            .ToListAsync(ct);

        return rows
            .GroupBy(b => b.Code, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new BenchmarkSeries(
                g.Key,
                // 名称可能某天没写进来，取第一个非空的，兜底用代码
                g.Select(r => r.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? g.Key,
                g.OrderBy(r => r.TradeDate).Select(r => (r.TradeDate, r.Close)).ToList()))
            .ToList();
    }

    /// <summary>
    /// 指数代码 → 东财 secid。沪市后缀 .SH 用 1.，深市 .SZ 用 0.，后缀缺失时按首位猜（兜底）。
    /// 指数必须吃掉后缀，否则 000300 会被当成深市个股/基金。
    /// </summary>
    public static string ToIndexSecId(string code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        if (c.EndsWith(".SH", StringComparison.Ordinal)) return "1." + c[..^3];
        if (c.EndsWith(".SZ", StringComparison.Ordinal)) return "0." + c[..^3];
        return c.StartsWith('3') || c.StartsWith('0') ? "0." + c : "1." + c;
    }

    /// <summary>指数代码 → 腾讯代码（sh000300 / sz399006）。腾讯直接按市场前缀取，不需要猜 secid。</summary>
    public static string ToTencentCode(string code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        if (c.EndsWith(".SH", StringComparison.Ordinal)) return "sh" + c[..^3];
        if (c.EndsWith(".SZ", StringComparison.Ordinal)) return "sz" + c[..^3];
        return c.StartsWith('3') || c.StartsWith('0') ? "sz" + c : "sh" + c;
    }

    /// <summary>
    /// 批量取指数最新点位：腾讯主源、东财兜底。
    ///
    /// 为什么腾讯在前：这台机器上东财的 TLS 握手会失败（<c>StockAdvisorService</c> 里的
    /// 行情链路早已踩过并加了冷却），而基准采集是低频调用的增强项，没必要每次都先撞一次必然失败的源。
    /// 两个源都失败时返回空——留空好过写错数。
    /// </summary>
    private async Task<Dictionary<string, decimal>> FetchAsync(IEnumerable<string> codes, CancellationToken ct)
    {
        var list = codes.Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0) return new Dictionary<string, decimal>(StringComparer.Ordinal);

        var fromTencent = await FetchTencentAsync(list, ct);
        if (fromTencent.Count > 0) return fromTencent;

        _logger.LogInformation("基准行情腾讯源未取到，改用东财兜底");
        return await FetchEastmoneyAsync(list, ct);
    }

    /// <summary>
    /// 腾讯 qt.gtimg.cn：返回形如 <c>v_sh000300="1~沪深300~000300~3999.61~3989.75~...";</c>。
    /// 字段按 <c>~</c> 切分，下标 3 是当前价。
    ///
    /// 编码用 <see cref="Encoding.Latin1"/> 读原始字节：腾讯按 GB18030 返回，
    /// 而 .NET 默认不带 GB18030 代码页，直接按字符串解码会抛或乱码。
    /// 这里只需要 ASCII 数字，名字走本地常量，所以无损按字节读最稳。
    /// </summary>
    private async Task<Dictionary<string, decimal>> FetchTencentAsync(List<string> codes, CancellationToken ct)
    {
        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var url = "https://qt.gtimg.cn/q=" + string.Join(',', codes.Select(ToTencentCode));

        try
        {
            using var resp = await Http.GetAsync(url, ct);
            resp.EnsureSuccessStatusCode();
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            var text = Encoding.Latin1.GetString(bytes);

            foreach (var segment in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // segment 形如：v_sh000300="1~沪深300~000300~3999.61~..."
                var eq = segment.IndexOf('=');
                if (eq <= 0) continue;

                var key = segment[..eq].Trim();                       // v_sh000300
                var payload = segment[(eq + 1)..].Trim().Trim('"');   // 1~...~3999.61~...
                if (!key.StartsWith("v_", StringComparison.OrdinalIgnoreCase)) continue;

                var wireCode = key[2..];                              // sh000300
                var code = codes.FirstOrDefault(c =>
                    string.Equals(ToTencentCode(c), wireCode, StringComparison.OrdinalIgnoreCase));
                if (code == null) continue;

                var fields = payload.Split('~');
                if (fields.Length < 4) continue;
                if (!decimal.TryParse(fields[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var price))
                    continue;
                if (price <= 0m) continue;

                result[code] = price;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "拉取基准指数行情失败（腾讯）: {Url}", url);
        }

        return result;
    }

    /// <summary>东财 push2 ulist 兜底。f2=最新价，f12=代码，f13=市场（1 沪 / 0 深）。</summary>
    private async Task<Dictionary<string, decimal>> FetchEastmoneyAsync(List<string> codes, CancellationToken ct)
    {
        var secIds = codes.Select(ToIndexSecId).Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);

        var url = "https://push2.eastmoney.com/api/qt/ulist.np/get?fltt=2&invt=2&fields=f2,f12,f13,f14&secids="
                  + string.Join(',', secIds);

        try
        {
            using var resp = await Http.GetAsync(url, ct);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("diff", out var diff))
            {
                _logger.LogWarning("基准行情响应缺少 data.diff（secids={SecIds}）: {Body}",
                    string.Join(',', secIds), json.Length > 200 ? json[..200] : json);
                return result;
            }

            var items = new List<JsonElement>();
            if (diff.ValueKind == JsonValueKind.Array) items.AddRange(diff.EnumerateArray());
            else items.Add(diff);

            foreach (var item in items)
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                // secid = <f13 市场>.<f12 代码>，用它反查原始代码，不依赖返回顺序
                var secId = item.TryGetProperty("f13", out var market) && item.TryGetProperty("f12", out var ticker)
                    ? (market.ValueKind == JsonValueKind.Number ? market.GetInt32().ToString() : market.ToString())
                      + "." + (ticker.ValueKind == JsonValueKind.Number ? ticker.GetRawText() : ticker.ToString())
                    : null;

                var close = ReadDecimal(item, "f2");
                if (close is null or <= 0m) continue;

                var code = secId == null
                    ? null
                    : codes.FirstOrDefault(c => string.Equals(ToIndexSecId(c), secId, StringComparison.Ordinal));
                if (code != null) result[code] = close.Value;
            }
        }
        catch (Exception ex)
        {
            // 基准是增强项：失败只记日志，不向上抛，绝不连累快照
            _logger.LogWarning(ex, "拉取基准指数行情失败（东财）: {Url}", url);
        }

        return result;
    }

    /// <summary>东财会把缺失值返回成字符串 "-"，也可能给数字；两种都要能读。</summary>
    private static decimal? ReadDecimal(JsonElement item, string field)
    {
        if (!item.TryGetProperty(field, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d)) return d;
        if (el.ValueKind == JsonValueKind.String &&
            decimal.TryParse(el.GetString(), System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }
}
