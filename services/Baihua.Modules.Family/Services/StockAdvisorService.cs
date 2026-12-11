using Baihua.Core.Models;
using Baihua.Core.Services;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Models;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services;

/// <summary>
/// 股票 AI 建议服务：拉取 A 股实时行情（东方财富免费接口），
/// 交给配置的 AI 模型分析，输出买入推荐 / 持仓卖出建议。
/// 分层缓存：行情快照 30s TTL；AI 分析结果按条件 10min / 按代码 5min TTL（refresh 可绕过）。
/// 仅供学习参考，不构成投资建议。
/// </summary>
public class StockAdvisorService
{
    private readonly AiClientService _aiClient;
    private readonly AiSettingsService _aiSettings;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IDistributedCache _cache;
    private readonly ILogger<StockAdvisorService> _logger;

    /// <summary>
    /// 建议落库用的上下文工厂。可选依赖：单测直接 new 时传 null，服务照常分析、只是不记样本。
    /// </summary>
    private readonly IDbContextFactory<FamilyDbContext>? _dbFactory;

    /// <summary>日 K 缓存。可选依赖：传 null 时每次都打外部接口（单测/离线场景）。</summary>
    private readonly StockKlineCache? _klineCache;

    /// <summary>可观测指标。可选依赖：单测直接 new 时不打点，行为不变。</summary>
    private readonly StockMetricsService? _metrics;

    /// <summary>
    /// 源冷却（主动退避）。可选依赖：传 null 时每次都按顺序把源试一遍（单测/离线场景）。
    /// 见 <see cref="StockSourceCooldown"/>：只有 failure 才开冷却，且全部源冷却时仍全试。
    /// </summary>
    private readonly StockSourceCooldown? _cooldown;
    private readonly StockValuationService? _valuation;

