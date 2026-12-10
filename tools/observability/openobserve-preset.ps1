<#
.SYNOPSIS
    预置 OpenObserve 的仪表板与告警（百花 · 股票模块）。

.DESCRIPTION
    指标早就有了（Baihua.Stock Meter：三态 outcome、冷却跳过、接口耗时、缓存命中），
    但 OpenObserve 里只有原始指标，值班的人得自己写 PromQL 才看得到「东财今天挂了几成」。
    本脚本把一套仪表板 + 五条告警规则幂等地写进去：同名存在就更新，不存在就创建。

    幂等键：仪表板按 title，告警按 name。重复执行不会产生第二份。

    口令来源与 bh start 注入 bh-server 的**同一份**文件（%BAIHUA_HOME%\openobserve-password.txt），
    用户名固定 root@localhost.com（不是 root——用 root 会一直 401，很容易误判成「指标没导出」）。

    所有 PromQL 在写入前先真跑一遍：表达式写错时宁可整体失败，也不要留下一个永远报错的空面板。

.PARAMETER DryRun
    只做校验与比对，不写入。

.PARAMETER Destination
    告警目的地名称（需已在 OpenObserve 里配置）。不传则告警只会在界面里 firing、不通知任何人。

.PARAMETER WebhookUrl
    传了就自动建/更新一个名为 -DestinationName 的 HTTP 目的地并挂到全部告警上。
    **必须是公网 URL**：OpenObserve 有 SSRF 防护，127.0.0.1 / 192.168.x / 10.x 会被直接拒绝
    （400「Destination URL blocked by SSRF guard」），所以本机自建接收器走不通。
    **注意**：本版发出去的消息体是 OpenObserve 自己的结构化 JSON（version/title/body_markdown/
    context…），模板也改不改得动它，所以企业微信 / 飞书 / 钉钉群机器人**不能直连**（它们要求
    {"msgtype":"text",...} 外壳，会拒收）。要给 IM 发消息，先架一个公网中转（Worker / 云函数 /
    n8n），把结构化 JSON 转成目标格式；没有中转时给公网 HTTP 收集端（如 httpbin、自建日志服务）。

.EXAMPLE
    pwsh tools/observability/openobserve-preset.ps1
    pwsh tools/observability/openobserve-preset.ps1 -DryRun
    pwsh tools/observability/openobserve-preset.ps1 -WebhookUrl https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=xxx
#>
[CmdletBinding()]
param(
    [string]$BaseUrl = 'http://127.0.0.1:5082',
    [string]$Org = 'default',
    [string]$PasswordFile,
    [switch]$DryRun,
    [switch]$SkipDashboard,
    [switch]$SkipAlerts,
    [string[]]$Destination = @(),
    # 给了 webhook 就自动建/更新目的地并挂到全部告警上，省掉「先去界面建目的地」这一步。
    [string]$WebhookUrl,
    [string]$DestinationName = '百花股票告警'
)

$ErrorActionPreference = 'Stop'

$DashboardTitle = '百花 · 股票模块可观测'
$OpenObserveUser = 'root@localhost.com'

# ── 认证 ────────────────────────────────────────────────────────────────
if (-not $PasswordFile) {
    $dataHome = if ($env:BAIHUA_DATA_HOME) { $env:BAIHUA_DATA_HOME } else { Join-Path $env:USERPROFILE '.baihua' }
    $PasswordFile = Join-Path $dataHome 'openobserve-password.txt'
}
if (-not (Test-Path $PasswordFile)) {
    throw "找不到 OpenObserve 口令文件：$PasswordFile（先跑一次 bh openobserve start 生成）"
}
$ooPassword = (Get-Content $PasswordFile -Raw).Trim()
if (-not $ooPassword) { throw "口令文件为空：$PasswordFile" }

$script:Headers = @{
    Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("$OpenObserveUser`:$ooPassword"))
}

function Invoke-OoApi {
    param([string]$Method, [string]$Path, $Body)

    $params = @{
        Uri         = ($BaseUrl.TrimEnd('/') + $Path)
        Method      = $Method
        Headers     = $script:Headers
        TimeoutSec  = 60
        ErrorAction = 'Stop'
    }
    if ($null -ne $Body) {
        # 用 UTF-8 字节数组而不是字符串：PowerShell 5.1 下带中文的字符串 body 会被按默认代码页发出去，
        # 仪表板标题里的中文会变成乱码。
        $json = $Body | ConvertTo-Json -Depth 30 -Compress
        $params['Body'] = [Text.Encoding]::UTF8.GetBytes($json)
        $params['ContentType'] = 'application/json; charset=utf-8'
    }
    try {
        return Invoke-RestMethod @params
    }
    catch {
        $detail = ''
        if ($_.ErrorDetails -and $_.ErrorDetails.Message) { $detail = ' | ' + $_.ErrorDetails.Message }
        throw ("OpenObserve {0} {1} 失败：{2}{3}" -f $Method, $Path, $_.Exception.Message, $detail)
    }
}

function Test-Promql {
    param([string]$Query)
    $enc = [uri]::EscapeDataString($Query)
    try {
        $null = Invoke-OoApi -Method Get -Path "/api/$Org/prometheus/api/v1/query?query=$enc"
        return $true
    }
    catch {
        Write-Warning ("PromQL 校验失败：{0}`n  {1}" -f $Query, $_.Exception.Message)
        return $false
    }
}

# ── 仪表板定义 ──────────────────────────────────────────────────────────
# 三条实测结论决定了这里的写法（都是 v1.2.0 上跑出来的，不是猜的）：
#
# 1) **必须用 version 8**。version 3 的 PromQL 面板在 UI 里直接是「无数据」（请求 200、坐标轴和图例模板都在，
#    但一条 series 都画不出来）；同样的面板换成 v8 就能出线。
# 2) **图例不能用 {{label}} 模板**。实测 {{source}} / {{ .source }} / {{labels.source}} 三种写法都不会被替换，
#    于是同一面板里的多条序列共用一个图例文字、看起来像只有一条线。所以每个面板只放**一条序列**、
#    图例写固定文字，维度写进面板标题。
# 3) **不能用 rate() / increase() 配 OTLP CUMULATIVE 计数器**。实测 tencent 成功计数在 21:00:34 从 1 跳到 3、
#    原始点每 60s 一个（SQL 可查），但 `sum(rate(stock_quote_requests{outcome="success"}[5m]))` 在跳变后整个
#    5m 窗口里恒为 0；`sum(increase(...[10m]))` 同样恒为 0。唯一出现非零 rate 的时刻是**计数器回落**
#    （服务重启导致 eastmoney failure 3→1），也就是 rate 报的是伪增量。
#    后果很严重：可用性面板会恒为 0，「整体不可用」告警会误报。
#    所以这里改用两种不依赖 rate 的口径：
#      · 面板 = **累计值**（`sum(metric)` / 累计比值）——零空白、零假值，曲线掉下去就说明服务重启过；
#      · 告警 = **offset 差分**（`sum(m) - sum(m offset 10m)`，外层 clamp_min 到 0）——最近 N 分钟的真实增量，
#        重启归零只会得到负数、被 clamp 成 0，不会误报。
#
# 另外 query.config.step_value 必须给（否则前端发 step=0，后端会分片返回 SSE，前端只画第一片）。
function New-PromPanel {
    param(
        [string]$Id,
        [string]$Title,
        [string]$Promql,
        [string]$Legend,
        [string]$Stream,
        [int]$X,
        [int]$Y,
        [int]$I,
        [int]$W = 96,
        [int]$H = 12,
        [string]$Description = ''
    )
    return [ordered]@{
        id          = $Id
        type        = 'line'
        title       = $Title
        description = $Description
        config      = [ordered]@{ show_legends = $true; decimals = 4 }
        queryType   = 'promql'
        queries     = @(
            [ordered]@{
                query       = $Promql
                customQuery = $true
                fields      = [ordered]@{
                    stream      = $Stream
                    stream_type = 'metrics'
                    x           = @()
                    y           = @()
                    # v8 的 filter 是单个对象（v3 是数组），形状必须对，否则整个请求反序列化失败
                    filter      = [ordered]@{
                        type            = 'condition'
                        values          = @()
                        column          = [ordered]@{ field = ''; streamAlias = '' }
                        operator        = '='
                        value           = ''
                        logicalOperator = 'AND'
                        filterType      = 'condition'
                    }
                }
                config      = [ordered]@{ promql_legend = $Legend; step_value = '60' }
            }
        )
        layout      = [ordered]@{ x = $X; y = $Y; w = $W; h = $H; i = $I }
    }
}