    private static readonly TimeSpan QuoteCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RecCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan EvalCacheTtl = TimeSpan.FromMinutes(5);

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(20),
        DefaultRequestHeaders = { { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36" } }
    };

    public StockAdvisorService(
        AiClientService aiClient,
        AiSettingsService aiSettings,
        IHttpClientFactory httpFactory,
        IDistributedCache cache,
        ILogger<StockAdvisorService> logger,
        IDbContextFactory<FamilyDbContext>? dbFactory = null,
        StockKlineCache? klineCache = null,
        StockMetricsService? metrics = null,
        StockSourceCooldown? cooldown = null,
        StockValuationService? valuation = null)
    {
        _aiClient = aiClient;
        _aiSettings = aiSettings;
        _httpFactory = httpFactory;
        _cache = cache;
        _logger = logger;
        _dbFactory = dbFactory;
        _klineCache = klineCache;
        _metrics = metrics;
        _cooldown = cooldown;
        // 估值取数是可选依赖：单测直接 new 时不注入，提示词降级为「估值分位不可用」
        _valuation = valuation;
    }

    #region 候选池（A 股各行业龙头，供 AI 筛选）

    private sealed record StockMeta(string Code, string Name, string Industry);

    /// <summary>候选股票池：代码 + 名称 + 行业</summary>
    private static readonly StockMeta[] CandidatePool =
    [
        // 银行
        new("600036", "招商银行", "银行"), new("601398", "工商银行", "银行"),
        new("601288", "农业银行", "银行"), new("600000", "浦发银行", "银行"),
        new("601166", "兴业银行", "银行"), new("600016", "民生银行", "银行"),
        // 白酒
        new("600519", "贵州茅台", "白酒"), new("000858", "五粮液", "白酒"),
        new("000568", "泸州老窖", "白酒"), new("600809", "山西汾酒", "白酒"),
        new("002304", "洋河股份", "白酒"),
        // 新能源 / 电池 / 光伏
        new("300750", "宁德时代", "电池"), new("002594", "比亚迪", "新能源车"),
        new("601012", "隆基绿能", "光伏"), new("300274", "阳光电源", "光伏"),
        new("601865", "福莱特", "光伏"), new("688599", "天合光能", "光伏"),
        new("600438", "通威股份", "光伏"),
        // 医药
        new("600276", "恒瑞医药", "医药"), new("300760", "迈瑞医疗", "医疗器械"),
        new("000538", "云南白药", "中药"), new("600196", "复星医药", "医药"),
        new("603259", "药明康德", "医药外包"), new("300015", "爱尔眼科", "医疗服务"),
        new("600085", "同仁堂", "中药"), new("000999", "华润三九", "中药"),
        // 科技 / 半导体 / 通信
        new("688981", "中芯国际", "半导体"), new("002371", "北方华创", "半导体设备"),
        new("603501", "韦尔股份", "半导体"), new("688012", "中微公司", "半导体设备"),
        new("002415", "海康威视", "安防"), new("000063", "中兴通讯", "通信"),
        new("002230", "科大讯飞", "AI"), new("300308", "中际旭创", "光模块"),
        new("688111", "金山办公", "软件"), new("002475", "立讯精密", "消费电子"),
        new("002027", "分众传媒", "传媒"), new("300418", "昆仑万维", "AI应用"),
        // 消费 / 家电 / 食品
        new("000333", "美的集团", "家电"), new("000651", "格力电器", "家电"),
        new("600690", "海尔智家", "家电"), new("603288", "海天味业", "调味品"),
        new("600887", "伊利股份", "乳制品"), new("000895", "双汇发展", "食品"),
        new("600600", "青岛啤酒", "啤酒"), new("002714", "牧原股份", "养殖"),
        new("300498", "温氏股份", "养殖"),
        // 运营商 / 互联网
        new("600941", "中国移动", "运营商"), new("601728", "中国电信", "运营商"),
        new("600050", "中国联通", "运营商"),
        // 汽车
        new("601633", "长城汽车", "汽车"), new("600104", "上汽集团", "汽车"),
        new("002920", "德赛西威", "汽车电子"),
        // 化工 / 材料
        new("600309", "万华化学", "化工"), new("002812", "恩捷股份", "锂电材料"),
        // 军工
        new("600893", "航发动力", "军工"), new("002179", "中航光电", "军工"),
        new("600760", "中航沈飞", "军工"),
        // 有色 / 资源 / 能源
        new("601899", "紫金矿业", "有色"), new("600111", "北方稀土", "稀土"),
        new("603993", "洛阳钼业", "有色"), new("601088", "中国神华", "煤炭"),
        new("600028", "中国石化", "石油"), new("601857", "中国石油", "石油"),
        new("600900", "长江电力", "电力"),
        // 基建 / 建材
        new("601668", "中国建筑", "基建"), new("601390", "中国中铁", "基建"),
        new("600585", "海螺水泥", "建材"),
        // 券商 / 保险
        new("600030", "中信证券", "券商"), new("601688", "华泰证券", "券商"),
        new("300059", "东方财富", "券商"), new("601318", "中国平安", "保险"),
        new("601601", "中国太保", "保险"),
        // 地产 / 消费服务
        new("600048", "保利发展", "地产"), new("000002", "万科A", "地产"),
        new("601888", "中国中免", "免税"), new("600009", "上海机场", "机场"),
        // 航运 / 钢铁 / 铁路
        new("601919", "中远海控", "航运"), new("600018", "上港集团", "港口"),
        new("600019", "宝钢股份", "钢铁"), new("601006", "大秦铁路", "铁路"),
    ];

    /// <summary>
    /// 东财 secid 前缀：沪市 6/9(B股)/5(ETF) = 1，深市 0/3/1(ETF) 与北交所 4/8 = 0。
    /// 旧实现只判 6，导致沪市 ETF、B 股静默取不到行情。
    /// </summary>
    private static string ToSecId(string code) => code switch
    {
        var c when c.StartsWith("6") || c.StartsWith("9") || c.StartsWith("5") => "1." + c,
        var c when c.StartsWith("0") || c.StartsWith("3") || c.StartsWith("1")
                  || c.StartsWith("2")   // 深市 B 股 200xxx
                  || c.StartsWith("4") || c.StartsWith("8") => "0." + c,
        _ => "1." + code
    };


    #endregion

    #region 行情拉取（东方财富免费接口）

    /// <summary>批量拉取实时行情（30s 缓存，key 按代码集合签名）</summary>
    public async Task<List<StockQuote>> FetchQuotesAsync(IEnumerable<string> codes, CancellationToken ct)
    {
        var key = "stock:quotes:" + string.Join(',', codes.Distinct().OrderBy(x => x, StringComparer.Ordinal));
        var cached = await _cache.GetStringAsync(key, ct);
        if (cached != null)
        {
            _metrics?.RecordCache("quote", hit: true);
            return JsonSerializer.Deserialize<List<StockQuote>>(cached) ?? new List<StockQuote>();
        }
        _metrics?.RecordCache("quote", hit: false);

        var result = await FetchQuotesCoreAsync(codes, ct);
        if (result.Count > 0)
        {
            await _cache.SetStringAsync(key, JsonSerializer.Serialize(result),
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = QuoteCacheTtl }, ct);
        }
        return result;
    }