# 可用性口径：success / (success + failure)，nodata 不进分母。
# 分母加 `> 0` 是为了「一个请求都没有」时返回空序列而不是 0/0 = NaN ——
# 后者会让「刚启动、还没流量」被误判成「可用性 0%」。
# 全部用累计值（不用 rate，理由见上面第 3 条）。实测累计可用性 = 0.75，与「3 成功 / 1 失败」一致。
$quoteAvailability = 'sum(stock_quote_requests{outcome="success"}) / (sum(stock_quote_requests{outcome=~"success|failure"}) > 0)'
$klineAvailability = 'sum(stock_kline_attempts{outcome="success"}) / (sum(stock_kline_attempts{outcome=~"success|failure"}) > 0)'
$quoteAvgMs = 'sum(stock_quote_duration_ms_sum) / (sum(stock_quote_duration_ms_count) > 0)'
$klineAvgMs = 'sum(stock_kline_duration_ms_sum) / (sum(stock_kline_duration_ms_count) > 0)'
$apiAvgMs = 'sum(stock_api_duration_ms_sum) / (sum(stock_api_duration_ms_count) > 0)'
$apiP95Ms = 'histogram_quantile(0.95, sum by (le) (stock_api_duration_ms_bucket))'
$cacheHitRatio = 'sum(stock_cache_requests{result="hit"}) / (sum(stock_cache_requests) > 0)'

$sourcePanels = @(
    (New-PromPanel -Id 'quote-total' -Title '行情累计请求（全部源）' -Stream 'stock_quote_requests' -I 1 -X 0 -Y 0 `
        -Promql 'sum(stock_quote_requests)' -Legend '累计请求' `
        -Description '自进程启动以来的累计值；曲线突然掉下去 = 服务重启过（计数器归零）')
    (New-PromPanel -Id 'quote-fail-all' -Title '行情累计失败（全部源）' -Stream 'stock_quote_requests' -I 2 -X 0 -Y 12 `
        -Promql 'sum(stock_quote_requests{outcome="failure"})' -Legend '累计失败' `
        -Description 'failure 才是源故障；nodata 是「源正常、这批票没数据」，不该算进来')
    (New-PromPanel -Id 'quote-fail-em' -Title '行情累计失败（东财）' -Stream 'stock_quote_requests' -I 3 -X 0 -Y 24 `
        -Promql 'sum(stock_quote_requests{source="eastmoney",outcome="failure"})' -Legend '东财累计失败')
    (New-PromPanel -Id 'quote-fail-tc' -Title '行情累计失败（腾讯）' -Stream 'stock_quote_requests' -I 4 -X 0 -Y 36 `
        -Promql 'sum(stock_quote_requests{source="tencent",outcome="failure"})' -Legend '腾讯累计失败')
    (New-PromPanel -Id 'quote-avail' -Title '行情累计可用性（全部源）' -Stream 'stock_quote_requests' -I 5 -X 0 -Y 48 `
        -Promql $quoteAvailability -Legend '可用性' `
        -Description 'success / (success + failure)，nodata 不进分母；累计口径')
    (New-PromPanel -Id 'kline-total' -Title 'K 线累计尝试（全部源）' -Stream 'stock_kline_attempts' -I 6 -X 0 -Y 60 `
        -Promql 'sum(stock_kline_attempts)' -Legend '累计尝试')
    (New-PromPanel -Id 'kline-fail-em' -Title 'K 线累计失败（东财）' -Stream 'stock_kline_attempts' -I 7 -X 0 -Y 72 `
        -Promql 'sum(stock_kline_attempts{source="东财",outcome="failure"})' -Legend '东财累计失败')
    (New-PromPanel -Id 'kline-fail-tc' -Title 'K 线累计失败（腾讯）' -Stream 'stock_kline_attempts' -I 8 -X 0 -Y 84 `
        -Promql 'sum(stock_kline_attempts{source="腾讯",outcome="failure"})' -Legend '腾讯累计失败')
    (New-PromPanel -Id 'kline-fail-proxy' -Title 'K 线累计失败（腾讯 proxy）' -Stream 'stock_kline_attempts' -I 9 -X 0 -Y 96 `
        -Promql 'sum(stock_kline_attempts{source="腾讯 proxy",outcome="failure"})' -Legend 'proxy 累计失败')
    (New-PromPanel -Id 'kline-avail' -Title 'K 线累计可用性（全部源）' -Stream 'stock_kline_attempts' -I 10 -X 0 -Y 108 `
        -Promql $klineAvailability -Legend '可用性')
    (New-PromPanel -Id 'cooldown-skips' -Title '冷却累计跳过（主动退避挡掉了多少次）' -Stream 'stock_source_cooldown_skips' -I 11 -X 0 -Y 120 `
        -Promql 'sum(stock_source_cooldown_skips)' -Legend '累计跳过' `
        -Description '持续增长说明主源在冷却、正在靠备源扛；它不计入成功率分母')
    (New-PromPanel -Id 'quote-latency' -Title '行情拉取累计平均耗时（ms）' -Stream 'stock_quote_duration_ms' -I 12 -X 0 -Y 132 `
        -Promql $quoteAvgMs -Legend '平均 ms')
    (New-PromPanel -Id 'kline-latency' -Title 'K 线拉取累计平均耗时（ms）' -Stream 'stock_kline_duration_ms' -I 13 -X 0 -Y 144 `
        -Promql $klineAvgMs -Legend '平均 ms')
)

$apiPanels = @(
    (New-PromPanel -Id 'api-total' -Title '股票接口累计请求（全部端点）' -Stream 'stock_api_requests' -I 21 -X 0 -Y 0 `
        -Promql 'sum(stock_api_requests)' -Legend '累计请求')
    (New-PromPanel -Id 'api-error' -Title '股票接口累计错误' -Stream 'stock_api_requests' -I 22 -X 0 -Y 12 `
        -Promql 'sum(stock_api_requests{outcome="error"})' -Legend '累计错误')
    (New-PromPanel -Id 'api-p95' -Title '股票接口累计 P95 耗时（ms）' -Stream 'stock_api_duration_ms_bucket' -I 23 -X 0 -Y 24 `
        -Promql $apiP95Ms -Legend 'P95 ms' `
        -Description '累计直方图分位数；慢请求阈值默认 2000ms（Stock:SlowRequestMs）')
    (New-PromPanel -Id 'api-avg' -Title '股票接口累计平均耗时（ms）' -Stream 'stock_api_duration_ms' -I 24 -X 0 -Y 36 `
        -Promql $apiAvgMs -Legend '平均 ms')
)