    private async Task<List<StockQuote>> FetchQuotesCoreAsync(IEnumerable<string> codes, CancellationToken ct)
    {
        var list = codes.Distinct().ToList();

        // 主动退避：东财刚失败过、且腾讯还活着时，本次直接跳过东财。
        // 否则每次请求都要先撞一次必然失败的东财（这台机器上它关闭了 TLS 握手），
        // 延迟白翻一倍，指标里的 failure 也会被自己制造的重试次数污染。
        // 两个源都在冷却时**一律全试**：冷却只是少打几次，绝不能因此让行情彻底消失。
        var tencentCooling = _cooldown?.IsCooling("tencent") ?? false;
        var skipEastmoney = _cooldown?.ShouldSkip("eastmoney", hasAlternative: !tencentCooling) ?? false;

        if (skipEastmoney)
        {
            // 被跳过的尝试既没成功也没失败：不记 outcome（否则成功率分母被污染），单独记一条跳过计数
            _metrics?.RecordCooldownSkip("eastmoney");
            _logger.LogInformation("东财行情源冷却中（剩余 {Remaining}），本次直接走腾讯", _cooldown!.Remaining("eastmoney"));
        }
        else
        {
            // 主源：东财。它返回空就说明这批代码一条行情都没拿到（网络不通或接口变了），
            // 而不是「这些票都停牌」——停牌的票仍会出现在 diff 里，只是 f2 非数字。
            var eastmoneyWatch = System.Diagnostics.Stopwatch.StartNew();
            var em = await FetchEastmoneyQuotesAsync(list, ct);
            eastmoneyWatch.Stop();
            _metrics?.RecordQuote("eastmoney", em.Outcome,
                eastmoneyWatch.Elapsed.TotalMilliseconds, em.Quotes.Count);
            _cooldown?.Report("eastmoney", em.Outcome);
            if (em.Quotes.Count > 0) return em.Quotes;
        }

        // 备源：腾讯。没有它的话，行情一挂，选股/持仓市值/规则触发/卖出评估会同时失效，
        // AI 建议也就一条样本都留不下来。
        // 它是**最后一站**，所以不参与跳过：跳了就没有任何源可用了。
        var tencentWatch = System.Diagnostics.Stopwatch.StartNew();
        var tc = await FetchTencentQuotesAsync(list, ct);
        tencentWatch.Stop();
        _metrics?.RecordQuote("tencent", tc.Outcome,
            tencentWatch.Elapsed.TotalMilliseconds, tc.Quotes.Count);
        _cooldown?.Report("tencent", tc.Outcome);
        if (tc.Quotes.Count > 0)
            _logger.LogInformation("行情改用腾讯源: 请求 {Count} 只，返回 {Got} 只有效", list.Count, tc.Quotes.Count);
        return tc.Quotes;
    }

    /// <summary>
    /// 行情拉取结果 + 这次尝试的定性。
    /// <para>
    /// 为什么不能只看 <c>Quotes.Count == 0</c>：那会把「代码不存在 / 全部停牌」与
    /// 「源挂了」压进同一个 failure 标签，成功率指标就废了（第十六轮真实行情验收踩到）。
    /// </para>
    /// </summary>
    private sealed record QuoteFetchResult(List<StockQuote> Quotes, string Outcome);