$cachePanels = @(
    (New-PromPanel -Id 'cache-hit' -Title '进程内缓存累计命中率' -Stream 'stock_cache_requests' -I 31 -X 0 -Y 0 `
        -Promql $cacheHitRatio -Legend '命中率' `
        -Description '行情 30s TTL；日 K 按「抓取时刻是否已收盘」分两档')
    (New-PromPanel -Id 'cache-total' -Title '缓存累计查询' -Stream 'stock_cache_requests' -I 32 -X 0 -Y 12 `
        -Promql 'sum(stock_cache_requests)' -Legend '累计查询')
)

$dashboard = [ordered]@{
    version     = 8
    title       = $DashboardTitle
    description = '由 tools/observability/openobserve-preset.ps1 预置；数据来自 Baihua.Stock Meter。可用性口径 = success / (success + failure)，nodata 不进分母。面板一律用**累计值**（v1.2.0 的 rate() 对 OTLP CUMULATIVE 计数器恒为 0），曲线掉下去 = 服务重启过；告警用 offset 差分看最近 N 分钟。'
    tabs        = @(
        [ordered]@{ tabId = 'sources'; name = '数据源'; panels = $sourcePanels },
        [ordered]@{ tabId = 'api'; name = '接口'; panels = $apiPanels },
        [ordered]@{ tabId = 'cache'; name = '缓存'; panels = $cachePanels }
    )
}

# ── 告警定义 ────────────────────────────────────────────────────────────
# PromQL 告警的求值方式是「把 promql_condition 的比较符拼到表达式后面」，
# 所以 promql 里**不要**自己写比较，否则会被再比较一次、把已经命中的序列过滤掉。
function New-PromqlAlert {
    param(
        [string]$Name,
        [string]$Description,
        [string]$StreamName,
        [string]$Promql,
        [string]$Operator,
        [double]$Value,
        [int]$PeriodMinutes = 10,
        [int]$FrequencyMinutes = 5,
        [int]$SilenceMinutes = 30
    )
    return [ordered]@{
        name              = $Name
        description       = $Description
        stream_type       = 'metrics'
        stream_name       = $StreamName
        is_real_time      = $false
        enabled           = $true
        query_condition   = [ordered]@{
            type             = 'promql'
            promql           = $Promql
            promql_condition = [ordered]@{ column = 'value'; operator = $Operator; value = $Value }
        }
        trigger_condition = [ordered]@{
            period         = $PeriodMinutes
            operator       = '>='
            threshold      = 1
            frequency      = $FrequencyMinutes
            frequency_type = 'minutes'
            silence        = $SilenceMinutes
        }
        destinations      = @($Destination)
        tags              = @('baihua', 'stock')
    }
}

$alerts = @(
    # 告警名**不能含空格**（OpenObserve 直接 400：name cannot contain space/quotes/#/?/&/%/:）
    #
    # 口径：**最近 N 分钟的增量**，用 offset 差分而不是 rate（rate 在 v1.2.0 上恒为 0，见上面第 3 条）。
    # 外层 clamp_min(…, 0) 是为了重启：计数器归零时差分是负数，不 clamp 会直接掉到阈值以下误报「不可用」。
    (New-PromqlAlert -Name '股票行情整体不可用' -StreamName 'stock_quote_requests' `
        -Promql '(clamp_min(sum(stock_quote_requests{outcome="success"}) - sum(stock_quote_requests{outcome="success"} offset 10m), 0)) / ((clamp_min(sum(stock_quote_requests{outcome=~"success|failure"}) - sum(stock_quote_requests{outcome=~"success|failure"} offset 10m), 0)) > 0)' `
        -Operator '<' -Value 0.5 `
        -Description '最近 10 分钟所有行情源加起来成功率低于 50%：选股 / 持仓市值 / 规则触发 / 卖出评估会同时失效。单个源挂掉由冷却兜底，不该触发这条；最近 10 分钟一个请求都没有时表达式返回空序列、不触发。')
    (New-PromqlAlert -Name '股票K线整体不可用' -StreamName 'stock_kline_attempts' `
        -Promql '(clamp_min(sum(stock_kline_attempts{outcome="success"}) - sum(stock_kline_attempts{outcome="success"} offset 10m), 0)) / ((clamp_min(sum(stock_kline_attempts{outcome=~"success|failure"}) - sum(stock_kline_attempts{outcome=~"success|failure"} offset 10m), 0)) > 0)' `
        -Operator '<' -Value 0.5 `
        -Description '最近 10 分钟三个 K 线源都拿不到数据：补录 / 回放 / 调参 / 区间收益 / 交易计划会一起退化成「按成本价估算」。')
    (New-PromqlAlert -Name '股票主源持续冷却中' -StreamName 'stock_source_cooldown_skips' `
        -Promql 'clamp_min(sum(stock_source_cooldown_skips) - sum(stock_source_cooldown_skips offset 15m), 0)' `
        -Operator '>' -Value 0 `
        -Description '最近 15 分钟冷却跳过仍在发生，说明主源还没恢复、可用性全押在备源上。备源再挂就是全失。')
    (New-PromqlAlert -Name '股票接口错误率偏高' -StreamName 'stock_api_requests' `
        -Promql '(clamp_min(sum(stock_api_requests{outcome="error"}) - sum(stock_api_requests{outcome="error"} offset 10m), 0)) / ((clamp_min(sum(stock_api_requests) - sum(stock_api_requests offset 10m), 0)) > 0)' `
        -Operator '>' -Value 0.1 `
        -Description '最近 10 分钟错误率超过 10%。')
    (New-PromqlAlert -Name '股票接口P95超过慢请求阈值' -StreamName 'stock_api_duration_ms_bucket' `
        -Promql 'histogram_quantile(0.95, sum by (le) (clamp_min(stock_api_duration_ms_bucket - stock_api_duration_ms_bucket offset 10m, 0)))' `
        -Operator '>' -Value 2000 `
        -Description '最近 10 分钟 P95 超过 2000ms（Stock:SlowRequestMs 默认值）。先看是行情慢还是算法慢；窗口内没有新请求时返回 NaN、与阈值比较为 false、不触发。')
)