    private async Task<QuoteFetchResult> FetchEastmoneyQuotesAsync(List<string> list, CancellationToken ct)
    {
        var result = new List<StockQuote>();
        // 至少有一个 chunk 成功拿到 data.diff，才说明源是活的
        var reached = false;
        // 东财接口单次最多约 100 个 secid
        foreach (var chunk in list.Chunk(80))
        {
            var secids = string.Join(',', chunk.Select(ToSecId));
            var url = "https://push2.eastmoney.com/api/qt/ulist.np/get?fltt=2&invt=2&fields=f2,f3,f6,f8,f9,f12,f14,f20,f23&secids=" + secids;
            try
            {
                using var resp = await SharedHttp.GetAsync(url, ct);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("diff", out var diff) &&
                    diff.ValueKind == JsonValueKind.Array)
                {
                    reached = true;
                    var present = new HashSet<string>(StringComparer.Ordinal);
                    var suspended = new List<string>();
                    foreach (var item in diff.EnumerateArray())
                    {
                        var quote = ParseQuote(item, FindMeta(item));
                        present.Add(quote.Code);
                        if (quote.HasData) result.Add(quote);
                        else suspended.Add(quote.Code);
                    }
                    // f2 非数字 = 停牌/无现价，属正常市场状态，不刷 Warn
                    if (suspended.Count > 0)
                        _logger.LogInformation("停牌/无现价 {Count} 只：{Codes}",
                            suspended.Count, string.Join(',', suspended));
                    // 接口没返回的代码才是异常：代码写错或前缀映射缺失
                    var missing = chunk.Where(c => !present.Contains(c)).ToList();
                    if (missing.Count > 0)
                        _logger.LogWarning("行情缺失 {Count} 只（代码或前缀映射错误？）：{Codes}",
                            missing.Count, string.Join(',', missing));
                }
                else
                {
                    _logger.LogWarning("行情接口响应缺少 data.diff（secids={SecIds}）: {Body}",
                        secids, json.Length > 200 ? json[..200] : json);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "拉取行情失败: {Url}", url);
            }
        }
        // 源活着但一条有效行情都没有 = 这批票停牌/代码不存在，不是源故障
        var outcome = result.Count > 0 ? StockSourceOutcome.Success
            : reached ? StockSourceOutcome.NoData
            : StockSourceOutcome.Failure;
        return new QuoteFetchResult(result, outcome);
    }

    private StockMeta? FindMeta(JsonElement item)
    {
        var code = item.TryGetProperty("f12", out var c) ? c.GetString() : null;
        if (string.IsNullOrEmpty(code)) return null;
        return FindMeta(code);
    }

    /// <summary>按代码查候选池（腾讯源补行业、纠名称用）</summary>
    private static StockMeta? FindMeta(string code)
        => CandidatePool.FirstOrDefault(x => x.Code == code);

    private static string IndustryOf(string code) => FindMeta(code)?.Industry ?? "";

    /// <summary>
    /// 腾讯行情备源：按 60 个一批请求，GBK 解码后解析。
    /// 候选池内的名称/行业一律用池里的（人工维护，且不受编码影响）；池外代码（如持仓）才用接口名称。
    /// </summary>
    private async Task<QuoteFetchResult> FetchTencentQuotesAsync(List<string> list, CancellationToken ct)
    {
        var result = new List<StockQuote>();
        // 至少有一个 chunk 拿到 2xx，才说明源是活的
        var reached = false;
        foreach (var chunk in list.Chunk(60))
        {
            var url = StockQuoteSources.BuildTencentUrl(chunk);
            try
            {
                using var resp = await SharedHttp.GetAsync(url, ct);
                resp.EnsureSuccessStatusCode();
                reached = true;
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                var (text, namesUsable) = StockQuoteSources.DecodeGbk(bytes);
                foreach (var quote in StockQuoteSources.ParseTencent(text, namesUsable, IndustryOf))
                {
                    var meta = FindMeta(quote.Code);
                    if (meta != null)
                    {
                        quote.Name = meta.Name;
                        quote.Industry = meta.Industry;
                    }
                    result.Add(quote);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "腾讯行情也不可用: {Url}", url);
            }
        }
        // 腾讯对不存在的代码返回 v_pv_none_match="1"：HTTP 200、内容合法，只是这只票没有
        var outcome = result.Count > 0 ? StockSourceOutcome.Success
            : reached ? StockSourceOutcome.NoData
            : StockSourceOutcome.Failure;
        return new QuoteFetchResult(result, outcome);
    }

    private static StockQuote ParseQuote(JsonElement item, StockMeta? meta)
    {
        var q = new StockQuote
        {
            Code = item.TryGetProperty("f12", out var c) ? c.GetString() ?? "" : "",
            Name = item.TryGetProperty("f14", out var n) ? n.GetString() ?? "" : "",
            Industry = meta?.Industry ?? ""
        };
        q.HasData = item.TryGetProperty("f2", out var price) && price.ValueKind == JsonValueKind.Number;
        if (!q.HasData) return q;

        q.Price = GetDecimal(item, "f2");
        q.ChangePercent = GetDecimal(item, "f3");
        q.TurnoverRate = GetDecimal(item, "f8");
        q.Pe = GetDecimal(item, "f9");
        q.Pb = GetDecimal(item, "f23");
        q.MarketCapYi = GetDecimal(item, "f20") / 1e8m;
        // f6 成交额（元）→ 亿
        q.AmountYi = GetDecimal(item, "f6") / 1e8m;
        return q;
    }

    private static decimal GetDecimal(JsonElement item, string prop)
    {
        if (item.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number)
            return el.GetDecimal();
        return 0;
    }

    /// <summary>
    /// 拉取单只股票近 N 日 K 线（前复权）。三个源依次尝试，任一条通就返回。
    ///
    /// 顺序：东财 → 腾讯 fqkline → 腾讯 proxy。实测三者会**各自独立地**挂掉：
    /// 东财 kline 连接被重置（同一台机器上 ulist 行情仍然 200）、
    /// web.ifzq.gtimg.cn 被 WAF 拦成 501、而 proxy.finance.qq.com 同一时刻正常。
    /// 少一条兜底，补录/回放/调参/区间收益/交易计划就会一起失去行情，
    /// 结果「看着正常，其实全是成本价估算」。返回都统一成东财 klines 的逗号行格式，
    /// 见 <see cref="StockKlineSources"/>。
    ///
    /// 命中缓存时直接返回，不打外部接口：一次复盘要拉 20~40 个代码，
    /// 面板收起再展开又重拉一遍，不缓存的话接口压力和等待时间都是几十倍。
    /// </summary>
    public async Task<List<string>?> FetchKlineAsync(string code, int days, CancellationToken ct)
    {
        if (_klineCache != null && _klineCache.TryGet(code, days, out var cached))
        {
            _metrics?.RecordCache("kline", hit: true);
            return cached;
        }
        _metrics?.RecordCache("kline", hit: false);

        var symbol = StockKlineSources.ToTencentSymbol(code);
        var attempts = new (string Source, string Url, bool Eastmoney)[]
        {
            ("东财", StockKlineSources.BuildEastmoneyUrl(ToSecId(code), days), true),
            ("腾讯", StockKlineSources.BuildTencentUrl(code, days), false),
            ("腾讯 proxy", StockKlineSources.BuildTencentProxyUrl(code, days), false)
        };

        // 主动退避：冷却中的源在「还有别的源可用」时跳过，省掉一次必然失败的往返。
        // 三个源都在冷却时一律全试——冷却只是少打几次，不是放弃。
        // 取舍：冷却期内若其余源都拿不到数据，本次就返回空，而不是回头再撞冷却源；
        // 这与「过期 K 线宁可返回空也不回旧值」是同一条底线（缺数据必须显形）。
        var plan = attempts;
        if (_cooldown != null)
        {
            plan = _cooldown.Plan(attempts, a => a.Source, out var skipped);
            foreach (var s in skipped)
            {
                // 被跳过的尝试既没成功也没失败：不记 outcome（否则成功率分母被污染），单独记跳过计数
                _metrics?.RecordCooldownSkip(s.Source);
                _logger.LogInformation("{Source} K 线源冷却中（剩余 {Remaining}），本次跳过: {Code}",
                    s.Source, _cooldown.Remaining(s.Source), code);
            }
        }

        foreach (var (source, url, eastmoney) in plan)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var outcome = StockSourceOutcome.Failure;
            var rowCount = 0;
            try
            {
                using var resp = await SharedHttp.GetAsync(url, ct);
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(ct);
                var parsed = eastmoney
                    ? StockKlineSources.ParseEastmoneyCore(json)
                    : StockKlineSources.ParseTencentCore(json, symbol);
                if (parsed.Rows is { Count: > 0 })
                {
                    outcome = StockSourceOutcome.Success;
                    rowCount = parsed.Rows.Count;
                    if (!eastmoney)
                        _logger.LogInformation("K 线改用{Source}源: {Code} 请求 {Days} 日，返回 {Rows} 行", source, code, days, parsed.Rows.Count);
                    _klineCache?.Set(code, days, parsed.Rows);
                    return parsed.Rows;
                }
                // 源活着但这只票没数据（代码不存在 / 区间无交易日）：不能记成源故障，
                // 否则成功率会在「填错一个代码」时虚报下跌
                outcome = parsed.Status == KlineParseStatus.NoRows
                    ? StockSourceOutcome.NoData
                    : StockSourceOutcome.Failure;
                if (outcome == StockSourceOutcome.NoData)
                    _logger.LogInformation("{Source} K 线无数据（代码不存在或区间无交易日）: {Code}", source, code);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Source} K 线不可用: {Code} {Url}", source, code, url);
            }
            finally
            {
                // 放在 finally：上面 return 命中时也要把这次成功记下来，
                // 否则指标里只有失败、没有成功，成功率会算成 0。
                watch.Stop();
                _metrics?.RecordKline(source, outcome, watch.Elapsed.TotalMilliseconds, rowCount);
                _cooldown?.Report(source, outcome);
            }
        }
        return null;
    }

    #endregion

    #region AI 分析

    private (AiProviderConfig provider, string model) ResolveProvider(string? providerId, string? model)
    {
        var provider = !string.IsNullOrWhiteSpace(providerId)
            ? _aiSettings.GetAiProvider(providerId)
            : _aiSettings.GetMainAiProvider();
        if (provider == null)
            throw new Exception("未配置 AI 提供商，请先在 AI 设置中配置");
        var resolvedModel = !string.IsNullOrWhiteSpace(model)
            ? model
            : _aiSettings.GetModelForProvider(provider.Id);
        return (provider, resolvedModel);
    }

    /// <summary>AI 推荐 10 只股票（按建议度排名，支持方向/策略/行业/周期/自定义提示词；结果 10min 缓存，refresh 绕过）</summary>
    public async Task<StockRecommendationResponse> GetRecommendationsAsync(
        string? providerId, string? model, string? strategy, string? industry, string? horizon,
        string? prompt, string? direction, bool refresh = false, CancellationToken ct = default)
    {
        var isSell = direction?.ToLowerInvariant() == "sell";
        // 缓存 key 必须含 provider/model：否则换模型后仍返回上一个模型的结果，响应里的 Model 也是旧值
        var (provider, resolvedModel) = ResolveProvider(providerId, model);
        var cacheKey = BuildRecommendationCacheKey(strategy, industry, horizon, prompt, isSell, provider.Id, resolvedModel);
        if (!refresh)
        {
            var cached = await _cache.GetStringAsync(cacheKey, ct);
            if (cached != null)
            {
                var hit = JsonSerializer.Deserialize<StockRecommendationResponse>(cached);
                if (hit != null) return hit;
            }
        }

        // 候选池按行业过滤
        var pool = string.IsNullOrWhiteSpace(industry)
            ? CandidatePool
            : CandidatePool.Where(x => x.Industry == industry.Trim()).ToArray();
        if (pool.Length == 0)
            throw new Exception($"候选池中没有「{industry}」行业，可用行业: {string.Join("、", GetIndustries())}");

        var quotes = await FetchQuotesAsync(pool.Select(x => x.Code), ct);
        if (quotes.Count == 0)
            throw new Exception("行情数据拉取失败（网络或接口异常），请稍后重试");

        var strategyDesc = DescribeStrategy(strategy);
        var horizonDesc = DescribeHorizon(horizon);
        var industryText = string.IsNullOrWhiteSpace(industry) ? "全部行业" : industry.Trim();
        var userPrompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim();

        var table = string.Join('\n', quotes.Select((q, i) =>
            $"{i + 1}. {q.Code} {q.Name} [{q.Industry}] 现价{q.Price:N2} 涨跌{q.ChangePercent:+#.##;-#.##;0}% " +
            $"换手{q.TurnoverRate:F2}% PE{q.Pe:F1} PB{q.Pb:F2} 市值{q.MarketCapYi:F0}亿"));

        // 估值分位：让模型看到真实分位而不是凭知识猜「估值低」。取数失败不阻塞推荐
        var valuationBlock = "";
        if (_valuation != null)
        {
            try
            {
                var vr = await _valuation.GetAsync(pool.Select(x => x.Code), ct);
                var nameByCode = quotes.ToDictionary(q => q.Code, q => q.Name, StringComparer.Ordinal);
                var rows = new List<string>();
                foreach (var item in vr.Items.Where(i => i.Error == null))
                {
                    var line = StockValuationDecision.FactLine(item);
                    if (line == null) continue;
                    var name = nameByCode.GetValueOrDefault(item.Code) ?? item.Name;
                    rows.Add($"{item.Code} {name}：{line}");
                }
                if (rows.Count > 0)
                    valuationBlock = "估值分位（5 年，0~100，越低越便宜）：" + "\n" + string.Join("\n", rows);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "推荐候选的估值分位取数失败，本次提示词不带分位");
            }
        }

        var taskInstruction = isSell
            ? "请从以上候选池中选出 10 只当前建议卖出或规避的股票（基本面转弱、估值过高、技术破位或量能异常），按卖出紧迫度从高到低排序。"
            : "请从以上候选池中选出 10 只当前最值得买入的股票，按建议度从高到低排序。";
        var jsonExample = isSell
            ? "[{\"code\":\"600519\",\"name\":\"贵州茅台\",\"score\":85,\"action\":\"卖出\",\"reason\":\"...\"}]"
            : "[{\"code\":\"600519\",\"name\":\"贵州茅台\",\"score\":85,\"action\":\"买入\",\"reason\":\"...\"}]";
        var scoreDesc = isSell ? "score 为 0-100 整数（卖出紧迫度）。" : "score 为 0-100 整数（建议度）。";

        var promptText = $$"""
            你是 A 股分析师。以下是候选股票的实时行情快照：
            {{table}}
            {{valuationBlock}}

            分析策略：{{strategyDesc}}
            持有周期：{{horizonDesc}}
            行业范围：{{industryText}}
            {{(userPrompt != null ? "用户附加要求：" + userPrompt : "")}}

            {{taskInstruction}}
            依据：遵循上述分析策略与持有周期，结合行情指标（估值、量能、趋势）与你的基本面知识综合判断。
            估值分位只说明贵贱的历史位置，不单独构成买入或卖出理由。
            股票只能从上面的候选列表中选取，代码必须与列表严格一致，禁止编造候选列表之外的股票。
            只输出一个 JSON 数组（不要 markdown 代码块，不要任何其他文字）：
            {{jsonExample}}
            {{scoreDesc}} reason 控制在 25 字以内。
            """;

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "你是严谨的 A 股分析师，只依据给定数据与知识做分析，输出严格 JSON。"),
            new(ChatRole.User, promptText)
        };
        var options = new ChatOptions { Temperature = 0.3f, MaxOutputTokens = 3000 };

        var raw = await _aiClient.GetChatResponseWithAutoStartAsync(
            provider, resolvedModel, messages, options, ct, operation: "stock");

        var text = raw.Text ?? "";
        var recommendations = ParseRecommendations(text, pool.Select(x => x.Code));
        var response = new StockRecommendationResponse
        {
            Recommendations = recommendations,
            Model = $"{provider.Name}/{resolvedModel}",
            Strategy = strategy,
            Industry = string.IsNullOrWhiteSpace(industry) ? null : industry.Trim(),
            Horizon = horizon,
            Direction = isSell ? "sell" : "buy",
            Prompt = userPrompt,
            GeneratedAt = DateTime.Now,
            Raw = text
        };

        // 只记真实调用：上面的缓存命中分支已经 return，所以这里一行 = 一次真实的模型输出，
        // 同一个批次共享 BatchId。落库失败不影响本次结果展示，只写日志。
        await SaveRecommendationsAsync(response, provider.Id, resolvedModel, ct);

        await _cache.SetStringAsync(cacheKey, JsonSerializer.Serialize(response),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = RecCacheTtl }, ct);
        return response;
    }

    /// <summary>
    /// 把一批推荐摊成待写入的样本行。
    /// 纯函数（不碰数据库）便于单测：字段映射、批次号、排名都必须对，
    /// 否则复盘会把「第 3 名」当成「第 1 名」，命中率也就没意义了。
    /// </summary>
    public static List<StockAiRecommendation> BuildAiRecommendationRows(
        StockRecommendationResponse response, string providerId, string model, string batchId, DateTime generatedAt)
    {
        var direction = response.Direction == "sell" ? "sell" : "buy";
        var rows = new List<StockAiRecommendation>(response.Recommendations.Count);
        for (var i = 0; i < response.Recommendations.Count; i++)
        {
            var r = response.Recommendations[i];
            rows.Add(new StockAiRecommendation
            {
                BatchId = batchId,
                GeneratedAt = generatedAt,
                Direction = direction,
                ProviderId = providerId,
                Model = model,
                Strategy = response.Strategy,
                Industry = response.Industry,
                Horizon = response.Horizon,
                Code = r.Code,
                Name = r.Name,
                Rank = i + 1,
                Score = r.Score,
                Action = r.Action,
                Reason = r.Reason,
                CreatedAt = DateTime.UtcNow
            });
        }
        return rows;
    }

    /// <summary>
    /// 把一批推荐落成历史样本，供「AI 建议复盘」算方向命中率。
    /// 解析为空（模型输出不可解析）时不写：写空批次会让「批次命中率」的分母虚高。
    /// </summary>
    private async Task SaveRecommendationsAsync(
        StockRecommendationResponse response, string providerId, string model, CancellationToken ct)
    {
        if (_dbFactory == null || response.Recommendations.Count == 0) return;

        var batchId = Guid.NewGuid().ToString("N")[..16];
        var now = response.GeneratedAt == default ? DateTime.Now : response.GeneratedAt;
        try
        {
            var rows = BuildAiRecommendationRows(response, providerId, model, batchId, now);
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            db.StockAiRecommendations.AddRange(rows);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI 推荐落库失败（不影响本次结果）: {Count} 条", response.Recommendations.Count);
        }
    }

    /// <summary>可用行业列表（候选池去重）</summary>
    public static List<string> GetIndustries() =>
        CandidatePool.Select(x => x.Industry).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();

    /// <summary>
    /// 推荐结果缓存 key：方向 + 条件 + provider/model + 提示词摘要。
    /// provider/model 必须进 key，否则换模型后命中旧结果，页面上标的模型名与实际不符。
    /// public static 便于单测「不同模型不互相命中」。
    /// </summary>
    public static string BuildRecommendationCacheKey(
        string? strategy, string? industry, string? horizon, string? prompt,
        bool isSell, string providerId, string model)
    {
        var promptKey = string.IsNullOrWhiteSpace(prompt)
            ? ""
            : "|p:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)))[..16];
        return $"stock:rec:{(isSell ? "sell" : "buy")}|{providerId}|{model}" +
               $"|{strategy ?? ""}|{industry?.Trim() ?? ""}|{horizon ?? ""}{promptKey}";
    }

    private static string DescribeStrategy(string? strategy) => strategy?.ToLowerInvariant() switch
    {
        "value" => "价值投资：偏好低估值（低 PE/PB）、高 ROE、现金流稳健的标的",
        "growth" => "成长股：偏好高成长赛道、营收利润增长潜力大的标的",
        "technical" => "技术面：偏好近期趋势向上、量能配合、动量强的标的",
        "dividend" => "高股息：偏好分红率高、低波动、防御性强的标的",
        _ => "综合：结合估值、成长、技术面与基本面均衡判断"
    };

    private static string DescribeHorizon(string? horizon) => horizon?.ToLowerInvariant() switch
    {
        "short" => "短期持有（数日至数周）：侧重技术面、量能与近期动量",
        "long" => "长期持有（数月至数年）：侧重基本面、估值与行业景气度",
        _ => "中长期持有：均衡考虑基本面与趋势"
    };

    /// <summary>AI 评估已购股票是否卖出（结果 5min 缓存，refresh 绕过）</summary>
    public async Task<StockEvaluationResponse> EvaluateHoldingAsync(
        string code, string? providerId, string? model, bool refresh = false, CancellationToken ct = default)
    {
        var (provider, resolvedModel) = ResolveProvider(providerId, model);
        // key 含 provider/model：否则换模型后拿到的还是上一个模型的判断
        var cacheKey = $"stock:eval:{provider.Id}|{resolvedModel}|{code.Trim()}";
        if (!refresh)
        {
            var cached = await _cache.GetStringAsync(cacheKey, ct);
            if (cached != null)
            {
                var hit = JsonSerializer.Deserialize<StockEvaluationResponse>(cached);
                if (hit != null) return hit;
            }
        }

        var quotes = await FetchQuotesAsync(new[] { code }, ct);
        var quote = quotes.FirstOrDefault(q => q.Code == code);
        var kline = await FetchKlineAsync(code, 30, ct);

        var klineText = kline == null || kline.Count == 0
            ? "（K 线数据不可用）"
            : string.Join(", ", kline.Select(k => k.Split(',') switch
            {
                [var date, var open, var close, var high, var low, ..] =>
                    $"{date}(收{close})",
                _ => k
            }));

        var quoteText = quote?.HasData == true
            ? $"现价 {quote.Price:N2} 元，涨跌 {quote.ChangePercent:+#.##;-#.##;0}%，换手 {quote.TurnoverRate:F2}%，PE {quote.Pe:F1}，PB {quote.Pb:F2}，总市值 {quote.MarketCapYi:F0} 亿"
            : "（行情数据不可用）";

        string valuationText;
        try
        {
            valuationText = _valuation == null
                ? "（估值分位不可用）"
                : await BuildValuationFactAsync(code, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "估值分位取数失败，本次分析不带分位");
            valuationText = "（估值分位不可用）";
        }

        var prompt = $$"""
            你是 A 股分析师。用户持有以下股票，请判断现在是否应该卖出：
            股票：{{quote?.Name ?? code}}（{{code}}）
            当前行情：{{quoteText}}
            估值分位：{{valuationText}}（5 年，0~100，越低越便宜）
            近 30 个交易日收盘：{{klineText}}

            请结合近期走势、估值与量能给出卖出建议。
            估值分位只说明贵贱的历史位置，不单独构成卖出或持有的理由。
            只输出一个 JSON 对象（不要 markdown 代码块，不要任何其他文字）：
            {"action":"sell"|"hold","confidence":80,"reason":"..."}
            action 只能是 sell 或 hold。confidence 为 0-100 整数。reason 控制在 40 字以内。
            """;

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "你是严谨的 A 股分析师，只依据给定数据与知识做分析，输出严格 JSON。"),
            new(ChatRole.User, prompt)
        };
        var options = new ChatOptions { Temperature = 0.2f, MaxOutputTokens = 1500 };

        var raw = await _aiClient.GetChatResponseWithAutoStartAsync(
            provider, resolvedModel, messages, options, ct, operation: "stock");

        var text = raw.Text ?? "";
        var parsed = ParseEvaluation(text);

        var response = new StockEvaluationResponse
        {
            Code = code,
            Name = quote?.Name ?? "",
            Action = parsed.action,
            Confidence = parsed.confidence,
            Reason = parsed.reason,
            Raw = text
        };

        await _cache.SetStringAsync(cacheKey, JsonSerializer.Serialize(response),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = EvalCacheTtl }, ct);
        return response;
    }

    #endregion

    #region JSON 容错解析

    /// <summary>从模型输出中提取 JSON 文本（去 markdown 围栏、取最大括号块）</summary>
    private static string? TryExtractJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        var fence = Regex.Match(t, "```(?:json)?\\s*([\\s\\S]*?)```");
        if (fence.Success) t = fence.Groups[1].Value.Trim();

        // 对象 vs 数组：取最外层的完整括号块
        var arrStart = t.IndexOf('[');
        var arrEnd = t.LastIndexOf(']');
        var objStart = t.IndexOf('{');
        var objEnd = t.LastIndexOf('}');

        if (arrStart >= 0 && arrEnd > arrStart && (objStart < 0 || arrStart < objStart))
            return t[arrStart..(arrEnd + 1)];
        if (objStart >= 0 && objEnd > objStart)
            return t[objStart..(objEnd + 1)];
        return null;
    }

    private static List<StockRecommendation> ParseRecommendations(string text, IEnumerable<string> allowedCodes)
    {
        var json = TryExtractJson(text);
        if (json == null) return new List<StockRecommendation>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var arr = root.ValueKind == JsonValueKind.Array
                ? root
                : root.TryGetProperty("recommendations", out var r) ? r : default;
            if (arr.ValueKind != JsonValueKind.Array) return new List<StockRecommendation>();

            // 只保留本次池内的代码（模型可能编造池外股票，或越过行业筛选给别的行业），并按代码去重
            var validCodes = new HashSet<string>(allowedCodes);
            var seen = new HashSet<string>();
            var list = new List<StockRecommendation>();
            foreach (var item in arr.EnumerateArray())
            {
                var code = GetStr(item, "code").Trim();
                if (!validCodes.Contains(code)) continue;
                if (!seen.Add(code)) continue;
                list.Add(new StockRecommendation
                {
                    Code = code,
                    Name = GetStr(item, "name"),
                    Score = item.TryGetProperty("score", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0,
                    Action = GetStr(item, "action"),
                    Reason = GetStr(item, "reason")
                });
            }
            // 按建议度降序
            return list.OrderByDescending(x => x.Score).ToList();
        }
        catch (Exception)
        {
            // 解析失败返回空，由调用方展示原始输出
            return new List<StockRecommendation>();
        }
    }

    /// <summary>单只票的估值分位事实行（如「PE 5 年分位 85%、PB 5 年分位 72%」）；取不到时返回「（估值分位不可用）」</summary>
    private async Task<string> BuildValuationFactAsync(string code, CancellationToken ct)
    {
        var resp = await _valuation!.GetAsync(new[] { code }, ct);
        var v = resp.Items.FirstOrDefault(i => i.Error == null);
        var line = v == null ? null : StockValuationDecision.FactLine(v);
        return line ?? "（估值分位不可用）";
    }

    private static (string action, int confidence, string reason) ParseEvaluation(string text)
    {
        var json = TryExtractJson(text);
        if (json == null) return ("", 0, "");
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var action = GetStr(root, "action").ToLowerInvariant();
            if (action is not ("sell" or "hold")) action = "";
            var confidence = root.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
            return (action, confidence, GetStr(root, "reason"));
        }
        catch
        {
            return ("", 0, "");
        }
    }

    private static string GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    #endregion
}