# ── 执行 ────────────────────────────────────────────────────────────────
Write-Host "[preset] OpenObserve $BaseUrl（org=$Org，用户 $OpenObserveUser）"
$health = Invoke-OoApi -Method Get -Path '/healthz'
if (-not $health -or $health.status -ne 'ok') { throw "OpenObserve 不健康：$($health | ConvertTo-Json -Compress)" }

$allPromql = @()
foreach ($t in $dashboard.tabs) { foreach ($p in $t.panels) { $allPromql += $p.queries[0].query } }
foreach ($a in $alerts) { $allPromql += $a.query_condition.promql }

$bad = @()
foreach ($q in $allPromql) { if (-not (Test-Promql -Query $q)) { $bad += $q } }
if ($bad.Count -gt 0) {
    throw ("有 {0} 条 PromQL 在本实例上跑不通，已中止（不写入任何东西）：`n  {1}" -f $bad.Count, ($bad -join "`n  "))
}
Write-Host ("[preset] PromQL 校验通过（{0} 条）" -f $allPromql.Count)

# 目的地：给了 -WebhookUrl 就自己建/更新一个，省掉「先去界面建目的地」这一步。
# 幂等靠 name：PUT /api/{org}/alerts/destinations/{name} 不存在就建、存在就更新
# （列表项里没有 id，PUT/DELETE 都只能用 name 定位）。
if ($WebhookUrl) {
    if ($DryRun) {
        Write-Host ("[preset] DryRun：将建/更新目的地 {0} → {1}" -f $DestinationName, $WebhookUrl)
    }
    else {
        try {
            $destBody = [ordered]@{
                name            = $DestinationName
                type            = 'http'
                url             = $WebhookUrl
                method          = 'post'
                headers         = [ordered]@{}
                skip_tls_verify = $false
                # 必须带模板：本版 OpenObserve 的 schema 明说「无 template 的目的地会退化成
                # pipeline 目的地，不能给告警用」。实测不带也能存、也能 test_send，但真正触发时
                # 是否静默丢通知无法预判，所以老老实实绑内置内容模板 o2_default_content。
                template        = 'o2_default_content'
            }
            # PUT 只能更新（不存在就 404「Destination not found」），创建必须 POST 到集合；
            # 两者都以 name 定位（列表项里没有 id）。
            $destList = @(Invoke-OoApi -Method Get -Path "/api/$Org/alerts/destinations")
            $destExists = @($destList | Where-Object { $_.name -eq $DestinationName }).Count -gt 0
            if ($destExists) {
                $null = Invoke-OoApi -Method Put -Path ("/api/$Org/alerts/destinations/" + [uri]::EscapeDataString($DestinationName)) -Body $destBody
                Write-Host ("[preset] 目的地已更新：{0} → {1}" -f $DestinationName, $WebhookUrl)
            }
            else {
                $null = Invoke-OoApi -Method Post -Path "/api/$Org/alerts/destinations" -Body $destBody
                Write-Host ("[preset] 目的地已创建：{0} → {1}" -f $DestinationName, $WebhookUrl)
            }
            $Destination = @($DestinationName)
        }
        catch {
            $msg = $_.Exception.Message
            if ($msg -match 'SSRF') {
                throw ("目的地被 OpenObserve 的 SSRF 防护拒绝：{0}`n" -f $WebhookUrl) +
                      '内网/私有地址（127.0.0.1 / 192.168.x / 10.x / localhost）一律不可用，这是 OpenObserve 的安全策略，改脚本绕不过去。' +
                      '请用公网可达的 webhook（企业微信 / 飞书 / 钉钉机器人），或在 OpenObserve 里手工建好目的地后用 -Destination <名称> 挂上。'
            }
            throw
        }
    }
}

if ($DryRun) {
    Write-Host '[preset] DryRun：未写入。'
    Write-Host ("  仪表板：{0}（{1} 个面板）" -f $DashboardTitle, $allPromql.Count - $alerts.Count)
    foreach ($a in $alerts) { Write-Host ("  告警：{0}" -f $a.name) }
    return
}

# 仪表板：按 title 幂等
if (-not $SkipDashboard) {
    $list = Invoke-OoApi -Method Get -Path "/api/$Org/dashboards"
    $existing = @($list.dashboards | Where-Object { $_.title -eq $DashboardTitle })
    if ($existing.Count -gt 0) {
        $id = if ($existing[0].dashboardId) { $existing[0].dashboardId } else { $existing[0].dashboard_id }
        # OrderedDictionary 没有 Clone()，手工复制一份再补 dashboardId
        $body = [ordered]@{}
        foreach ($k in $dashboard.Keys) { $body[$k] = $dashboard[$k] }
        $body['dashboardId'] = $id
        # 更新走乐观并发：hash 必须作为**查询参数**传（不是 body 字段），
        # 且只能从单个仪表板的 GET 里拿（列表项里没有）。缺了直接 500「missing or invalid hash value」。
        $current = Invoke-OoApi -Method Get -Path "/api/$Org/dashboards/$id"
        $null = Invoke-OoApi -Method Put -Path ("/api/$Org/dashboards/$id" + '?hash=' + [uri]::EscapeDataString($current.hash)) -Body $body
        Write-Host ("[preset] 仪表板已更新：{0}（{1}）" -f $DashboardTitle, $id)
    }
    else {
        $null = Invoke-OoApi -Method Post -Path "/api/$Org/dashboards" -Body $dashboard
        Write-Host ("[preset] 仪表板已创建：{0}" -f $DashboardTitle)
    }
}

# 告警：按 name 幂等。逐条容错——一条失败不该让其余四条都建不出来，
# 最后统一报错，这样重跑时已经建好的会被更新而不是重复创建。
if (-not $SkipAlerts) {
    $failures = @()
    # 告警对象在目的地逻辑之前就构造好了（当时 $Destination 可能还是空的），这里按最终值重设一次。
    foreach ($a in $alerts) { $a.destinations = @($Destination) }
    $list = Invoke-OoApi -Method Get -Path "/api/v2/$Org/alerts"
    $items = @()
    if ($list.list) { $items = @($list.list) }
    foreach ($a in $alerts) {
        try {
            $existing = @($items | Where-Object { $_.name -eq $a.name })
            if ($existing.Count -gt 0) {
                # v2 列表项的 id 字段叫 alert_id（不是 id），用错会 PUT 到空路径 → 404「Organization not found」
                $id = if ($existing[0].alert_id) { $existing[0].alert_id } else { $existing[0].id }
                $null = Invoke-OoApi -Method Put -Path "/api/v2/$Org/alerts/$id" -Body $a
                Write-Host ("[preset] 告警已更新：{0}（{1}）" -f $a.name, $id)
            }
            else {
                $null = Invoke-OoApi -Method Post -Path "/api/v2/$Org/alerts" -Body $a
                Write-Host ("[preset] 告警已创建：{0}" -f $a.name)
            }
        }
        catch {
            Write-Warning ("[preset] 告警写入失败：{0}`n  {1}" -f $a.name, $_.Exception.Message)
            $failures += $a.name
        }
    }
    if ($Destination.Count -eq 0) {
        Write-Warning '告警未配置目的地：规则会正常求值并在界面里 firing，但不会通知任何人。用 -WebhookUrl <公网 URL> 让本脚本自己建目的地，或 -Destination <已有目的地名> 挂上。'
    }
    if ($failures.Count -gt 0) {
        throw ("有 {0} 条告警未能写入：{1}" -f $failures.Count, ($failures -join '、'))
    }
}

Write-Host '[preset] 完成。打开 http://127.0.0.1:5082 → Dashboards / Alerts 查看。'
