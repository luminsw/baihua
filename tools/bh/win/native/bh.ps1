#Requires -Version 5.1
<#
  baihua - Windows + dotnet native CLI（Windows 唯一形态，2026-11-25 起）
  Manages 2 .NET services (server/webui) as local processes + SQLite（单库 db\baihua.db）.

  Usage: bh <command> [args]（不带参数 = bh status）
    build [svc...]      dotnet publish to out/native/（开发仓库；部署包 apps\ 自包含产物不可 build）
                        ⚠ 会先停掉目标服务（Windows 无法覆盖运行中的 exe），编译完**不自动拉起**；
                        想编译后直接恢复服务请用 build-restart
    build-restart [svc...]  build + restart（编译后立即重启，可指定服务，默认全部；只改后端就 bh build-restart server）
    start [svc...]      start services（可指定服务，默认全部，按依赖顺序 server→webui）
    stop [svc...]       stop services（可指定服务，默认全部，逆依赖顺序）
    restart [svc...]    stop + start 指定服务（默认全部）
    update              git pull 最新代码 + 重建 + 重启（局域网机器一键升级）
    status [--json]     状态总览（端口/进程/OVMS/open-webui/访问地址）；--json 供 DSH 桥插件
    doctor [--json] [--fix]  本机体检：.NET / SQLite / 产物 / 端口 / lan / OVMS / open-webui
    backup [目录]       冷备份数据目录（默认 ~\.baihua，排除 bin/logs/models/venv）→ zip + .sha256（需先 bh stop）
    restore <zip> [-y]  恢复数据目录（旧目录改名 .pre-restore-<时间> 保留；需先 bh stop）
    autostart [on|off|status] 登录自启（用户级 Startup，执行 bh start；不需要管理员）
    logs <svc> [n]      tail 日志（默认 50 行；-f 跟随，-e 看 stderr）
    ovms [status|start|stop|restart|logs [n]]
                        本地模型服务 OVMS(:8000)：自动识别 wslc 容器 / Windows 服务 / 外部进程
    open-webui [install|start|stop|restart|status|logs [n]]
                        AI 对话页（wslc 容器 bh-open-webui，:8080；需 WSL >= 2.9.3，缺失仅降级）
    openobserve [install|start|stop|restart|status|logs [n]|preset [目的地|webhook]]
                        指标/日志后端（wslc 容器 bh-openobserve，:5082；缺失仅观测降级）
                        preset = 幂等预置「百花 · 股票模块可观测」仪表板 + 5 条告警；
                        第二个参数给 https:// 开头的是 webhook（自动建目的地并挂上，
                        必须是公网 URL——OpenObserve 的 SSRF 防护拒绝内网地址）
    dashboard [--no-open] [--no-start]
                        open browser with cli-token auto-login；WebUI 未运行时会先 bh start
                        （--no-start 只看不启）。同时打印带 cli-token 的登录链接
                        （5 分钟内有效，可粘贴到任意浏览器），--no-open 只打印不打开
    shortcut [--desktop|--startmenu|--all] [--remove]
                        生成「百花」快捷方式（默认桌面）：双击打开管理面板，无控制台窗口，
                        服务没起会自动拉起并自动登录；--remove 删除已生成的快捷方式
    open                open browser to http://localhost:5177
    help                this help

    退出码：0 = 成功；非 0 = 有服务没起来 / 没停下 / 服务名未知（脚本与 CI 可据此判断）
#>
# 不用 param()/CmdletBinding：子命令选项（-f / -e / --json / -Prebuilt / -U …）要原样透传，
# 而 CmdletBinding 会先把 `-e` 当 PowerShell 参数解析（与 -ErrorAction 二义性 → 直接报错）。
# 统一用自动变量 $args 收齐，再切成 command / arg1 / arg2 / 其余。
$ArgList = @($args)
$Command = if ($ArgList.Count -gt 0 -and -not [string]::IsNullOrWhiteSpace([string]$ArgList[0])) { [string]$ArgList[0] } else { 'status' }
$Arg1 = if ($ArgList.Count -gt 1) { [string]$ArgList[1] } else { '' }
$Arg2 = if ($ArgList.Count -gt 2) { [string]$ArgList[2] } else { '' }
$MoreArgs = @($ArgList | Select-Object -Skip 3)

$ErrorActionPreference = 'Stop'
# 全程按 UTF-8 收发中文。
# 一是输出侧：调用方不是传统 Windows 控制台时（Git Bash / MSYS，或输出被管道/文件接走），
# 不设 UTF-8 会把中文按 GBK 字节写出去。
# 二是输入侧（2026-12-18 修）：PowerShell 解码原生进程（dotnet publish / git）的 stdout/stderr
# 用的就是 [Console]::OutputEncoding。以前只在「输出被重定向」时才设，普通 Windows 控制台
# 默认是 GBK，于是 dotnet 的 UTF-8 中文被按 GBK 解成「姝ｅ湪纭畾…」这类乱码。
# dotnet / git 现在都按 UTF-8 输出，这里无条件设 UTF-8，两个方向一起对齐。
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
# 退出码累加器：任何「没起来 / 没停下 / 参数未知」都在这里记一笔，脚本末尾统一 exit。
# 以前末尾无条件 exit 0 —— 编译失败、服务没监听、外来进程占端口，调用方（脚本 / CI / DSH 桥）全看到 0。
$script:ExitCode = 0
$Root = Split-Path -Parent $PSCommandPath
$Root = Split-Path -Parent $Root
$Root = Split-Path -Parent $Root
$Root = Split-Path -Parent $Root
$Root = Split-Path -Parent $Root
$AppsDir = Join-Path $Root 'apps'
# 产物目录：部署包布局（<根>\apps\server\bh-server.exe，自包含 publish）优先，否则开发仓库 out\native
$OutDir = if (Test-Path (Join-Path $AppsDir 'server\bh-server.exe')) { $AppsDir } else { Join-Path $Root 'out\native' }
$IsPackageLayout = ($OutDir -eq $AppsDir)
$PidDir = Join-Path $OutDir 'pids'
$LogDir = Join-Path $OutDir 'logs'
# 数据目录：BAIHUA_DATA_HOME 可覆盖（默认 ~\.baihua）。不再读 BAIHUA_HOME——
# 部署包 install 设 BAIHUA_PKG_HOME 做包定位，与数据目录语义解耦（2026-11-25）；
# 服务进程内仍注入 BAIHUA_HOME=$DataHome（那是服务进程的数据目录语义，见 Start-One）。
$DataHome = if ($env:BAIHUA_DATA_HOME) { $env:BAIHUA_DATA_HOME } else { Join-Path $HOME '.baihua' }
$DbPath = Join-Path $DataHome 'db\baihua.db'

# 服务日志策略（BUG_BH_SERVER_LOG_LOCK，2026-11-30）：
# 启动前若 <svc>.log 超过阈值就先轮换成 <svc>.<时间戳>.log，只保留最近 $LogKeepRotated 份。
# 为什么需要：控制台重定向出来的日志是**单文件追加**，native 上跑几天就是百兆级，
# 编辑器/杀软/句柄持有者都会被这个体积放大成问题。BAIHUA_LOG_ROTATE_MB 可覆盖阈值。
$LogRotateBytes = if ($env:BAIHUA_LOG_ROTATE_MB) { [int64]$env:BAIHUA_LOG_ROTATE_MB * 1MB } else { [int64]64MB }
$LogKeepRotated = 5

# 合并后单一服务架构：server(8788) → webui(5177)
# server 承载家庭/AI/知识库三模块（进程内直调，无模块间 HTTP）
# server 绑 0.0.0.0（跨机入口：算力池 /mg/*、服务器互联）；webui 绑 127.0.0.1
$Services = @(
    @{ Name = 'server'; Project = 'services\Baihua.Server'; Exe = 'bh-server.exe'; Port = 8788 },
    @{ Name = 'webui';  Project = 'services\Baihua.Web';    Exe = 'bh-webui.exe';  Port = 5177 }
)

function Help-Text {
    # 头部 usage 注释块是唯一一份命令清单（不另写一份字面量，免得两处漂移）。
    # 旧实现是 `Get-Content | Select -First 48`：注释块一长就悄悄截断，而且正则 `^\s{4}[a-z]`
    # 只认「恰好 4 个空格 + 小写字母」，缩进更深的续行（openobserve preset 的 webhook 说明、
    # ovms / open-webui 的第二行）全被吞掉。现在读到 `#>` 为止，续行（4 个以上空格）一并输出。
    $usage = @()
    $inBlock = $false
    foreach ($l in @(Get-Content $PSCommandPath -TotalCount 200)) {
        if (-not $inBlock) { if ($l -match '^\s*Usage:') { $inBlock = $true }; continue }
        if ($l -match '^#>') { break }
        if ($l -match '^\s{4,}\S') { $usage += $l.TrimEnd() }
    }
    Write-Host 'bh - 百花 CLI（Windows native：dotnet 进程 + SQLite）'
    Write-Host ''
    Write-Host '每天用这几个:'
    Write-Host '  bh build-restart [svc]   编译并重启（只改后端 → bh build-restart server）'
    Write-Host '  bh status                状态总览（不带参数也是它；--json 给脚本/插件）'
    Write-Host '  bh logs <svc> [n] [-f]   看日志（默认 server 50 行；-f 跟随，-e 看 stderr）'
    Write-Host '  bh doctor [--fix]        本机体检（--fix 自动修可确定的问题）'
    Write-Host '  bh dashboard [--no-open] 打开管理面板（自动登录），并打印可粘贴到其它浏览器的登录链接'
    Write-Host '  bh shortcut [--all]      生成「百花」桌面快捷方式：双击打开（服务没起会自动拉起）'
    Write-Host ''
    Write-Host '全部命令:'
    foreach ($l in $usage) { Write-Host $l }
}

function Ensure-Dotnet {
    if (Get-Command dotnet -ErrorAction SilentlyContinue) {
        $sdks = @(& dotnet --list-sdks 2>$null)
        if (@($sdks | Where-Object { $_.Trim() -match '^11\.' }).Count -gt 0) { return }
    }
    Write-Host '[deps] .NET SDK 11 缺失，自动安装（winget install Microsoft.DotNet.SDK.11）...'
    & winget install --id Microsoft.DotNet.SDK.11 --accept-source-agreements --accept-package-agreements --silent
    if ($LASTEXITCODE -ne 0) {
        Write-Host '[deps] winget 安装失败，请手动安装 .NET SDK 11: https://dotnet.microsoft.com/download'
        exit 1
    }
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
    Write-Host '[deps] .NET SDK 安装完成'
}

function Get-HostLanIp {
    # 取"默认路由所在网卡"的 IPv4 —— 手机/局域网设备要访问的是这个地址。
    # 只按私有地址正则会把 WSL 的 vEthernet（172.30.208.1）误当成宿主 IP，必须排除虚拟网卡。
    try {
        $route = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction Stop |
            Sort-Object RouteMetric | Select-Object -First 1
        if ($route) {
            $ip = (Get-NetIPAddress -AddressFamily IPv4 -InterfaceIndex $route.InterfaceIndex -ErrorAction Stop |
                Select-Object -First 1).IPAddress
            if ($ip -and $ip -notmatch '^127\.') { return $ip }
        }
    } catch { }
    $ips = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object {
        $_.IPAddress -match '^(192\.168|10\.|172\.(1[6-9]|2\d|3[01]))\.' -and
        $_.InterfaceAlias -notmatch 'WSL|Hyper-V|vEthernet|Loopback'
    } | Select-Object -ExpandProperty IPAddress
    if ($ips) { return $ips[0] }
    return ''
}

# ---- 完整性标签守卫 ----
# 背景：Windows 按 .exe 文件的完整性标签决定进程令牌的 IL。若构建产物落在带 Low 标签的目录里
# （沙箱类工具，例如 DSH 的 Windows 沙箱，会给工作区打 Low 标签好让受限令牌能写），
# out\native 下的 bh-server.exe 一启动就是 Low IL：读文件正常，写 %TEMP% / ~\.baihua 全部
# "Access denied"（知识库写笔记、索引快照、自动备份全灭）。详见 docs/PLAN_NATIVE_CELL.md。
function Get-IntegrityLabel([string]$path) {
    if (-not (Test-Path $path)) { return '' }
    $line = (& icacls $path 2>$null | Where-Object { $_ -match 'Mandatory Level' } | Select-Object -First 1)
    if (-not $line) { return '' }
    if ($line -match 'Low Mandatory') { return 'Low' }
    if ($line -match 'Medium Mandatory') { return 'Medium' }
    if ($line -match 'High Mandatory') { return 'High' }
    return 'Other'
}

function Repair-LowIntegrityLabel([string]$path, [switch]$Quiet) {
    if (-not (Test-Path $path)) { return }
    if ((Get-IntegrityLabel $path) -ne 'Low') { return }

    if (-not $Quiet) {
        Write-Host "[integrity] $path 带 Low 完整性标签：从这里启动的 exe 会以 Low IL 运行" -ForegroundColor Yellow
        Write-Host "[integrity] 后果是「能读不能写」：写 $env:TEMP、$DataHome 全部 Access denied" -ForegroundColor Yellow
        Write-Host "[integrity] 正在改为 Medium …" -ForegroundColor Yellow
    }
    & icacls $path /setintegritylevel '(OI)(CI)Medium' 2>$null | Out-Null
    if ((Get-IntegrityLabel $path) -eq 'Low') {
        Write-Warning "[integrity] 自动修复失败（本进程可能就运行在低完整性沙箱里）。请在普通终端执行："
        Write-Warning "            icacls `"$path`" /setintegritylevel (OI)(CI)Medium"
    } elseif (-not $Quiet) {
        Write-Host "[integrity] 已改为 Medium（不影响其余目录）"
    }
}

function Get-BytesFingerprint([byte[]]$bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($bytes)) } finally { $sha.Dispose() }
}

function Invoke-Build {
    param([string[]]$Names = @(), [switch]$WillRestart)
    if ($IsPackageLayout) {
        throw '[build] 部署包形态（apps\ 自包含产物）无需编译；更新请重新下载部署包并 bh install'
    }
    Ensure-Dotnet
    # 不要再套 @()：Resolve-ServiceList 已保证返回数组，套了会把它变成「1 个元素且该元素是数组」
    $targets = Resolve-ServiceList $Names
    if ($targets.Count -eq 0) { return }
    if ($targets.Count -eq $Services.Count) {
        Write-Host '[build] all services'
    } else {
        Write-Host "[build] targets: $($targets.Name -join ', ')"
    }
    if (-not $WillRestart) {
        Write-Host '[build] 编译期间服务照常运行；只在产物切进运行位置前短暂停服，编译完不会自动拉起' -ForegroundColor DarkYellow
        Write-Host '       想编译后直接恢复服务请用: bh build-restart' -ForegroundColor DarkGray
    }

    $stageDir = Join-Path $OutDir '.next'

    # 第一步：只往暂存区发布，全程不碰正在运行的服务。
    # 旧实现是「先停服 → 再 publish」，整个编译期（十几秒）用户都打不开百花，
    # 而且编译失败就变成「服务停了、新版本也没有」。Windows 确实不能 rename 运行中的 exe，
    # 但那只影响最后的切换，不影响先产出新产物。
    foreach ($svc in $targets) {
        Write-Host "[build] $($svc.Name) ..."
        $proj = Join-Path $Root $svc.Project
        $svcOut = Join-Path $stageDir $svc.Name
        if (Test-Path $svcOut) { Remove-Item $svcOut -Recurse -Force }
        New-Item -ItemType Directory -Path $svcOut -Force | Out-Null

        # ⚠ PowerShell 5.1 在 $ErrorActionPreference='Stop' 下会把「2>&1 重定向进来的原生 stderr」
        # 当成终止性错误（NativeCommandError）—— dotnet 一条警告就能让整次 build 半路炸掉。
        # 所以这类调用必须局部放宽 EAP，只按退出码判成败。
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $out = & dotnet publish $proj -c Release -r win-x64 --self-contained false -o $svcOut 2>&1 | ForEach-Object { Write-Host $_; $_ }
            $publishCode = $LASTEXITCODE
        } finally { $ErrorActionPreference = $prevEap }
        if ($publishCode -ne 0) { throw "publish failed: $($svc.Name)`n$($out | Select-Object -Last 6)" }

        # 运行目录里的 appsettings.json 是用户真正在用的那份（端口、密钥、备份目录都在里面）。
        # 产物切进去时会用它顶掉暂存区里的模板——所以这里必须先把真实配置带进暂存区，
        # 否则一比较「live 与 stage 不同」就无从谈起，用户改过的配置会随旧产物一起被删掉。
        # 注意 $svcOut 现在是暂存目录：凡是拿它拼配置路径的地方都要跟着变，别退回 $OutDir。
        $liveCfg = Join-Path (Join-Path $OutDir $svc.Name) 'appsettings.json'
        $stageCfg = Join-Path $svcOut 'appsettings.json'
        if ((Test-Path $liveCfg) -and (Test-Path $stageCfg)) {
            $liveBytes = [System.IO.File]::ReadAllBytes($liveCfg)
            $stageBytes = [System.IO.File]::ReadAllBytes($stageCfg)
            if ((Get-BytesFingerprint $liveBytes) -ne (Get-BytesFingerprint $stageBytes)) {
                Copy-Item $stageCfg "$stageCfg.new" -Force
                [System.IO.File]::WriteAllBytes($stageCfg, $liveBytes)
                Write-Host "[$($svc.Name)] 沿用运行目录里的 appsettings.json；模板另存为 $stageCfg.new" -ForegroundColor DarkGray
            }
        }

        # 产物自证：与 mac/linux 的 .build-commit 同构。
        # `bh status --json` 的 imageCommit 必须报「这套产物是哪个提交编的」，
        # 不能和仓库 HEAD 混为一谈——第 4 轮 mac 上就是因此把旧产物当成新版本验了。
        $marker = Join-Path $svcOut '.build-commit'
        $eapMarker = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $gc = (git -C $Root rev-parse --short HEAD 2>$null | Select-Object -First 1)
            $gb = (git -C $Root rev-parse --abbrev-ref HEAD 2>$null | Select-Object -First 1)
        } finally { $ErrorActionPreference = $eapMarker }
        if (-not $gc) { $gc = 'unknown' }
        if (-not $gb) { $gb = 'unknown' }
        Set-Content -LiteralPath $marker -Encoding utf8 -Value @(
            "commit=$gc",
            "branch=$gb",
            "builtAt=$((Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ'))"
        )
    }

    # 第二步：产物齐了才停服，停的时间只覆盖切换本身。
    # $null = ：Stop-One 的 bool 返回值不能漏进管道（否则 `bh build` 会在日志里打印一行 "True"）
    for ($i = $targets.Count - 1; $i -ge 0; $i--) { $null = Stop-One $targets[$i] }
    foreach ($svc in $targets) {
        if (-not (Wait-PortClosed $svc.Port 15)) {
            Write-Warning "[$($svc.Name)] port $($svc.Port) 15s 内未释放（有残留进程？请检查）"
        }
    }

    foreach ($svc in $targets) {
        $live = Join-Path $OutDir $svc.Name
        $stage = Join-Path $stageDir $svc.Name
        $old = Join-Path $OutDir ".old-$($svc.Name)"
        if (-not (Test-Path $stage)) { throw "[$($svc.Name)] 暂存产物缺失：$stage" }
        if (Test-Path $old) { Remove-Item $old -Recurse -Force }
        # 进程刚退出时 exe 映像句柄有时还被持有几百毫秒：Move 失败就短暂重试。
        # 一次失败就把整个 build 判死，现场表现是「停在切换、服务没起来、build 报错退出」。
        $movedOld = $false
        if (Test-Path $live) {
            $ok = $false
            for ($try = 1; $try -le 20; $try++) {
                try { Move-Item -LiteralPath $live -Destination $old -Force -ErrorAction Stop; $ok = $true; break }
                catch { Start-Sleep -Milliseconds 300 }
            }
            if (-not $ok) { throw "[$($svc.Name)] 旧产物移不走（仍被占用）：$live" }
            $movedOld = $true
        }
        try {
            # 测试钩子：让下面这一步因「源缺失」失败，从而走进真实的回滚分支。
            # 必须放在 try 内：Rename 自己失败（例如上一次注入的目录还在）时也要回滚，
            # 否则 live 已被移走、产物目录空缺，服务直接起不来。
            if ($env:BH_SWAP_FAIL -eq $svc.Name) {
                $injected = "$stage.injected"
                if (Test-Path $injected) { Remove-Item $injected -Recurse -Force }
                Rename-Item -LiteralPath $stage -NewName "$($svc.Name).injected" -Force
            }
            Move-Item -LiteralPath $stage -Destination $live -Force
        } catch {
            if ($movedOld -and -not (Test-Path $live)) { Move-Item -LiteralPath $old -Destination $live -Force }
            throw "[$($svc.Name)] 切换产物失败，已回滚到上一版本：$_"
        }
        if ($movedOld) { Remove-Item $old -Recurse -Force }
        # 产物若继承到 Low 标签，exe 会以 Low IL 启动（能读不能写）；切换后再校正
        Repair-LowIntegrityLabel $live
    }
    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
    Write-Host "[build] done -> $OutDir"
}

# ---- 防火墙：按端口判断是否已放行 -------------------------------------------
# 历史坑：这条检测写死过规则名。规则显示名随服务改名换过几轮
# （TaskRunner → Baihua Family 8788 → Baihua Server 8788），于是在「8788 其实已被
# 旧规则放行」的机器上，`bh update` 仍报「放行失败（需要管理员权限）」——误报，
# 还让人以为局域网/手机入口不通。
# 现在按端口判定：枚举入站规则，看有没有覆盖该 TCP 端口的 allow 规则；
# 顺带能区分真故障：规则存在但被禁用（disabled）、被 block 规则拦住（blocked）。
function Get-FirewallPortState([int]$Port) {
    $res = [pscustomobject]@{
        State        = 'unknown'
        AllowRule    = $null
        DisabledRule = $null
        BlockRule    = $null
        Detail       = ''
    }
    try {
        $fw = New-Object -ComObject HNetCfg.FwPolicy2
        foreach ($r in $fw.Rules) {
            if ([int]$r.Direction -ne 1) { continue }              # 1 = 入站
            $proto = [int]$r.Protocol
            if ($proto -ne 6 -and $proto -ne 256) { continue }     # 6 = TCP、256 = 任意
            $ports = @(([string]$r.LocalPorts) -split ',')
            $hit = $false
            foreach ($p in $ports) {
                if ($p.Trim() -eq [string]$Port) { $hit = $true; break }
            }
            if (-not $hit) { continue }
            $name = [string]$r.Name
            if ([int]$r.Action -eq 0) {                            # 0 = 拦截（拦优先于放行）
                if (-not $res.BlockRule) { $res.BlockRule = $name }
                continue
            }
            if (-not $r.Enabled) {
                if (-not $res.DisabledRule) { $res.DisabledRule = $name }
                continue
            }
            if (-not $res.AllowRule) { $res.AllowRule = $name }
        }
    } catch {
        $res.State = 'unknown'
        $res.Detail = $_.Exception.Message
        return $res
    }
    if ($res.BlockRule) {
        $res.State = 'blocked'
    } elseif ($res.AllowRule) {
        $res.State = 'allowed'
    } elseif ($res.DisabledRule) {
        $res.State = 'disabled'
    } else {
        $res.State = 'missing'
    }
    return $res
}

function Update-Services {
    Write-Host '[update] git pull origin main ...'
    git -C $Root pull origin main
    if ($LASTEXITCODE -ne 0) { throw 'git pull 失败，请检查网络/代理' }
    Invoke-Build -WillRestart
    Start-Services
    # 防火墙：按端口判定（见 Get-FirewallPortState 的头注释），不认规则名
    $fwState = Get-FirewallPortState 8788
    if ($fwState.State -eq 'allowed') {
        Write-Host ('[update] 防火墙 TCP 8788 已放行（规则：' + $fwState.AllowRule + '）')
    } elseif ($fwState.State -eq 'blocked') {
        Write-Warning ('[update] 防火墙存在入站拦截规则「' + $fwState.BlockRule + '」，放行不会生效（拦优先于放）；' +
            '需要局域网算力池/互联时请先确认并删除该规则')
    } else {
        if ($fwState.State -eq 'disabled') {
            Write-Host ('[update] 防火墙规则「' + $fwState.DisabledRule + '」存在但被禁用 → 尝试启用')
            netsh advfirewall firewall set rule name="$($fwState.DisabledRule)" new enable=yes | Out-Null
        } else {
            netsh advfirewall firewall add rule name='Baihua Server 8788' dir=in action=allow protocol=TCP localport=8788 | Out-Null
        }
        if ($LASTEXITCODE -eq 0) {
            Write-Host '[update] 已放行防火墙 TCP 8788（局域网算力池/互联入口）'
        } else {
            Write-Warning '[update] 放行防火墙 TCP 8788 失败（需要管理员权限），局域网算力池/互联可能不可达；管理员终端执行 bh doctor --fix'
        }
    }
    # open-webui（wslc 容器 bh-open-webui，:8080）：容器已创建就保持运行；未安装只提示。
    $owState = Get-OpenWebUiContainerState
    if ($owState -eq 'running') {
        Write-Host '[update] open-webui 已在运行（:8080）'
    } elseif ($owState) {
        Write-Host '[update] open-webui 容器未运行 → 启动'
        Start-OpenWebUi
    } else {
        Write-Warning '[update] open-webui 容器未安装，跳过（需要时执行: bh open-webui install）'
    }
    $LASTEXITCODE = 0
    Write-Host '[update] done'
}

function Get-PidFile($name) { Join-Path $PidDir "$name.pid" }

<#
    本机监听端口集合（一次 .NET 枚举，毫秒级；不做缓存：Wait-Port 需要每次拿最新状态）。

    只收「回环可达」的绑定：通配地址（0.0.0.0 / ::）或明确的回环地址 —— 与旧实现
    「连 127.0.0.1:port」语义一致（server 绑 0.0.0.0、webui 绑 127.0.0.1 都命中）。
#>
function Get-ListeningPortSet {
    $set = @{}
    try {
        $listeners = [System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
        foreach ($ep in $listeners) {
            $addr = $ep.Address
            if ($addr.Equals([System.Net.IPAddress]::Any) -or
                $addr.Equals([System.Net.IPAddress]::IPv6Any) -or
                [System.Net.IPAddress]::IsLoopback($addr)) {
                $set[[int]$ep.Port] = $true
            }
        }
    } catch { }
    return $set
}

function Test-PortOpen($port) {
    # ⚠️ 不要改回 TcpClient.Connect：部分机器（有防火墙/WFP 过滤时）对**未监听**的回环端口
    # 不返回 RST 而是一直等到超时，实测 ~2.05s/次；`bh status` 要探 4 个端口 → 6s+，
    # 而 DSH 插件是同步拿这个结果（历史版本 spawnSync）→ 整个 harness 卡 6s。
    # 端口枚举一次只要 ~30ms，且 4 个端口复用同一实现总耗时仍是 ~30ms。
    return (Get-ListeningPortSet).ContainsKey([int]$port)
}

function Wait-Port($port, $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-PortOpen $port) { return $true }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

function Wait-PortClosed($port, $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if (-not (Test-PortOpen $port)) { return $true }
        Start-Sleep -Milliseconds 300
    }
    return $false
}

function Wait-ProcessExit($pid2, $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if (-not (Get-Process -Id $pid2 -ErrorAction SilentlyContinue)) { return $true }
        Start-Sleep -Milliseconds 200
    }
    return $false
}

# ---- OpenVINO Model Server（OVMS，REST :8000）----
# OVMS 的宿主形态会变，bh 不再假设只有「Windows 服务」一种：
#   wslc     WSL3 容器 ovms-gpu（现行形态，2026-11-15 起；wslc.exe 随 WSL3 提供）
#   service  Windows SCM 服务 ovms（历史形态，已卸载，仍兼容）
#   process  只是某个进程占着 :8000（bh 不代为 kill，只报 pid）
# 运行手册：%BAIHUA_HOME%\ovms\README.md
$OpenVinoServiceName = 'ovms'
$OpenVinoPort = 8000
$OvmsContainerName = 'ovms-gpu'
$OvmsUrl = 'http://127.0.0.1:' + $OpenVinoPort

function Get-OpenVinoHostService {
    Get-Service -Name $OpenVinoServiceName -ErrorAction SilentlyContinue
}

# wslc 只探一次（status / doctor / ovms 子命令复用，避免反复 Get-Command）
$script:WslcExe = $null
function Get-WslcExe {
    if ($null -eq $script:WslcExe) {
        $c = Get-Command wslc -ErrorAction SilentlyContinue
        $script:WslcExe = if ($c) { $c.Source } else { '' }
    }
    return $script:WslcExe
}

# wslc 调用外壳：EAP 局部放宽（PS 5.1 会把 stderr 当终止错误），只按退出码判成败
function Invoke-WslcAllowFail {
    param([string[]]$WslcArgs)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $out = & wslc @WslcArgs 2>&1 | Out-String
    $code = $LASTEXITCODE
    $ErrorActionPreference = $prev
    return [pscustomobject]@{ ExitCode = $code; Output = $out }
}

# 从 `wslc container inspect` 的 JSON 文本取容器状态：running / exited / created / ...
# 注意：有 healthcheck 的容器（open-webui）输出里**第一个** `"Status"` 是 Health.Status（healthy/…），
# 真正的状态在 State 块里（Running 布尔 + Status 字符串），必须先锚定 State 块再取。
function Get-WslcContainerStateFromInspect {
    param([string]$InspectText)
    $stateBlock = if ($InspectText -match '(?s)"State"\s*:\s*\{(.*)') { $matches[1] } else { $InspectText }
    if ($stateBlock -match '"Running"\s*:\s*true') { return 'running' }
    if ($stateBlock -match '"Running"\s*:\s*false') {
        if ($stateBlock -match '"Status"\s*:\s*"([a-zA-Z]+)"') { return $matches[1].ToLower() }
        return 'exited'
    }
    return ''
}

# 容器状态：running / exited / created / paused / dead；'' = 没有这个容器
# 不用 `wslc list --format json`：它把 Command 字段截断成非法 JSON（含孤立代理字符），
# ConvertFrom-Json 会直接抛错；inspect 的输出是逐行 JSON 文本，用正则取状态最稳（且不受控制台代码页影响）。
function Get-OvmsContainerState {
    if (-not (Get-WslcExe)) { return '' }
    $r = Invoke-WslcAllowFail @('container', 'inspect', $OvmsContainerName)
    if ($r.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($r.Output)) { return '' }
    return Get-WslcContainerStateFromInspect $r.Output
}

function Get-OvmsModels {
    try {
        $r = Invoke-RestMethod -Uri ($OvmsUrl + '/v1/models') -TimeoutSec 3
        return @($r.data | ForEach-Object { $_.id })
    } catch { return @() }
}

# OVMS 现况：形态（wslc / service / process / none）+ 容器状态 + 模型列表
function Get-OvmsState {
    param([switch]$SkipModels)
    $container = Get-OvmsContainerState
    $svc = Get-OpenVinoHostService
    $portOpen = Test-PortOpen $OpenVinoPort
    $engine = 'none'
    if ($container) { $engine = 'wslc' }
    elseif ($svc) { $engine = 'service' }
    elseif ($portOpen) { $engine = 'process' }
    $models = @()
    if ($portOpen -and -not $SkipModels) { $models = Get-OvmsModels }
    $ownerPid = 0
    if ($portOpen -and $engine -eq 'process') {
        $p = Get-PortOwnerProcess $OpenVinoPort
        if ($p) { $ownerPid = $p.Id }
    }
    return [pscustomobject]@{
        Engine = $engine
        Container = $OvmsContainerName
        ContainerState = $container
        ServiceStatus = if ($svc) { $svc.Status.ToString() } else { '' }
        Models = $models
        OwnerPid = $ownerPid
        PortOpen = $portOpen
        Url = $OvmsUrl
    }
}

function Show-OvmsStatus {
    $st = Get-OvmsState
    Write-Host '[ovms] 本地模型服务（OVMS，REST :8000）'
    $engineText = switch ($st.Engine) {
        'wslc'    { 'wslc 容器 ' + $st.Container + '（' + $st.ContainerState + '）' }
        'service' { 'Windows 服务 ' + $OpenVinoServiceName + '（' + $st.ServiceStatus + '）' }
        'process' { '外部进程 pid ' + $st.OwnerPid + '（不是 bh 管的）' }
        default   { '未安装' }
    }
    Write-Host ('[ovms] 形态: ' + $engineText)
    if ($st.PortOpen) {
        $models = if ($st.Models.Count -gt 0) { $st.Models -join ', ' } else { '（/v1/models 没返回模型）' }
        Write-Host ('[ovms] 状态: RUNNING  ' + $st.Url + '  模型: ' + $models)
    } else {
        Write-Host '[ovms] 状态: STOPPED'
    }
    if ($st.Engine -eq 'none') {
        Write-Host '[ovms] 提示: 本机还没装 OVMS；参考 %BAIHUA_HOME%\ovms\README.md 用 wslc 起 GPU 容器'
    } elseif ($st.Engine -eq 'wslc' -and $st.ContainerState -ne 'running') {
        Write-Host '[ovms] 提示: bh ovms start 拉起容器'
    }
}

function Start-Ovms {
    $st = Get-OvmsState -SkipModels
    switch ($st.Engine) {
        'wslc' {
            if ($st.ContainerState -eq 'running') { Write-Host ('[ovms] 容器 ' + $st.Container + ' 已在运行：' + $st.Url); return }
            $boot = Join-Path $DataHome 'ovms\start-ovms-wslc.ps1'
            if (Test-Path $boot) {
                # 优先用机器自带的拉起脚本：内含端口占用检查 + 等所有模型就绪
                Write-Host ('[ovms] 启动容器 ' + $st.Container + '（' + $boot + '）...')
                $shellExe = if (Get-Command pwsh -ErrorAction SilentlyContinue) { 'pwsh' } else { 'powershell' }
                $bootOut = @(& $shellExe -NoProfile -ExecutionPolicy Bypass -File $boot 2>&1 | ForEach-Object { "$_" })
                $bootOut | Where-Object { $_ -and $_.Trim() } | ForEach-Object { Write-Host ('  ' + $_) }
                if ($LASTEXITCODE -ne 0) {
                    # 把脚本自己给的原因带出来（如「缺少模型注册清单：…」「注册清单引用了不存在的模型目录：…」），
                    # 否则调用方（本地模型页 / AI 桥）只能看到「退出码 1」，无从判断该改什么。
                    $reason = ''
                    for ($i = $bootOut.Count - 1; $i -ge 0; $i--) {
                        if ($bootOut[$i] -and $bootOut[$i].Trim()) { $reason = $bootOut[$i].Trim(); break }
                    }
                    if ($reason) { Write-Warning ('[ovms] 拉起脚本失败（退出码 ' + $LASTEXITCODE + '）：' + $reason) }
                    else { Write-Warning ('[ovms] 拉起脚本退出码 ' + $LASTEXITCODE + '（详见 %BAIHUA_HOME%\ovms\README.md）') }
                    return
                }
            } else {
                Write-Host ('[ovms] 启动容器 ' + $st.Container + ' ...')
                & wslc start $st.Container | Out-Null
                if ($LASTEXITCODE -ne 0) { Write-Warning '[ovms] wslc start 失败'; return }
            }
            # 固定接入 bh-net：server/open-webui 容器用容器名 http://ovms-gpu:8000 访问，
            # 不依赖每次启动都会变化的 WSL 宿主 IP（已连接时该命令会报错，忽略即可）
            $null = Invoke-WslcAllowFail @('network', 'connect', 'bh-net', $st.Container)
            if (Wait-Port $OpenVinoPort 120) {
                Write-Host ('[ovms] 就绪：' + $st.Url + '（模型：' + ((Get-OvmsModels) -join ', ') + '）')
            } else {
                Write-Warning ('[ovms] 120s 内 :' + $OpenVinoPort + ' 未就绪（bh ovms logs 看日志）')
            }
        }
        'service' {
            try {
                Start-Service -Name $OpenVinoServiceName -ErrorAction Stop
                Write-Host ('[ovms] 已启动 Windows 服务 ' + $OpenVinoServiceName)
            } catch {
                Write-Warning ('[ovms] 启动 Windows 服务失败：' + $_.Exception.Message + '（需要管理员）')
            }
        }
        'process' {
            Write-Warning ('[ovms] :' + $OpenVinoPort + ' 已被外部进程 pid ' + $st.OwnerPid + ' 占用：bh 不接管，请自行管理')
        }
        default {
            Write-Warning ('[ovms] 本机没有 OVMS（既无 ' + $OvmsContainerName + ' 容器，也无 ' + $OpenVinoServiceName + ' 服务）')
            Write-Warning '[ovms] 安装/重建参考 %BAIHUA_HOME%\ovms\README.md；不装也能启动百花（AI 功能降级）'
        }
    }
}

function Stop-Ovms {
    $st = Get-OvmsState -SkipModels
    switch ($st.Engine) {
        'wslc' {
            if ($st.ContainerState -ne 'running') { Write-Host ('[ovms] 容器 ' + $st.Container + ' 未在运行（' + $st.ContainerState + '）'); return }
            Write-Host ('[ovms] 停止容器 ' + $st.Container + ' ...')
            & wslc stop $st.Container | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Warning '[ovms] wslc stop 失败'; return }
            if (Wait-PortClosed $OpenVinoPort 30) { Write-Host '[ovms] 已停止（容器与模型文件还在，bh ovms start 可恢复）' }
            else { Write-Warning ('[ovms] :' + $OpenVinoPort + ' 30s 内仍在监听') }
        }
        'service' {
            try {
                Stop-Service -Name $OpenVinoServiceName -Force -ErrorAction Stop
                Write-Host ('[ovms] 已停止 Windows 服务 ' + $OpenVinoServiceName)
            } catch {
                Write-Warning ('[ovms] 停止 Windows 服务失败：' + $_.Exception.Message + '（需要管理员）')
            }
        }
        'process' {
            Write-Warning ('[ovms] :' + $OpenVinoPort + ' 是外部进程 pid ' + $st.OwnerPid + '，bh 不代为 kill；确需停止：taskkill /PID ' + $st.OwnerPid + ' /F')
        }
        default { Write-Host '[ovms] 本机没有 OVMS，无需停止' }
    }
}

function Invoke-OvmsLogs([int]$n = 50) {
    $st = Get-OvmsState -SkipModels
    switch ($st.Engine) {
        'wslc' { & wslc logs --tail $n $st.Container }
        default {
            $f = Get-ChildItem (Join-Path $DataHome 'ovms\*.log') -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($f) { Get-Content $f.FullName -Tail $n; return }
            Write-Host '[ovms] 没有可读日志（当前不是 wslc 容器形态）'
        }
    }
}

function Invoke-OvmsCommand {
    $sub = if ($Arg1) { $Arg1.ToLower() } else { 'status' }
    switch ($sub) {
        'start'   { Start-Ovms }
        'stop'    { Stop-Ovms }
        'restart' { Stop-Ovms; Start-Ovms }
        'logs'    { $n = 50; if ($Arg2) { $n = [int]$Arg2 }; Invoke-OvmsLogs $n }
        default   { Show-OvmsStatus }
    }
}

# ---- 静默启动器（GUI 子系统的小 exe）-----------------------------------------
# 计划任务 / Explorer 在用户会话里起控制台程序 → 一定会分配控制台窗口；`powershell -WindowStyle Hidden`
# 只是"先创建再隐藏"，实测仍会露出窗口（2026-11-15、11-17 两次用户反馈黑框）。
# 换成一个 WindowsApplication（GUI 子系统）外壳：它自身没有控制台，再用 CreateNoWindow
# 起子进程并 WaitForExit —— 全程没有任何窗口可闪，也不需要 VBScript。
#
# 三种调用方式（都保持"父进程一直等到子进程退出"的语义，任务/快捷方式因此继续持有服务）：
#   bh-launch.exe <script.cmd> [workdir]            → cmd /c <script.cmd>（服务启动用）
#   bh-launch.exe --ps1 <script.ps1> [args...]      → powershell -File <script> <args>（自启/open-webui 用）
#   bh-launch.exe --log <exe> <log> <errlog> [dir]  → 启动器自己打开日志，把句柄交给 <exe> 当
#                                                     stdout/stderr（服务启动用，见下）
#
# 为什么日志改由启动器打开（docs/BUG_BH_SERVER_LOG_LOCK.md 的根治点）：
# 旧实现是 cmd 的 `>> server.log 2>> server.log.err`。cmd 打开重定向文件时用的是**可继承**的句柄，
# 且共享模式是「只允许别的进程读」；服务进程派生出去的子孙（ComfyUI 的 python、wslc、git、
# openclaw…）每个都持有一份句柄拷贝。服务被 Stop-Process -Force 强杀后子孙还活着 → 日志被永久
# 占住：下一次 `>>` 直接打不开（cmd 只把错误写进它自己的 stderr，bh 看不到），服务进程压根没起来，
# 健康检查只能空等 60 秒报 `port not ready in 60s`。
# 改成启动器用 FileShare.ReadWrite|Delete 打开后：即便句柄仍被子孙继承，后续的追加 / 改名 / 删除
# 都不再被挡，启动不会再因为"日志被占用"而失败（旧文件被旧版本句柄占着的极端情况下还有轮换/改道兜底）。
# 放在 %BAIHUA_HOME%\bin（稳定路径，与 out/ 是否重编无关）；版本号变了会重新编译。
# 文件名带版本号：服务在跑时旧 exe 正被占用、无法原地覆盖，换名才不会升级失败。
$script:BhLauncherVersion = '3'
function Get-BhLauncherExe {
    $binDir = Join-Path $DataHome 'bin'
    $exe = Join-Path $binDir "bh-launch-v$($script:BhLauncherVersion).exe"
    $legacyExe = Join-Path $binDir 'bh-launch.exe'
    $verFile = Join-Path $binDir 'bh-launch.version'
    $ver = if (Test-Path $verFile) { (Get-Content $verFile -Raw).Trim() } else { '' }
    if ((Test-Path $exe) -and $ver -eq $script:BhLauncherVersion) { return $exe }
    $src = @'
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public static class BhLaunch
{
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const int CREATE_NO_WINDOW = 0x08000000;
    private const uint HANDLE_FLAG_INHERIT = 0x00000001;
    private const uint GENERIC_READ = 0x80000000;
    private const uint OPEN_EXISTING = 3;
    private const uint SHARE_READ_WRITE = 0x00000003;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string lpApplicationName, string lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        int dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out int lpExitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    public static int Main(string[] args)
    {
        if (args == null || args.Length < 1 || string.IsNullOrEmpty(args[0])) return 2;

        // --log <exe> <log> <errlog> [workdir]：日志由启动器打开后交给服务进程（不经过 cmd 重定向）
        if (string.Equals(args[0], "--log", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length < 4) return 2;
            string dir = (args.Length > 4 && !string.IsNullOrEmpty(args[4])) ? args[4] : Path.GetDirectoryName(args[1]);
            return RunWithLog(args[1], args[2], args[3], dir);
        }

        ProcessStartInfo psi;
        if (string.Equals(args[0], "--ps1", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length < 2) return 2;
            var script = args[1];
            var sb = new StringBuilder("-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"");
            for (int i = 2; i < args.Length; i++)
            {
                sb.Append(' ');
                sb.Append(args[i].IndexOf(' ') >= 0 ? "\"" + args[i] + "\"" : args[i]);
            }
            psi = new ProcessStartInfo(PowerShellPath(), sb.ToString());
            psi.WorkingDirectory = Path.GetDirectoryName(script);
        }
        else
        {
            var cmd = args[0];
            var workDir = (args.Length > 1 && !string.IsNullOrEmpty(args[1])) ? args[1] : Path.GetDirectoryName(cmd);
            psi = new ProcessStartInfo("cmd.exe", "/c \"" + cmd + "\"");
            psi.WorkingDirectory = workDir;
        }
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        using (var p = Process.Start(psi))
        {
            if (p == null) return 3;
            p.WaitForExit();
            return p.ExitCode;
        }
    }

    //
    // 以「宽松共享」打开日志并把句柄交给子进程当 stdout/stderr。
    // 宽松共享（ReadWrite|Delete）是本 bug 的关键：句柄即使被子孙进程继承，后续 bh 追加、轮换改名
    // 或删除日志都不会被共享冲突挡住；而 cmd 的 `>>` 用的是只读共享，才会把文件永久锁死。
    //
    private static int RunWithLog(string exe, string logPath, string errPath, string workDir)
    {
        if (!File.Exists(exe)) return 5;
        string usedLog;
        using (FileStream log = OpenAppend(logPath, out usedLog))
        {
            string usedErr;
            using (FileStream err = OpenAppend(errPath, out usedErr))
            {
                IntPtr hLog = log.SafeFileHandle.DangerousGetHandle();
                IntPtr hErr = err.SafeFileHandle.DangerousGetHandle();
                SetHandleInformation(hLog, HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT);
                SetHandleInformation(hErr, HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT);
                // stdin 给 NUL：服务里 ReadLine 之类不会去等一个并不存在的控制台
                IntPtr hNul = CreateFileW("NUL", GENERIC_READ, SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                try
                {
                    STARTUPINFO si = new STARTUPINFO();
                    si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                    si.dwFlags = STARTF_USESTDHANDLES;
                    si.hStdInput = hNul;
                    si.hStdOutput = hLog;
                    si.hStdError = hErr;
                    PROCESS_INFORMATION pi;
                    bool ok = CreateProcess(exe, "\"" + exe + "\"", IntPtr.Zero, IntPtr.Zero, true,
                        CREATE_NO_WINDOW, IntPtr.Zero, workDir, ref si, out pi);
                    if (!ok)
                    {
                        int code = Marshal.GetLastWin32Error();
                        Note(usedLog, "[bh-launch] CreateProcess 失败（" + exe + "）：win32=" + code);
                        return 4;
                    }
                    try
                    {
                        WaitForSingleObject(pi.hProcess, 0xFFFFFFFF);
                        int exit;
                        if (!GetExitCodeProcess(pi.hProcess, out exit)) exit = -1;
                        return exit;
                    }
                    finally
                    {
                        CloseHandle(pi.hThread);
                        CloseHandle(pi.hProcess);
                    }
                }
                finally
                {
                    if (hNul != IntPtr.Zero && hNul != new IntPtr(-1)) CloseHandle(hNul);
                }
            }
        }
    }

    // 追加打开；被别的进程以独占/只读共享方式占住时，退回时间戳文件名并留一条说明。
    private static FileStream OpenAppend(string path, out string usedPath)
    {
        usedPath = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        FileStream fs;
        try
        {
            fs = new FileStream(path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);
        }
        catch (IOException)
        {
            string alt = Path.Combine(Path.GetDirectoryName(path),
                Path.GetFileNameWithoutExtension(path) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + Path.GetExtension(path));
            Note(path, "[bh-launch] " + path + " 被占用，本次日志改用 " + alt);
            usedPath = alt;
            WriteActiveMarker(path, alt);
            fs = new FileStream(alt, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);
        }
        // 新日志带 UTF-8 BOM（与 bh.ps1 的约定一致：记事本 / powershell 5.1 都能认对编码）
        if (fs.Length == 0)
        {
            byte[] bom = new byte[] { (byte)0xEF, (byte)0xBB, (byte)0xBF };
            fs.Write(bom, 0, bom.Length);
            fs.Flush();
        }
        return fs;
    }

    // 改道时同步 bh.ps1 的 active-<svc>.txt 标记，保证 bh logs / status / doctor 读到的是真在写的文件
    private static void WriteActiveMarker(string originalPath, string usedPath)
    {
        try
        {
            string marker = Path.Combine(Path.GetDirectoryName(originalPath),
                "active-" + Path.GetFileNameWithoutExtension(originalPath) + ".txt");
            File.WriteAllText(marker, usedPath, new UTF8Encoding(false));
        }
        catch
        {
        }
    }

    private static void Note(string nearPath, string message)
    {
        try
        {
            string file = Path.Combine(Path.GetDirectoryName(nearPath), "bh-launch.log");
            using (FileStream fs = new FileStream(file, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None))
            using (StreamWriter w = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                w.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message);
            }
        }
        catch
        {
            // 诊断日志写不了就算了，绝不能因此让服务起不来
        }
    }

    private static string PowerShellPath()
    {
        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var p = Path.Combine(sys, @"WindowsPowerShell\v1.0\powershell.exe");
        return File.Exists(p) ? p : "powershell.exe";
    }
}
'@
    try {
        New-Item -ItemType Directory -Force -Path $binDir | Out-Null
        Remove-Item $exe -Force -ErrorAction SilentlyContinue
        Add-Type -TypeDefinition $src -OutputAssembly $exe -OutputType WindowsApplication -ErrorAction Stop
        Set-Content -Path $verFile -Value $script:BhLauncherVersion -Encoding ASCII
        # 兼容旧引用（scripts\start-open-webui.ps1、旧 Startup 快捷方式都写死了不带版本号的
        # bh-launch.exe）：尽力再覆盖一份副本；旧版正在运行就覆盖不了，跳过即可（新版走带版本号的文件）。
        try { Copy-Item -LiteralPath $exe -Destination $legacyExe -Force -ErrorAction Stop } catch { }
        # 不删除旧版本文件：登录自启的 .lnk 里写的是生成当时的带版本号路径，
        # 删掉会让旧快捷方式指向不存在的文件；单个 exe 只有 ~9 KB，留着更安全。
    } catch {
        Write-Warning ('[launcher] 生成静默启动器失败：' + $_.Exception.Message + '（退回 PowerShell 隐藏外壳）')
        return ''
    }
    if (Test-Path $exe) { return $exe }
    return ''
}

# ---- 服务日志：占用检测 / 轮换 / 改道 ------------------------------------------
# 背景见 docs/BUG_BH_SERVER_LOG_LOCK.md（2026-11-30：cmd `>>` 的句柄被子孙进程继承后，
# 日志被永久占住 → 下一次启动追加失败 → 服务起不来，bh 只看到 "port not ready in 60s"）。
# 这里的三件事：
#   1) Get-LogLockers  —— 谁开着这个文件（Windows Restart Manager，无需管理员/handle.exe）；
#   2) Rotate-LogFile  —— 超阈值或被占用时把 <svc>.log 改名成 <svc>.<时间戳>.log；
#   3) Initialize-ServiceLog —— 启动前预检：能写就用；写不了先轮换，再不行就改道时间戳文件名，
#      并把当前生效路径记到 logs\active-<svc>.txt（bh logs / status / doctor 都读它）。
# 这样"日志被占用"永远不会再把服务启动卡住 60 秒，而会当场打印占用者。

function Get-ActiveLogPath([string]$Name) {
    $marker = Join-Path $LogDir "active-$Name.txt"
    if (Test-Path $marker) {
        try { $p = ([System.IO.File]::ReadAllText($marker)).Trim() } catch { $p = '' }
        if ($p -and (Test-Path $p)) { return $p }
    }
    return (Join-Path $LogDir "$Name.log")
}

function Set-ActiveLogPath([string]$Name, [string]$Path) {
    New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
    # 用无 BOM 的 UTF-8 写（路径里可能有中文用户名；PS 5.1 的 -Encoding UTF8 会带 BOM）
    [System.IO.File]::WriteAllText((Join-Path $LogDir "active-$Name.txt"), $Path, (New-Object System.Text.UTF8Encoding($false)))
}

function Test-LogAppendable([string]$Path) {
    # 用与服务相同的宽松共享（ReadWrite|Delete）试开：这才是"bh 能不能追加"的真实答案。
    # 注意：别用 [IO.File]::Open(...,'None') 判断——那样连我们自己正常持有句柄的文件也会被判成锁死。
    $dir = Split-Path -Parent $Path
    if (-not (Test-Path $dir)) { return $false }
    $share = ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)
    try {
        $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::Write, $share)
        $fs.Dispose()
        return $true
    } catch {
        return $false
    }
}

function New-ServiceLogFile([string]$Path) {
    if (Test-Path $Path) { return }
    $dir = Split-Path -Parent $Path
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    # AGENTS.md 约定：新建日志带 UTF-8 BOM（记事本 / powershell 5.1 也能正确识别）
    [System.IO.File]::WriteAllBytes($Path, [byte[]](0xEF, 0xBB, 0xBF))
}

function Get-LogLockers {
    # 谁占着这个文件：Windows Restart Manager（rstrtmgr.dll），系统安装器用的同一套 API。
    # 不需要管理员权限，也不需要 handle.exe / openfiles（后者要开"维护对象列表"，默认没开）。
    param([string]$Path)
    if (-not $Path -or -not (Test-Path $Path)) { return @() }
    if (-not ('BaihuaRmFileLock' -as [type])) {
        $rmSrc = @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class BaihuaRmFileLock
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, IntPtr rgApplications, uint nServices, string[] rgsServiceNames);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[] rgAffectedApps, out uint lpdwRebootReasons);

    // 返回 "pid|进程名" 字符串数组；查询不到就返回空数组（绝不能因为诊断失败影响启动）
    public static string[] Who(string path)
    {
        uint session;
        int rc = RmStartSession(out session, 0, Guid.NewGuid().ToString());
        if (rc != 0) return new string[0];
        try
        {
            rc = RmRegisterResources(session, 1, new string[] { path }, 0, IntPtr.Zero, 0, null);
            if (rc != 0) return new string[0];
            uint needed = 0;
            uint count = 0;
            uint reasons = 0;
            rc = RmGetList(session, out needed, ref count, null, out reasons);
            if (rc != 234 && rc != 0) return new string[0];
            count = needed;
            if (count == 0) return new string[0];
            RM_PROCESS_INFO[] arr = new RM_PROCESS_INFO[count];
            rc = RmGetList(session, out needed, ref count, arr, out reasons);
            if (rc != 0) return new string[0];
            string[] result = new string[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = arr[i].Process.dwProcessId.ToString() + "|" + arr[i].strAppName;
            }
            return result;
        }
        finally
        {
            RmEndSession(session);
        }
    }
}
'@
        try { Add-Type -TypeDefinition $rmSrc -ErrorAction Stop } catch { return @() }
    }
    try { return @([BaihuaRmFileLock]::Who($Path)) } catch { return @() }
}

function Format-LogLockers($Lockers) {
    $names = @()
    foreach ($l in @($Lockers)) {
        if (-not $l) { continue }
        $parts = $l -split '\|', 2
        if ($parts.Count -eq 2 -and $parts[1]) { $names += ($parts[1] + '(pid ' + $parts[0] + ')') }
        elseif ($parts[0]) { $names += ('pid ' + $parts[0]) }
    }
    return ($names -join ', ')
}

function Remove-OldRotatedLogs([string]$Name) {
    # 轮换文件按「对」计数：只统计 <svc>.<时间戳>.log，删除时连带它的 .err
    $pattern = '^' + [regex]::Escape($Name) + '\.\d{8}-\d{6}(-\d+)?\.log$'
    $files = @(Get-ChildItem -Path (Join-Path $LogDir ($Name + '.*.log')) -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match $pattern } |
        Sort-Object LastWriteTime -Descending)
    if ($files.Count -le $LogKeepRotated) { return }
    $files | Select-Object -Skip $LogKeepRotated | ForEach-Object {
        Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue
        Remove-Item ($_.FullName + '.err') -Force -ErrorAction SilentlyContinue
    }
}

function Rotate-LogFile([string]$Name, [string]$Path) {
    # 轮换：<svc>.log → <svc>.<yyyyMMdd-HHmmss>.log（err 一起改名，保持同一时段配对）。
    # 被独占时改名会失败（旧版 cmd 句柄不允许 delete 共享），此时返回空串由调用方决定下一步。
    if (-not (Test-Path $Path)) { return '' }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $target = Join-Path $LogDir ('{0}.{1}.log' -f $Name, $stamp)
    $i = 1
    while (Test-Path $target) {
        $target = Join-Path $LogDir ('{0}.{1}-{2}.log' -f $Name, $stamp, $i)
        $i++
    }
    try {
        Move-Item -LiteralPath $Path -Destination $target -ErrorAction Stop
    } catch {
        return ''
    }
    $err = $Path + '.err'
    if (Test-Path $err) {
        try { Move-Item -LiteralPath $err -Destination ($target + '.err') -ErrorAction Stop } catch { }
    }
    Remove-OldRotatedLogs $Name
    return (Split-Path -Leaf $target)
}

function Initialize-ServiceLog($svc) {
    # 返回本次启动真正要用的日志路径（写进 start-<svc>.cmd），顺带完成轮换/占用检测/改道。
    # 预检优先复用 active marker 指向的日志：上一次因占用改道后，后续启动继续写同一个文件，
    # 避免每次重启都生成一个新的 <svc>-<时间戳>.log；marker 不存在/失效时才回默认 <svc>.log。
    New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
    $name = $svc.Name
    $defaultLog = Join-Path $LogDir "$name.log"
    $log = Get-ActiveLogPath $name

    # 1) 体积守卫：超阈值先轮换（百兆单文件既慢又放大占用问题）
    if (Test-Path $log) {
        $size = (Get-Item $log).Length
        if ($size -ge $LogRotateBytes) {
            $rotated = Rotate-LogFile $name $log
            if ($rotated) {
                Write-Host ('[{0}] 日志 {1:N1} MB ≥ 阈值 {2:N0} MB，已轮换为 {3}' -f $name, ($size / 1MB), ($LogRotateBytes / 1MB), $rotated)
                # 轮换后先试默认路径；若它仍被旧句柄占着，下面的预检会再改道。
                $log = $defaultLog
            } else {
                Write-Warning ('[{0}] 日志 {1} 已 {2:N1} MB，但被占用无法轮换（下面报占用者）' -f $name, $log, ($size / 1MB))
            }
        }
    }

    # 2) 可写性预检：打不开就别启动，绝不空等 60 秒
    New-ServiceLogFile $log
    if (Test-LogAppendable $log) {
        Set-ActiveLogPath $name $log
        return $log
    }

    # 3) 被占用：先报占用者，再试一次改名（旧句柄若带 delete 共享就能成功）
    $lockers = @(Get-LogLockers $log)
    if ($lockers.Count -gt 0) {
        Write-Warning ('[{0}] {1} 被占用：{2}' -f $name, $log, (Format-LogLockers $lockers))
        Write-Warning ('[{0}] 典型原因：服务的子孙进程继承了上一代启动时的日志句柄（例如 ComfyUI 的 python 还在跑）' -f $name)
    } else {
        Write-Warning ('[{0}] {1} 不可写（查不到占用者，可能是杀软/索引器短暂扫描）' -f $name, $log)
    }
    $rotated = Rotate-LogFile $name $log
    if ($rotated -and (Test-LogAppendable $defaultLog)) {
        New-ServiceLogFile $defaultLog
        Write-Warning ('[{0}] 已把旧文件改名为 {1}，本次继续写 {2}' -f $name, $rotated, $defaultLog)
        Set-ActiveLogPath $name $defaultLog
        return $defaultLog
    }

    # 4) 仍然不可写：改道时间戳文件（保证服务能起来；旧文件解锁后清理 marker 即可回默认）
    $alt = Join-Path $LogDir ('{0}-{1}.log' -f $name, (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-ServiceLogFile $alt
    Write-Warning ('[{0}] 改用本次启动日志 {1}（旧文件解锁后建议删除 marker/旧文件；bh logs {0} 会自动读新文件）' -f $name, $alt)
    Set-ActiveLogPath $name $alt
    return $alt
}

function Start-One($svc) {
    $exe = Join-Path $OutDir "$($svc.Name)\$($svc.Exe)"
    if (-not (Test-Path $exe)) { throw "not built: $exe (run 'build' first)" }
    $ownerInfo = Get-PortOwnerInfo $svc.Port
    if ($ownerInfo.State -ne 'closed') {
        $pf = Get-PidFile $svc.Name
        $knownPid = 0
        if (Test-Path $pf) {
            # 不能写 [int](Get-Content)：pid 文件可能是空的（历史 Update-RealPid 的坑）或写着垃圾，
            # 强转在 EAP=Stop 下会抛异常，把启动半路打断。
            $null = [int]::TryParse((Get-Content $pf -Raw -ErrorAction SilentlyContinue), [ref]$knownPid)
        }
        if ($ownerInfo.State -eq 'ours' -and $knownPid -eq $ownerInfo.Pid) {
            # 幂等：端口上是**我们自己记录的那个 pid** ⇒ 服务健康在跑，直接跳过。
            # （以前一律「补杀后重试」：`bh start` 会把正在服务的进程杀掉重起，登录自启也会踩到——
            #   正在处理的请求、内存里的会话全丢。）
            Write-Host "[$($svc.Name)] 已在运行（pid=$($ownerInfo.Pid), port=$($svc.Port)），跳过"
            return $true
        }
        if ($ownerInfo.State -eq 'ours' -or $ownerInfo.State -eq 'dotnetrun') {
            # 端口上是我们的进程，但 pid 文件没登记（或登记的是旧 pid）。两种来源：
            #   ① `bh stop` 刚发完 kill，进程还在退出，监听套接字尚未释放（实测有 1~2s 窗口）；
            #   ② 用户在 VS / 另一个终端里起的实例，本来就没走 bh 的 pid 文件。
            # 这里既不能「端口被占用 → 跳过」（那会把 ① 变成「服务已死却报成功」，
            # 2026-12-09 实测：stop 后立刻 start，pid 文件写成空、status 显示外部启动），
            # 也不该直接杀掉（那会误杀 ② 里健康的实例）。先给一个短窗口看它是否自行退出。
            if (Wait-PortClosed $svc.Port 5) {
                Write-Host "[$($svc.Name)] 上一个实例已退出，端口已释放，继续启动"
            } else {
                $null = Update-RealPid $svc
                $who = if ($ownerInfo.State -eq 'dotnetrun') { 'dotnet run / VS 调试' } else { '外部启动，pid 未登记' }
                Write-Host "[$($svc.Name)] 端口 $($svc.Port) 上已有本服务实例 pid=$($ownerInfo.Pid)（$who），跳过启动（需重启请用 bh restart）"
                return $true
            }
        } else {
            # 外来进程：以前这里 return $true，于是 `bh start` 打印「ready」而服务一个没起。
            # 宁可报失败，也不谎报成功。
            Write-Warning ("[{0}] 端口 {1} 被外来进程 {2}(pid {3}) 占用，不是百花服务，未启动。停掉它或改用其它端口后重试" -f `
                    $svc.Name, $svc.Port, $ownerInfo.Name, $ownerInfo.Pid)
            return $false
        }
    }
    # server 是跨机入口（算力池 /mg/*、服务器互联），绑 0.0.0.0；webui 绑回环
    $bind = if ($svc.Name -eq 'server') { '0.0.0.0' } else { '127.0.0.1' }
    $envBlock = @{
        BAIHUA_HOME = $DataHome
        BAIHUA_SKIP_MUTEX = 'true'
        ASPNETCORE_URLS = "http://$bind`:$($svc.Port)"
        OpenObserve__Enabled = 'true'
    }
    $ooPassFile = Join-Path $DataHome 'openobserve-password.txt'
    if (Test-Path $ooPassFile) {
        $envBlock['OpenObserve__Password'] = (Get-Content $ooPassFile -Raw).Trim()
    }
    if ($svc.Name -eq 'server') {
        # 移动端扫码即授权（与容器时代一致）；用户可用环境变量显式覆盖
        $envBlock['Baihua__AutoAuthorizeDevices'] = if ($env:Baihua__AutoAuthorizeDevices) { $env:Baihua__AutoAuthorizeDevices } else { 'true' }
        # 二维码/局域网发现 baseUrl：BAIHUA_PUBLIC_BASE_URL 显式指定，否则按默认路由网卡 IP 推导
        # （无端口、指向宿主 IP；server 侧留空也会自行探测，这里注入保证与容器时代行为一致）
        $publicBase = $env:BAIHUA_PUBLIC_BASE_URL
        if (-not $publicBase) {
            $lanIp = Get-HostLanIp
            if ($lanIp) { $publicBase = 'http://' + $lanIp }
        }
        if ($publicBase) { $envBlock['Baihua__PublicBaseUrl'] = $publicBase }
        # OpenVINO OVMS（REST :8000；无本地推理则服务端自行降级）
        $envBlock['OpenVinoOms__BaseUrl'] = if ($env:OPENVINO_OMS_URL) { $env:OPENVINO_OMS_URL } else { 'http://127.0.0.1:8000' }
    }
    if ($svc.Name -eq 'webui') {
        $envBlock['WEBUI_CONFIG_DIR'] = $DataHome
        $envBlock['BaihuaServer__BaseUrl'] = 'http://127.0.0.1:8788/'
    }
    New-Item -ItemType Directory -Force -Path $PidDir, $LogDir | Out-Null
    # 启动前自愈：产物目录若带 Low 标签，从这里启动的进程会是 Low IL（能读不能写）
    Repair-LowIntegrityLabel (Split-Path $exe)
    # 静默启动器（GUI 子系统的小 exe）。必须在生成 .cmd 之前拿到：日志改由它自己打开再交给服务进程，
    # 而不是让 cmd 用 `>>`（cmd 的句柄可继承且只允许别人读，正是 BUG_BH_SERVER_LOG_LOCK 的根因）。
    $launcherExe = Get-BhLauncherExe
    # 日志策略：超阈值先轮换；真被占用就先报占用者，实在不行改道时间戳文件（绝不空等健康检查）
    $logFile = Initialize-ServiceLog $svc
    $errFile = "$logFile.err"
    # 用一次性计划任务启动：脱离调用方（终端/工具）的 Job Object（Start-Process 会随命令结束被杀）。
    # 注意：进程的完整性级别由 .exe 文件自带的标签决定，切换启动方式（WMI/Start-Process/schtasks）
    # 不会改变它 —— 曾因此误判为「WMI 令牌降级」。
    $startCmd = Join-Path $LogDir "start-$($svc.Name).cmd"
    $lines = @('@echo off')
    # 控制台代码页钉死 UTF-8：计划任务启动的进程默认拿到系统 OEM 代码页（简中 936/GBK），
    # 会把中文日志写成 GBK 字节，与其它运行方式写入的 UTF-8 字节混进同一个 .log（乱码一半）。
    # 服务进程内部也设了 Console.OutputEncoding；这里再保证子进程/原生输出同样是 UTF-8。
    $lines += 'chcp 65001 >nul'
    foreach ($k in $envBlock.Keys) { $lines += "set `"$k=$($envBlock[$k])`"" }
    $lines += "cd /d `"$(Split-Path $exe)`""
    # 计划任务以用户 Medium 令牌运行，能修好调用方（可能处于低完整性沙箱）修不了的标签
    $lines += "icacls `"$(Split-Path $exe)`" /setintegritylevel `"(OI)(CI)Medium`" >nul 2>&1"
    if ($launcherExe) {
        # 启动器用 FileShare.ReadWrite|Delete 打开日志后交给服务进程当 stdout/stderr。
        # 这样即使句柄被子孙进程继承，后续追加/轮换/删除也不会再被共享冲突挡死。
        $lines += '"' + $launcherExe + '" --log "' + $exe + '" "' + $logFile + '" "' + $errFile + '" "' + (Split-Path $exe) + '"'
    } else {
        # 兜底（启动器编译不出来）：退回 cmd 重定向；此时仍有被占用风险，但上面预检已确认当前可写
        $lines += "`"$exe`" >> `"$logFile`" 2>> `"$errFile`""
    }
    Set-Content -Path $startCmd -Value $lines -Encoding ASCII

    # ---- 静默启动外壳 ------------------------------------------------------------
    # 目标：任务在用户会话里拉起控制台程序时**一个窗口都不出现**（2026-11-15 用户两次反馈黑框）。
    # 优先级：
    #   1) bh-launch-<ver>.exe —— GUI 子系统的小启动器（自己不是控制台程序，天生没有窗口可闪），
    #      内部 CreateProcess(cmd.exe /c start-<svc>.cmd, CREATE_NO_WINDOW) 并 WaitForExit；
    #   2) 编译不出来 → powershell -WindowStyle Hidden（控制台先创建再隐藏，可能闪 0.1~0.3s）；
    #   3) 再不行 → 直接 cmd（可见窗口，功能优先）。
    # 无论哪条路，外壳都必须**同步等** cmd 结束：任务实例要继续持有服务进程，
    # 否则任务结束会把它连坐杀掉（2026-11-04 实测）。
    $psLauncher = ''
    if (-not $launcherExe) {
        $psLauncher = Join-Path $LogDir "start-$($svc.Name).ps1"
        $psLines = @(
            '# generated by bh start - fallback silent launcher (hidden window; waits for the .cmd so the task keeps owning the service)',
            '$ErrorActionPreference = ''Continue''',
            ('$cmd = Join-Path $PSScriptRoot ''' + "start-$($svc.Name).cmd" + ''''),
            '& cmd.exe /c $cmd'
        )
        Set-Content -Path $psLauncher -Value $psLines -Encoding ASCII
    }
    # 清理早期版本留下的 VBS / PS1 启动器（升级后不留垃圾）
    Remove-Item (Join-Path $LogDir "start-$($svc.Name).vbs") -Force -ErrorAction SilentlyContinue
    if ($launcherExe) { Remove-Item (Join-Path $LogDir "start-$($svc.Name).ps1") -Force -ErrorAction SilentlyContinue }
    if ($launcherExe) {
        $taskAction = '"' + $launcherExe + '" "' + $startCmd + '" "' + (Split-Path -Parent $startCmd) + '"'
    } elseif ($psLauncher) {
        $taskAction = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $psLauncher + '"'
    } else {
        $taskAction = $startCmd
    }

    $taskName = "bh-start-$($svc.Name)-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
    # ⚠ schtasks 会把「/ST 早于当前时间」的**警告**写到 stderr；PS 5.1 在 EAP=Stop 下 2>&1 会把它
    # 当成终止性错误（NativeCommandError），服务直接起不来（实测 bh start 报 schtasks 警告后退出）。
    # 必须局部放宽 EAP，只按退出码判成败。
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $createOut = (& schtasks /create /tn $taskName /tr $taskAction /sc once /st 00:00 /f /rl limited 2>&1 | Out-String)
        $createCode = $LASTEXITCODE
    } finally { $ErrorActionPreference = $prevEap }
    if ($createCode -ne 0) { throw "[$($svc.Name)] schtasks create failed: $($createOut.Trim())" }
    try {
        $ErrorActionPreference = 'Continue'
        $null = & schtasks /run /tn $taskName 2>&1
        Start-Sleep -Milliseconds 800
    }
    finally {
        $null = & schtasks /delete /tn $taskName /f 2>&1
        $ErrorActionPreference = 'Stop'
    }
    # 启动后快速自证（最多 15s）：慢启动只是"继续等"，但**进程根本没起来**（启动脚本/日志被占用
    # 这类失败）必须当场说清楚，而不是让健康检查空等 60 秒只报一句 "port not ready"。
    if (Wait-Port $svc.Port 15) {
        Write-Host "[$($svc.Name)] started (silent, scheduled task) port=$($svc.Port) log=$logFile"
        return $true
    }
    $procName = $svc.Exe -replace '\.exe$', ''
    $alive = @(Get-Process -Name $procName -ErrorAction SilentlyContinue)
    if ($alive.Count -gt 0) {
        Write-Host "[$($svc.Name)] 进程已在（pid $($alive[0].Id)），端口还没开：冷启动中，继续等健康检查"
        return $false
    }

    Write-Warning "[$($svc.Name)] 进程 $procName 没有起来（15s），启动脚本/计划任务执行失败：$startCmd"
    if (-not (Test-LogAppendable $logFile)) {
        $lockers = @(Get-LogLockers $logFile)
        $who = if ($lockers.Count -gt 0) { Format-LogLockers $lockers } else { '未知进程' }
        Write-Warning ('[{0}] 日志 {1} 现在被占用：{2}（停掉占用者，或删除/改名该文件后重试）' -f $svc.Name, $logFile, $who)
    }
    if (Test-Path $errFile) {
        $tail = @(Get-Content $errFile -Tail 5 -ErrorAction SilentlyContinue)
        if ($tail.Count -gt 0) {
            Write-Warning "[$($svc.Name)] $errFile 末尾："
            foreach ($l in $tail) { Write-Host ('    ' + $l) }
        }
    }
    return $false
}

# 启动结果统一收口。
# Start-One 返回 $true = 已自证（15s 内端口开），直接收口；
# 返回 $false 有两种情况，必须分开处理：
#   ① 进程活着、端口还没开 —— 冷启动（DB 初始化 / 补表 / 索引）实测能到 2~3 分钟
#      （2026-12-12 实测 2 分 47 秒才监听）。固定等 60s 会把「还在启动」误报成失败，
#      而且失败时没登记 pid，`bh status` 还会把在跑的服务标成「外部启动」。
#   ② 进程根本没起来（启动脚本/计划任务/日志占用）—— Start-One 已打印诊断，这里快速失败，不空等。
function Wait-StartedService($svc, [bool]$StartedOk, [int]$Timeout = 180) {
    $ready = $StartedOk
    if (-not $ready) {
        $start = Get-Date
        $deadline = $start.AddSeconds($Timeout)
        $nextTick = $start.AddSeconds(15)
        $seenAlive = $false
        while ((Get-Date) -lt $deadline) {
            if (Test-PortOpen $svc.Port) { $ready = $true; break }
            if (Test-ServiceProcessAlive $svc) { $seenAlive = $true }
            elseif (-not $seenAlive -and ((Get-Date) - $start).TotalSeconds -ge 20) {
                Write-Warning "[$($svc.Name)] 进程 20s 内没有出现，端口 $($svc.Port) 未监听（原因见上方诊断）"
                return $false
            }
            if ((Get-Date) -ge $nextTick) {
                $elapsed = [int]((Get-Date) - $start).TotalSeconds
                $state = if ($seenAlive) { '进程存活，端口未开' } else { '进程尚未出现' }
                Write-Host "[$($svc.Name)] 仍在启动（已等 ${elapsed}s，$state）… 日志 $(Get-ActiveLogPath $svc.Name)"
                $nextTick = (Get-Date).AddSeconds(15)
            }
            Start-Sleep -Milliseconds 500
        }
    }
    if (-not $ready) {
        Write-Warning "[$($svc.Name)] port $($svc.Port) not ready in ${Timeout}s（进程可能仍在初始化；bh logs $($svc.Name) 看原因，bh doctor 复查端口/日志）"
        # 超时也要登记真实 pid：否则 status 会把在跑的服务标成「外部启动」，stop 只能靠端口兜底
        $null = Update-RealPid $svc
        return $false
    }
    # 端口开着 ≠ 服务就绪：可能被外来进程占着（Start-One 已判失败）。
    # 以前这里只看端口，于是外来进程占位时照样打印 "ready on 5177"。
    $info = Get-PortOwnerInfo $svc.Port
    if ($info.State -eq 'foreign') {
        Write-Warning ("[{0}] port {1} 被外来进程 {2}(pid {3}) 占用，服务并未就绪" -f $svc.Name, $svc.Port, $info.Name, $info.Pid)
        return $false
    }
    $null = Update-RealPid $svc
    Write-Host "[$($svc.Name)] ready on $($svc.Port)"
    return $true
}

function Test-ServiceProcessAlive($svc) {
    $procName = $svc.Exe -replace '\.exe$', ''
    return @(Get-Process -Name $procName -ErrorAction SilentlyContinue).Count -gt 0
}

function Update-RealPid($svc) {
    # 只在「端口确实由本服务进程监听」时才登记 pid。
    # 旧实现是 `Set-Content -Value $conn.OwningProcess`：$conn 为空时写出来的是**空文件**，
    # 之后 status 判成「外部启动」、stop 按 pid 找不到人 → 报 done 却没停（2026-12-09 踩到）。
    $info = Get-PortOwnerInfo $svc.Port
    if ($info.State -ne 'ours' -and $info.State -ne 'dotnetrun') { return $false }
    $pf = Get-PidFile $svc.Name
    [System.IO.File]::WriteAllText($pf, [string]$info.Pid, (New-Object System.Text.UTF8Encoding($false)))
    return $true
}

function Start-Services {
    New-Item -ItemType Directory -Force -Path $DataHome | Out-Null
    $started = @{}
    foreach ($svc in $Services) { $started[$svc.Name] = [bool](Start-One $svc) }
    Write-Host "[start] waiting for health ..."
    $ok = $true
    foreach ($svc in $Services) {
        if (-not (Wait-StartedService $svc $started[$svc.Name])) { $ok = $false }
    }
    if ($ok) {
        Write-Host "[start] all services up. WebUI: http://localhost:5177"
    } else {
        Write-Warning '[start] 有服务未就绪（详见上方诊断）；退出码记为失败'
        $script:ExitCode = 1
    }
    # AI 对话页：wslc 容器 bh-open-webui（:8080）。容器已创建未运行 → 拉起；
    # 未创建只提示（镜像拉取耗时，交给显式 bh open-webui install）。
    $owState = Get-OpenWebUiContainerState
    if ($owState -eq 'running') {
        Write-Host '[start] open-webui 已在运行（:8080）'
    } elseif ($owState) {
        Write-Host '[start] open-webui 容器未运行 → 启动'
        Start-OpenWebUi
    } else {
        Write-Host '[start] open-webui 容器未创建：AI 对话页（/open-webui）会空白（需要时 bh open-webui install）'
    }
}

function Stop-One($svc) {
    $pf = Get-PidFile $svc.Name
    $killed = @()
    if (Test-Path $pf) {
        $pid2 = 0
        # pid 文件可能是空的或写着垃圾：TryParse 而不是 [int] 强转（强转在 EAP=Stop 下会抛异常，
        # 于是 stop 半路中断、调用方照样打印 done）。
        $null = [int]::TryParse((Get-Content $pf -Raw -ErrorAction SilentlyContinue), [ref]$pid2)
        if ($pid2 -gt 0 -and (Get-Process -Id $pid2 -ErrorAction SilentlyContinue)) {
            Stop-Process -Id $pid2 -Force -ErrorAction SilentlyContinue
            $killed += $pid2
            if (-not (Wait-ProcessExit $pid2 10)) { Write-Warning "[$($svc.Name)] pid $pid2 10s 内未退出" }
        }
        Remove-Item $pf -Force -ErrorAction SilentlyContinue
    }
    # 端口兜底：pid 文件可能记的是启动器/cmd（真实服务 pid 不同），也可能是外部启动没登记 pid。
    # 外来进程不动 —— 它可能是用户别的应用，杀掉它是越权；如实报「未完全停止」即可。
    if (Test-PortOpen $svc.Port) {
        $info = Get-PortOwnerInfo $svc.Port
        if ($info.State -eq 'foreign' -and $info.Pid -le 0) {
            # 端口看着还开着，但连接表里已经查不到监听进程 —— 刚 kill 完、状态还没刷新，
            # 不是外来占用（Get-PortOwnerInfo 查不到候选时返回 Name='?'/Pid=0）。
            # 以前这里照样喊「被外来进程 ?(pid 0) 占用」，把正常停止说成异常。
        } elseif ($info.State -eq 'foreign') {
            Write-Warning ("[{0}] port {1} 被外来进程 {2}(pid {3}) 占用，bh 不会杀它" -f $svc.Name, $svc.Port, $info.Name, $info.Pid)
        } elseif ($info.Pid -gt 0 -and $killed -notcontains $info.Pid) {
            Write-Host "[$($svc.Name)] stopped by port pid=$($info.Pid)"
            Stop-Process -Id $info.Pid -Force -ErrorAction SilentlyContinue
            $null = Wait-ProcessExit $info.Pid 10
        }
    }
    # 单服务 stop 以前在这里就 return、由调用方直接打印 "done"：端口实际还要 1~2s 才释放，
    # 紧跟着的 `bh start` 会看到端口仍开 → 旧逻辑「已占用，跳过」→ 服务死了却报成功。
    # 现在停完必须等到端口真正关闭，结果也如实返回。
    if (-not (Wait-PortClosed $svc.Port 15)) {
        $info = Get-PortOwnerInfo $svc.Port
        Write-Warning ("[{0}] port {1} 15s 内未释放（当前占用：{2} pid {3}）" -f $svc.Name, $svc.Port, $info.Name, $info.Pid)
        return $false
    }
    return $true
}

function Stop-Services {
    $failed = @()
    for ($i = $Services.Count - 1; $i -ge 0; $i--) {
        if (-not (Stop-One $Services[$i])) { $failed += $Services[$i].Name }
    }
    if ($failed.Count -gt 0) {
        Write-Warning "[stop] 未完全停止：$($failed -join ', ')（端口仍被占用，详见上方告警）"
        $script:ExitCode = 1
    } else {
        Write-Host '[stop] done'
    }
}

# 停掉一批指定服务（逆依赖顺序），返回没停下的服务名数组（调用方据此决定是否继续启动）
function Stop-Targets($targets) {
    $failed = @()
    for ($i = $targets.Count - 1; $i -ge 0; $i--) {
        if (-not (Stop-One $targets[$i])) { $failed += $targets[$i].Name }
    }
    if ($failed.Count -gt 0) {
        Write-Warning "[stop] 未完全停止：$($failed -join ', ')（端口仍被占用，详见上方告警）"
        $script:ExitCode = 1
    }
    return @($failed)
}

# 拉起一批指定服务并等健康，返回没就绪的服务名数组
function Start-Targets($targets, [string]$Tag = 'start') {
    $started = @{}
    foreach ($svc in $targets) {
        Write-Host "[$Tag] $($svc.Name) ..."
        $started[$svc.Name] = [bool](Start-One $svc)
    }
    Write-Host "[$Tag] waiting for health ..."
    $failed = @()
    foreach ($svc in $targets) {
        if (-not (Wait-StartedService $svc $started[$svc.Name])) { $failed += $svc.Name }
    }
    if ($failed.Count -gt 0) {
        Write-Warning "[$Tag] 未就绪：$($failed -join ', ')（详见上方诊断）"
        $script:ExitCode = 1
    }
    return @($failed)
}

function Resolve-ServiceList {
    # ⚠ 三条 return 都必须用一元逗号 `,` 包住：`return @(x)` 会被 PowerShell 展开成单个对象，
    # 调用方拿到的是 **hashtable 本身**（$Services 的元素是 hashtable），于是
    #   $targets.Count 变成「键数 4」、$targets[$i] 用整数索引 hashtable 得到 $null，
    # foreach 则遍历到 DictionaryEntry ——
    # 表现就是 `bh stop <单个服务>` 打印「[stop] done」却什么都没停、
    # `bh restart <单个服务>` 报「端口 15s 未释放 → 已在运行，跳过」（2026-12-09 实测）。
    # 传两个服务时恰好是 object[] 所以正常，只有单服务路径会中招。
    param([string[]]$Names = @())
    if ($Names.Count -eq 0) { return ,$Services }
    $found = @()
    $unknown = @()
    foreach ($n in $Names) {
        if ([string]::IsNullOrWhiteSpace($n)) { continue }
        $svc = $Services | Where-Object { $_.Name -eq $n.ToLower() }
        if ($svc) { $found += $svc } else { $unknown += $n }
    }
    if ($unknown.Count -gt 0) {
        Write-Host "unknown service: $($unknown -join ', ') (server|webui)" -ForegroundColor Yellow
        # 服务名写错不能算成功：以前只打印一行就 exit 0，脚本/桥接插件完全看不出「什么都没做」
        $script:ExitCode = 1
    }
    if ($found.Count -eq 0) { return ,@() }
    return ,@($Services | Where-Object { $_.Name -in ($found.Name) })
}

function Get-ServiceArgs {
    return @($Arg1) + @($Arg2) + $MoreArgs | Where-Object { $_ }
}

# ---- 特殊服务名 ----------------------------------------------------------------
# status 会展示、卡片也会操作，但**不在 $Services 里**（它们不是 bh-server/bh-webui 那种
# 产物目录下的 dotnet 进程）：open-webui = wslc 容器 bh-open-webui（:8080），
# openvino/ovms = OVMS（:8000，wslc 容器 ovms-gpu / Windows 服务 / 外部进程）。
# 以前 `bh start|stop|restart open-webui` 会走 Resolve-ServiceList → 只打印
# “unknown service: open-webui (server|webui)” 然后静默什么都不做，
# 于是设置页卡片上这两个服务的按钮全是空操作（2026-09-17 实测）。
$SpecialServices = @('open-webui', 'openobserve', 'openvino', 'ovms')

function Split-ServiceArgs {
    # 把命令行里的服务名拆成「特殊服务（容器/外部）」与「本仓库产物服务」两堆。
    # start / stop / restart / build-restart 四个分支共用：以前每个分支各写一遍
    # `Get-SpecialList $names` + `@($names | Where-Object { $SpecialServices -notcontains $_.ToLower() })`，
    # 两处过滤一旦不同步就会出现「只处理了一半」的命令。
    param([string[]]$Names = @())
    $special = @()
    $regular = @()
    foreach ($n in $Names) {
        if ([string]::IsNullOrWhiteSpace($n)) { continue }
        $k = $n.ToLower()
        if ($SpecialServices -contains $k) {
            if ($special -notcontains $k) { $special += $k }
        } else {
            $regular += $n
        }
    }
    return [pscustomobject]@{ Special = @($special); Regular = @($regular) }
}

function Start-Special($name) {
    switch ($name) {
        'open-webui'  { Invoke-OpenWebUI 'start' }
        'openobserve' { Invoke-OpenObserve 'start' }
        'openvino' { Start-Ovms }
        'ovms'     { Start-Ovms }
    }
}

function Stop-Special($name) {
    switch ($name) {
        'open-webui'  { Invoke-OpenWebUI 'stop' }
        'openobserve' { Invoke-OpenObserve 'stop' }
        'openvino' { Stop-Ovms }
        'ovms'     { Stop-Ovms }
    }
}

function Get-PortOwnerProcess($port) {
    $conn = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $conn) { return $null }
    return Get-Process -Id $conn.OwningProcess -ErrorAction SilentlyContinue
}

<#
    端口占用者分类：Start-One / Stop-One / Wait-StartedService 共用同一套判定。

    State:
      closed    端口没监听
      ours      被 bh-*.exe 占着（release 产物）
      dotnetrun 被 dotnet.exe 的子进程占着（VS F5 / dotnet run 调试）
      foreign   其它进程 —— **绝不能当成本服务**，也不能被 start 当成功

    为什么单独抽出来：以前三处各写一套「端口开着就算在跑」，于是外来进程占位时
    `bh start` 打印 ready、`bh status` 却写 PORT-OPEN (foreign)，同一个人看到两种结论。
#>
function Get-PortOwnerInfo($port) {
    if (-not (Test-PortOpen $port)) { return [pscustomobject]@{ State = 'closed'; Pid = 0; Name = '' } }
    # 枚举**全部**监听者：Windows 允许 0.0.0.0 与 127.0.0.1 同时绑同一端口（实测 bh-webui +
    # 外来 node 共存），Get-PortOwnerProcess 的 Select -First 1 取到谁是不确定的，
    # 只看第一个会把外来进程误判成「端口被占」、把自己的实例误判成「没在跑」。
    $candidates = @()
    foreach ($c in @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue)) {
        $p = Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue
        if ($p) { $candidates += [pscustomobject]@{ Pid = $p.Id; Name = $p.ProcessName } }
    }
    if ($candidates.Count -eq 0) { return [pscustomobject]@{ State = 'foreign'; Pid = 0; Name = '?' } }
    # 自己的产物优先：只要有一个 bh-* 在监听，就说明本服务确实在跑
    $ours = @($candidates | Where-Object { $_.Name -like 'bh-*' })
    if ($ours.Count -gt 0) {
        return [pscustomobject]@{ State = 'ours'; Pid = $ours[0].Pid; Name = $ours[0].Name }
    }
    # 只有「不是自己产物」才查父进程（CIM 查询 ~100ms，别拖慢 status）
    foreach ($c in $candidates) {
        try {
            $op = Get-CimInstance Win32_Process -Filter "ProcessId=$($c.Pid)" -ErrorAction Stop
            $parent = Get-CimInstance Win32_Process -Filter "ProcessId=$($op.ParentProcessId)" -ErrorAction Stop
            if ($parent.Name -eq 'dotnet.exe') {
                return [pscustomobject]@{ State = 'dotnetrun'; Pid = $c.Pid; Name = $c.Name }
            }
        } catch { }
    }
    return [pscustomobject]@{ State = 'foreign'; Pid = $candidates[0].Pid; Name = $candidates[0].Name }
}

# 服务状态统一判定（status / status --json 共用）：
# 端口是否开、pid 文件登记的是谁、端口上真正的占用者是谁 —— 三者必须同源。
# 以前 Show-Status 自己重写了一套「owner 是不是 bh-* / 父进程是不是 dotnet.exe」，
# 与 Get-PortOwnerInfo（Start-One / Stop-One / Wait-StartedService 用的是它）各判各的，
# 同一次故障能在 status 与 start 里给出两种结论；而且 pid 文件用 [int] 强转，
# 空文件/脏内容会让 `bh status` 直接抛异常中断。
function Get-ServiceState($svc) {
    $info = Get-PortOwnerInfo $svc.Port
    $pid2 = 0
    $pf = Get-PidFile $svc.Name
    if (Test-Path $pf) {
        $null = [int]::TryParse((Get-Content $pf -Raw -ErrorAction SilentlyContinue), [ref]$pid2)
    }
    $pidAlive = $pid2 -gt 0 -and [bool](Get-Process -Id $pid2 -ErrorAction SilentlyContinue)
    $portOpen = $info.State -ne 'closed'
    $state = if ($portOpen -and $pidAlive -and $info.Pid -eq $pid2) { 'RUNNING (release)' }
             elseif ($portOpen -and $info.State -eq 'dotnetrun') { 'RUNNING (dotnet run)' }
             elseif ($portOpen -and $info.State -eq 'ours') { 'RUNNING (release, 外部启动)' }
             elseif ($portOpen) { "PORT-OPEN (foreign:$($info.Name))" }
             elseif ($pidAlive) { 'PROC-ALIVE' }
             else { 'stopped' }
    return [pscustomobject]@{
        State = $state; PortOpen = $portOpen; PidAlive = $pidAlive
        Pid = $pid2; OwnerPid = $info.Pid; OwnerName = $info.Name; OwnerState = $info.State
    }
}

function Show-Status {
    foreach ($svc in $Services) {
        $st = Get-ServiceState $svc
        $state = $st.State
        $color = if ($state -like 'RUNNING*') { 'Green' } elseif ($state -like 'PORT-OPEN*') { 'Yellow' } elseif ($state -eq 'stopped') { 'DarkGray' } else { 'Yellow' }
        Write-Host ("{0,-8} port={1,-5} {2}" -f $svc.Name, $svc.Port, $state) -ForegroundColor $color
        # 服务没起来时顺手把「日志被占用」暴露出来——这是最容易被误判成"启动慢/卡住"的原因
        if ($state -eq 'stopped') {
            $log = Get-ActiveLogPath $svc.Name
            if ((Test-Path $log) -and -not (Test-LogAppendable $log)) {
                $lockers = @(Get-LogLockers $log)
                $who = if ($lockers.Count -gt 0) { Format-LogLockers $lockers } else { '未知进程' }
                Write-Host ('         日志被占用：{0}（{1}）' -f $log, $who) -ForegroundColor Yellow
                Write-Host '         → bh start 会自动轮换/改道；先停掉占用者更干净' -ForegroundColor DarkYellow
            }
        }
    }
    # OVMS 形态现在可能是 wslc 容器（2026-11-15 起）/ Windows 服务（历史）/ 外部进程
    $ov = Get-OvmsState -SkipModels
    $ovState = switch ($ov.Engine) {
        'wslc'    { if ($ov.PortOpen) { 'RUNNING (wslc:' + $ov.Container + ')' } else { 'STOPPED (wslc:' + $ov.Container + ' ' + $ov.ContainerState + ')' } }
        'service' { if ($ov.PortOpen) { 'RUNNING (windows service ' + $OpenVinoServiceName + ')' } else { 'STOPPED (windows service ' + $ov.ServiceStatus + ')' } }
        'process' { 'RUNNING (external pid ' + $ov.OwnerPid + ')' }
        default   { 'not installed' }
    }
    $ovColor = if ($ov.PortOpen) { 'Green' } elseif ($ov.Engine -eq 'none') { 'DarkGray' } else { 'Yellow' }
    Write-Host ("{0,-8} port={1,-5} {2}" -f 'ovms', $OpenVinoPort, $ovState) -ForegroundColor $ovColor
    $owui = Get-OpenWebUIStatus
    # 容器 running 且端口开才是真 RUNNING；端口开但容器没在跑 = 旧 venv 等容器外进程占着 :8080
    $owuiState = if ($owui.portOpen -and $owui.containerState -eq 'running') { 'RUNNING (wslc:' + $OpenWebUiContainerName + ')' }
                 elseif ($owui.portOpen) { 'PORT-OPEN (容器未运行，:8080 被容器外进程占用？)' }
                 elseif ($owui.containerState) { 'stopped (wslc:' + $OpenWebUiContainerName + ' ' + $owui.containerState + ')' }
                 else { 'not installed' }
    $owuiColor = if ($owui.portOpen -and $owui.containerState -eq 'running') { 'Green' } elseif ($owui.containerState) { 'Yellow' } elseif ($owui.portOpen) { 'Yellow' } else { 'DarkGray' }
    Write-Host ("{0,-8} port={1,-5} {2}" -f 'open-webui', $owui.port, $owuiState) -ForegroundColor $owuiColor
    $oo = Get-OpenObserveStatus
    $ooState = if ($oo.portOpen -and $oo.containerState -eq 'running') { 'RUNNING (wslc:' + $OpenObserveContainerName + ')' }
               elseif ($oo.portOpen) { 'PORT-OPEN (容器未运行，:5082 被容器外进程占用？)' }
               elseif ($oo.containerState) { 'stopped (wslc:' + $OpenObserveContainerName + ' ' + $oo.containerState + ')' }
               else { 'not installed' }
    $ooColor = if ($oo.portOpen -and $oo.containerState -eq 'running') { 'Green' } elseif ($oo.containerState) { 'Yellow' } elseif ($oo.portOpen) { 'Yellow' } else { 'DarkGray' }
    Write-Host ("{0,-8} port={1,-5} {2}" -f 'observe', $oo.port, $ooState) -ForegroundColor $ooColor
    Write-Host ''
    Write-Host 'WebUI  http://localhost:5177      后端  http://127.0.0.1:8788（server 绑 0.0.0.0）'
    Write-Host '下一步  双击桌面「百花」或 bh dashboard 打开面板 · bh doctor 体检 · bh help 全部命令'
}

function Show-StatusJson {
    $gitHead = 'unknown'; $gitBranch = 'unknown'; $gitDirty = $false
    if (Test-Path (Join-Path $Root '.git')) {
        try {
            $h = git -C $Root rev-parse --short HEAD 2>$null
            if ($h) { $gitHead = ($h | Select-Object -First 1) }
            $b = git -C $Root rev-parse --abbrev-ref HEAD 2>$null
            if ($b) { $gitBranch = ($b | Select-Object -First 1) }
            $d = git -C $Root status --porcelain 2>$null
            if ($d) { $gitDirty = $true }
        } catch { }
    }
    $entries = @()
    foreach ($svc in $Services) {
        $st = Get-ServiceState $svc
        # ready/phase 的语义保持不变（DSH 桥插件按这两个字段渲染卡片）：
        # ready = 端口开 + pid 文件登记的进程活着；phase 区分 Running/PortOpen/ProcAlive/Stopped
        $running = $st.PortOpen -and $st.PidAlive
        $phase = if ($running) { 'Running' } elseif ($st.PortOpen) { 'PortOpen' } elseif ($st.PidAlive) { 'ProcAlive' } else { 'Stopped' }
        # 报「磁盘上这套产物是哪个提交编的」，而不是仓库 HEAD：
        # 两者混同过一次（第 4 轮 mac），结果把旧产物当新版本验了。
        $image = 'unknown'
        $marker = Join-Path (Join-Path $OutDir $svc.Name) '.build-commit'
        if (Test-Path $marker) {
            $line = Get-Content $marker -TotalCount 5 -ErrorAction SilentlyContinue | Where-Object { $_ -like 'commit=*' } | Select-Object -First 1
            if ($line) { $image = $line.Substring(7).Trim() }
        }
        $entries += [pscustomobject]@{
            name = $svc.Name
            ready = if ($running) { 1 } else { 0 }
            replicas = 1
            image = $image
            age = ''
            restarts = 0
            phase = $phase
            imageCommit = $image
            upToDate = ($image -ne 'unknown' -and $image -eq $gitHead)
        }
    }
    $ov = Get-OvmsState -SkipModels
    $ovPhase = if ($ov.PortOpen) { 'Running' }
               elseif ($ov.Engine -eq 'wslc') { 'Stopped' }
               elseif ($ov.Engine -eq 'service') { $ov.ServiceStatus }
               else { 'not installed' }
    $ovImage = if ($ov.Engine -eq 'wslc') { 'wslc:' + $ov.Container } elseif ($ov.Engine -eq 'service') { 'ovms' } elseif ($ov.Engine -eq 'process') { 'external' } else { 'none' }
    $entries += [pscustomobject]@{
        name = 'openvino'
        ready = if ($ov.PortOpen) { 1 } else { 0 }
        replicas = 1
        image = $ovImage
        age = ''
        restarts = 0
        phase = $ovPhase
        imageCommit = $gitHead
        upToDate = $true
        engine = $ov.Engine
        container = $ov.Container
    }
    $owui = Get-OpenWebUIStatus
    $entries += [pscustomobject]@{
        name = $owui.name
        ready = $owui.ready
        replicas = 1
        image = $owui.image
        age = ''
        restarts = 0
        phase = $owui.phase
        imageCommit = $gitHead
        upToDate = $true
    }
    $oo = Get-OpenObserveStatus
    $entries += [pscustomobject]@{
        name = $oo.name
        ready = $oo.ready
        replicas = 1
        image = $oo.image
        age = ''
        restarts = 0
        phase = $oo.phase
        imageCommit = $gitHead
        upToDate = $true
    }
    $readyTotal = @($entries | Where-Object { $_.ready -eq 1 }).Count
    [pscustomobject]@{
        cell = 'native'
        namespace = 'windows'
        updatedAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        git = [pscustomobject]@{ head = $gitHead; branch = $gitBranch; dirty = $gitDirty }
        services = $entries
        summary = [pscustomobject]@{ ready = $readyTotal; total = $entries.Count }
    } | ConvertTo-Json -Depth 5
}

function Show-Logs($svcName, $n, [switch]$Follow, [switch]$ErrLog) {
    $svc = $Services | Where-Object { $_.Name -eq $svcName }
    if (-not $svc) {
        Write-Host "unknown service: $svcName (server|webui)" -ForegroundColor Yellow
        $script:ExitCode = 1
        return
    }
    # 当前生效的日志：可能是默认 <svc>.log，也可能因"被占用改道"成了 <svc>-<时间戳>.log
    $active = Get-ActiveLogPath $svcName
    $log = if ($ErrLog) { "$active.err" } else { $active }
    if (-not (Test-Path $log)) { Write-Host "no log yet: $log"; return }
    if ($Follow) {
        # -f：跟随输出（Ctrl+C 退出）；日志本身由服务以 UTF-8 写入
        Get-Content -Path $log -Tail $n -Wait -Encoding UTF8
        return
    }
    $fs = [System.IO.File]::Open($log, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    try {
        $bytes = New-Object byte[] ([int]$fs.Length)
        [void]$fs.Read($bytes, 0, $bytes.Length)
    } finally { $fs.Dispose() }
    $utf8 = [System.Text.UTF8Encoding]::new($false, $true)
    try { $text = $utf8.GetString($bytes) }
    catch { $text = [System.Text.Encoding]::GetEncoding([System.Globalization.CultureInfo]::CurrentCulture.TextInfo.ANSICodePage).GetString($bytes) }
    # 新日志带 UTF-8 BOM（方便记事本/PowerShell 5.1 识别）：显示前去掉行首 BOM
    if ($text.Length -gt 0 -and $text[0] -eq [char]0xFEFF) { $text = $text.Substring(1) }
    ($text -split "\r?\n") | Where-Object { $_ -ne '' } | Select-Object -Last $n
}

# ---- Windows 已知文件夹 / 打开浏览器（平台相关的东西只在这里，业务代码别自己拼）----
# 为什么不用 $env:APPDATA 拼 "Microsoft\Windows\Start Menu\..."：桌面被 OneDrive 重定向、
# 开始菜单被组策略改过路径时，环境变量给的是旧位置，只有 SHGetKnownFolderPath（.NET 的
# SpecialFolder 封装）知道真实路径。拿不到时返回 ''，由调用方决定降级方式（不猜）。
function Get-KnownFolder {
    param([string]$Name)
    try {
        $p = [Environment]::GetFolderPath($Name)
        if ($p -and (Test-Path -LiteralPath $p)) { return $p }
    } catch { }
    return ''
}

function Open-Url {
    # 用 ShellExecute 交给默认浏览器；没有默认浏览器 / 被策略拦时别把整个命令带崩
    param([string]$Url)
    try { Start-Process $Url -ErrorAction Stop; return $true } catch { return $false }
}

function Open-Dashboard {
    param([switch]$NoOpen, [switch]$NoStart)
    $base = 'http://127.0.0.1:5177'
    # 服务没起时先拉起（2026-12-18）：dashboard 现在也是桌面/开始菜单快捷方式的落点，
    # 家里人双击时服务根本没跑，旧实现直接打开 5177 → 「无法访问此网站」，比多等一会儿更糟。
    # Start-One 幂等：已在跑的服务跳过，不会把正在服务的进程重启。
    # --no-start 留给排查「为什么起不来」的场景，避免自动拉起掩盖现场。
    if (-not $NoStart -and -not (Test-PortOpen 5177)) {
        Write-Host '[dashboard] WebUI(5177) 未运行 → 先启动百花（冷启动可能要 1~3 分钟）…'
        $failed = Start-Targets $Services 'dashboard'
        if ($failed.Count -gt 0) {
            Write-Warning ('[dashboard] 未就绪：' + ($failed -join ', ') + '（bh logs <svc> / bh doctor 排查）')
        }
    }
    try {
        $resp = Invoke-WebRequest -Uri "$base/api/auth/cli-token" -Method POST -UseBasicParsing -TimeoutSec 15
        $token = ($resp.Content | ConvertFrom-Json).token
        $url = "$base/?cli-token=$token"
        # cli-token 在 5 分钟内可重复使用（AuthService.ValidateCliToken），所以打印出来给别的浏览器
        # 粘贴同样有效：每个浏览器各自拿到登录 Cookie，302 之后地址栏不再带 token。
        Write-Host '[dashboard] 登录链接（5 分钟内有效，可粘贴到任意浏览器；请勿外传）:'
        Write-Host "           $url"
        if ($NoOpen) { Write-Host '[dashboard] --no-open：未打开浏览器'; return }
        if (Open-Url $url) { Write-Host '[dashboard] 已在默认浏览器打开' }
        else { Write-Warning '[dashboard] 没能调用默认浏览器：请把上面的链接手动粘到浏览器' }
    } catch {
        Write-Host "[dashboard] cli-token failed ($($_.Exception.Message)), opening plain URL"
        Write-Host "           $base"
        if ($NoOpen) { return }
        $null = Open-Url $base
    }
}

# ---- 桌面 / 开始菜单快捷方式（双击打开百花，取代「开终端敲 bh dashboard」）--------
# 2026-12-18：家里用的人不该先学会命令行。快捷方式 → bh-launch-v3.exe（GUI 子系统，无控制台）
# → powershell -File bh.ps1 dashboard（服务没起会先拉起 + cli-token 自动登录）。
function Get-BaihuaIconPath {
    # .lnk 的 IconLocation 只认 .ico/.exe/.dll，直接写 favicon.png 不生效（会退回无图标）。
    # favicon.png 是单张 64×64，按 Vista+ 的「PNG 压缩 ICO」容器包一层即可：22 字节头 + 原 PNG。
    $cached = [IO.Path]::Combine($DataHome, 'bin', 'baihua.ico')
    # 用 Path.Combine 而不是 Join-Path + 'a\b\c'：分隔符由平台决定，多段路径不会因为
    # 手写反斜杠/正斜杠混用而在 UNC 或异常根路径上拼出双分隔符。
    $src = @(
        [IO.Path]::Combine($Root, 'services', 'Baihua.Web', 'wwwroot', 'favicon.png'),  # 开发仓库
        [IO.Path]::Combine($Root, 'apps', 'webui', 'wwwroot', 'favicon.png')            # 部署包
    ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $src) { return '' }
    if ((Test-Path -LiteralPath $cached) -and ((Get-Item -LiteralPath $cached).LastWriteTime -ge (Get-Item -LiteralPath $src).LastWriteTime)) { return $cached }
    try {
        $png = [IO.File]::ReadAllBytes($src)
        # PNG: 8 字节签名 + IHDR 长度(4) + 'IHDR'(4) → 宽高在 16..23，大端
        $w = ([int]$png[16] -shl 24) -bor ([int]$png[17] -shl 16) -bor ([int]$png[18] -shl 8) -bor [int]$png[19]
        $h = ([int]$png[20] -shl 24) -bor ([int]$png[21] -shl 16) -bor ([int]$png[22] -shl 8) -bor [int]$png[23]
        if ($w -le 0 -or $h -le 0 -or $w -gt 256 -or $h -gt 256) {
            # ICO 目录项每边 1 字节，0 表示 256 —— 超过 256 无法表达，不硬塞成错误尺寸
            Write-Warning ('[shortcut] favicon {0}x{1} 超出 ICO 单图表征范围（1~256），跳过图标' -f $w, $h)
            return ''
        }
        $bw = if ($w -ge 256) { [byte]0 } else { [byte]$w }
        $bh2 = if ($h -ge 256) { [byte]0 } else { [byte]$h }
        $ico = New-Object byte[] (22 + $png.Length)
        $ico[2] = 1; $ico[4] = 1                     # type=icon, count=1
        $ico[6] = $bw; $ico[7] = $bh2                # 宽高（0 表示 256）
        $ico[10] = 1                                 # planes=1
        $ico[12] = 32                                # bpp=32
        [BitConverter]::GetBytes([int]$png.Length).CopyTo($ico, 14)
        [BitConverter]::GetBytes([int]22).CopyTo($ico, 18)
        $png.CopyTo($ico, 22)
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $cached) | Out-Null
        [IO.File]::WriteAllBytes($cached, $ico)
        return $cached
    } catch {
        Write-Warning ('[shortcut] 生成图标失败（不影响使用）：' + $_.Exception.Message)
        return ''
    }
}

function Invoke-Shortcut {
    param([string[]]$CliArgs = @())
    $desktop = $false; $startMenu = $false; $remove = $false
    foreach ($a in @($CliArgs)) {
        if ([string]::IsNullOrWhiteSpace($a)) { continue }
        switch -Regex ($a.ToLower()) {
            '^--?desktop$'                { $desktop = $true }
            '^--?(startmenu|start-menu)$' { $startMenu = $true }
            '^--?all$'                    { $desktop = $true; $startMenu = $true }
            '^--?(remove|uninstall|off)$' { $remove = $true }
            default { Write-Warning ("[shortcut] 忽略参数: $a（可用: --desktop --startmenu --all --remove）") }
        }
    }
    if (-not $desktop -and -not $startMenu) { $desktop = $true }
    $places = @()
    if ($desktop) {
        # 桌面可能被 OneDrive / 组策略重定向：只认 API 给的真实路径，拿不到就不猜 %USERPROFILE%\Desktop
        $dir = Get-KnownFolder 'Desktop'
        if ($dir) { $places += @{ Label = '桌面'; Dir = $dir } }
        else { Write-Warning '[shortcut] 找不到桌面目录（被重定向又未注册？）；可改用 --startmenu' }
    }
    if ($startMenu) {
        $dir = Get-KnownFolder 'Programs'
        if (-not $dir -and $env:APPDATA) { $dir = [IO.Path]::Combine($env:APPDATA, 'Microsoft', 'Windows', 'Start Menu', 'Programs') }
        if ($dir) { $places += @{ Label = '开始菜单'; Dir = $dir } }
        else { Write-Warning '[shortcut] 找不到开始菜单 Programs 目录' }
    }
    if ($places.Count -eq 0) { Write-Warning '[shortcut] 没有可写入的目录，未生成快捷方式'; return }
    $name = '百花.lnk'

    if ($remove) {
        $removed = @()
        foreach ($p in $places) {
            $f = [IO.Path]::Combine($p.Dir, $name)
            if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force; $removed += $p.Label }
        }
        if ($removed.Count -gt 0) { Write-Host ('[shortcut] 已删除：' + ($removed -join '、')) -ForegroundColor Green }
        else { Write-Host '[shortcut] 没有找到要删除的快捷方式' -ForegroundColor DarkGray }
        return
    }

    $launcher = Get-BhLauncherExe
    $ps1Shim = Get-BhPs1ShimPath
    $icon = Get-BaihuaIconPath
    $shell = New-Object -ComObject WScript.Shell
    foreach ($p in $places) {
        if (-not (Test-Path -LiteralPath $p.Dir)) { New-Item -ItemType Directory -Force -Path $p.Dir | Out-Null }
        $file = [IO.Path]::Combine($p.Dir, $name)
        $sc = $shell.CreateShortcut($file)
        if ($launcher) {
            # GUI 子系统的启动器：双击不弹黑框；它再调 powershell 跑 dashboard（服务没起会先拉起）
            $sc.TargetPath = $launcher
            $sc.Arguments = '--ps1 "' + $ps1Shim + '" dashboard'
        } else {
            # 兜底：没有启动器时用隐藏窗口的 powershell（会闪一下），别让快捷方式指向不存在的东西
            $sc.TargetPath = 'powershell.exe'
            $sc.Arguments = '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $ps1Shim + '" dashboard'
        }
        $workDir = Split-Path -Parent $ps1Shim
        if (-not $workDir -or -not (Test-Path -LiteralPath $workDir)) { $workDir = $Root }
        $sc.WorkingDirectory = $workDir
        # IconLocation 是 "路径,索引" 的字符串：路径里一旦有逗号会被当成分隔符（图标变空白/错乱），
        # 这种环境宁可没有图标，也不留一个坏值
        if ($icon -and $icon.IndexOf(',') -lt 0) { $sc.IconLocation = $icon + ',0' }
        $sc.Description = '百花 · 打开管理面板（未运行会自动启动，自动登录）'
        $sc.Save()
        Write-Host ('[shortcut] 已生成（' + $p.Label + '）：' + $file) -ForegroundColor Green
    }
    Write-Host '[shortcut] 双击即打开 http://127.0.0.1:5177（自动登录）；服务未运行时先拉起，冷启动约 1~3 分钟'
    if (-not $launcher) { Write-Warning '[shortcut] 没能生成 bh-launch.exe，快捷方式会短暂闪一个控制台窗口' }
}

# ---- Open WebUI（AI 对话页，wslc 容器 bh-open-webui，:8080）--------------------
# 2026-11-25 起由 wslc 容器承载（替代旧 Python venv 形态）：镜像 ghcr.io/open-webui/open-webui
# 固定 v0.13.5（2026-11-29 从 v0.13.3 升级；升级前已备份数据卷 bh-openwebui-data，
# 备份文件 ~/.baihua/backup/bh-openwebui-data-pre-v0.13.5.tgz），数据卷 bh-openwebui-data。
# wslc.exe 缺失（无 WSL3）时降级提示：AI 对话页不可用，不影响核心功能。
$OpenWebUiContainerName = 'bh-open-webui'
$OpenWebUiPort = 8080
$OpenWebUiNetwork = 'bh-net'
$OpenWebUiVolume = 'bh-openwebui-data'
$OpenWebUiImage = 'ghcr.io/open-webui/open-webui:v0.13.5'

function Get-OpenWebUiContainerState {
    # running / exited / created / ...；'' = 没有这个容器或没有 wslc（语义同 Get-OvmsContainerState）
    if (-not (Get-WslcExe)) { return '' }
    $r = Invoke-WslcAllowFail @('container', 'inspect', $OpenWebUiContainerName)
    if ($r.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($r.Output)) { return '' }
    return Get-WslcContainerStateFromInspect $r.Output
}

function Ensure-OpenWebUIImage {
    # 返回镜像名；wslc 缺失 / 拉取失败返回 ''（调用方降级提示）
    if (-not (Get-WslcExe)) {
        Write-Warning '[open-webui] 未找到 wslc.exe（需要 WSL >= 2.9.3，wsl --update）；AI 对话页可选，不影响核心功能'
        return ''
    }
    if ((Invoke-WslcAllowFail @('image', 'inspect', $OpenWebUiImage)).ExitCode -eq 0) { return $OpenWebUiImage }
    Write-Host ('[open-webui] 拉取镜像 ' + $OpenWebUiImage + ' ...')
    if ((Invoke-WslcAllowFail @('pull', $OpenWebUiImage)).ExitCode -eq 0) { return $OpenWebUiImage }
    # 国内直连 ghcr.io 常超时：南大镜像站拉取后 retag 成官方名（镜像内容一致）
    $mirror = $OpenWebUiImage -replace '^ghcr\.io/', 'ghcr.nju.edu.cn/'
    Write-Host ('[open-webui] 直连失败，尝试镜像站 ' + $mirror + ' ...')
    if ((Invoke-WslcAllowFail @('pull', $mirror)).ExitCode -ne 0) {
        Write-Warning ('[open-webui] 镜像拉取失败：' + $OpenWebUiImage + '（网络/代理问题）；稍后重试 bh open-webui install')
        return ''
    }
    $null = Invoke-WslcAllowFail @('tag', $mirror, $OpenWebUiImage)
    return $OpenWebUiImage
}

function New-OpenWebUiContainer {
    param([string]$Image)
    # 网络 / 数据卷（幂等）
    if ((Invoke-WslcAllowFail @('network', 'inspect', $OpenWebUiNetwork)).ExitCode -ne 0) {
        Write-Host ('[open-webui] 创建网络 ' + $OpenWebUiNetwork)
        $null = Invoke-WslcAllowFail @('network', 'create', $OpenWebUiNetwork)
    }
    if ((Invoke-WslcAllowFail @('volume', 'inspect', $OpenWebUiVolume)).ExitCode -ne 0) {
        Write-Host ('[open-webui] 创建数据卷 ' + $OpenWebUiVolume)
        $null = Invoke-WslcAllowFail @('volume', 'create', $OpenWebUiVolume)
    }
    # 本地推理端点：ovms-gpu 容器存在时经容器名互访（bh-net），否则不注入（open-webui 独立跑）
    $ovEnv = @()
    if (Get-OvmsContainerState) {
        $ovmsApi = 'http://ovms-gpu:8000/v1'
        $ovEnv = @('-e', 'ENABLE_OPENAI_API=true',
            '-e', ('OPENAI_API_BASE_URL=' + $ovmsApi),
            '-e', ('RAG_OPENAI_API_BASE_URL=' + $ovmsApi))
    }
    $owEnv = @('-e', 'ENABLE_OLLAMA_API=false', '-e', 'OLLAMA_BASE_URL=http://localhost:1',
        '-e', 'OPENAI_API_KEY=dummy', '-e', 'RAG_OPENAI_API_KEY=dummy',
        '-e', 'RAG_EMBEDDING_ENGINE=openai', '-e', 'RAG_EMBEDDING_MODEL=qwen3-embedding-0.6b',
        # 本机 Arc XPU 的 Wan 5B 图生视频可能超过 Open WebUI 默认的 900 秒上限。
        '-e', 'VIDEO_GENERATION_TIMEOUT=3600',
        '-e', 'HF_HUB_OFFLINE=1', '-e', 'TRANSFORMERS_OFFLINE=1', '-e', 'WEBUI_AUTH=false') + $ovEnv
    $runArgs = @('run', '-d', '--name', $OpenWebUiContainerName, '--network', $OpenWebUiNetwork,
        '--restart', 'always',
        '-p', '127.0.0.1:8080:8080',
        '-v', ($OpenWebUiVolume + ':/app/backend/data')) + $owEnv + @($Image)
    Write-Host ('[open-webui] 创建容器 ' + $OpenWebUiContainerName + ' ...')
    $r = Invoke-WslcAllowFail $runArgs
    if ($r.ExitCode -ne 0) {
        Write-Warning ('[open-webui] 创建容器失败：' + $r.Output.Trim())
        return $false
    }
    # ovms-gpu 接入 bh-net：open-webui 容器经容器名访问本地推理（已连接时该命令报错，忽略）
    if (Get-OvmsContainerState) {
        $null = Invoke-WslcAllowFail @('network', 'connect', $OpenWebUiNetwork, 'ovms-gpu')
    }
    return $true
}

function Start-OpenWebUi {
    if (-not (Get-WslcExe)) {
        Write-Warning '[open-webui] 未找到 wslc.exe（需要 WSL >= 2.9.3，wsl --update）；AI 对话页可选，不影响核心功能'
        return
    }
    $state = Get-OpenWebUiContainerState
    if ($state -eq 'running' -and (Test-PortOpen $OpenWebUiPort)) {
        Write-Host ('[open-webui] 已在运行 http://127.0.0.1:' + $OpenWebUiPort)
        return
    }
    if ($state -eq 'running' -and -not (Test-PortOpen $OpenWebUiPort)) {
        Write-Warning ('[open-webui] 容器在跑但 :' + $OpenWebUiPort + ' 未监听（启动中？稍候 bh open-webui status 确认）')
        return
    }
    if (-not $state) {
        Write-Host '[open-webui] 容器未创建，首次安装（拉镜像 + 建容器）...'
        $img = Ensure-OpenWebUIImage
        if (-not $img) { return }
        if (-not (New-OpenWebUiContainer $img)) { return }
    } else {
        Write-Host ('[open-webui] 启动容器 ' + $OpenWebUiContainerName + ' ...')
        $r = Invoke-WslcAllowFail @('container', 'start', $OpenWebUiContainerName)
        if ($r.ExitCode -ne 0) {
            Write-Warning ('[open-webui] 启动失败：' + $r.Output.Trim() + '（bh open-webui logs 看日志）')
            return
        }
    }
    if (Wait-Port $OpenWebUiPort 180) {
        Write-Host ('[open-webui] 就绪 http://127.0.0.1:' + $OpenWebUiPort)
    } else {
        Write-Warning ('[open-webui] 180s 内 :' + $OpenWebUiPort + ' 未就绪（bh open-webui logs 看日志）')
    }
}

function Stop-OpenWebUi {
    if (-not (Get-OpenWebUiContainerState)) { Write-Host '[open-webui] 容器不存在'; return }
    $null = Invoke-WslcAllowFail @('container', 'stop', $OpenWebUiContainerName)
    $null = Invoke-WslcAllowFail @('container', 'remove', '-f', $OpenWebUiContainerName)
    Write-Host ('[open-webui] 已停止并移除容器（数据卷 ' + $OpenWebUiVolume + ' 保留，重装不丢数据）')
}

function Show-OpenWebUiStatus {
    if (-not (Get-WslcExe)) {
        Write-Host '[open-webui] 未找到 wslc.exe：AI 对话页不可用（需要 WSL >= 2.9.3，wsl --update）'
        return
    }
    $state = Get-OpenWebUiContainerState
    $portOpen = Test-PortOpen $OpenWebUiPort
    if ($state -eq 'running' -and $portOpen) {
        Write-Host ('[open-webui] RUNNING http://127.0.0.1:' + $OpenWebUiPort + '（容器 ' + $OpenWebUiContainerName + '，数据卷 ' + $OpenWebUiVolume + '）')
    } elseif ($state -eq 'running' -and -not $portOpen) {
        Write-Host ('[open-webui] 容器 ' + $OpenWebUiContainerName + ' 运行中，:' + $OpenWebUiPort + ' 尚未就绪（启动中）')
    } elseif ($state) {
        Write-Host ('[open-webui] 容器 ' + $OpenWebUiContainerName + ' 状态 ' + $state + '（bh open-webui start 启动）')
    } elseif ($portOpen) {
        Write-Host ('[open-webui] :' + $OpenWebUiPort + ' 被容器外进程占用（旧 venv open-webui？scripts\start-open-webui.ps1 -Stop 停掉后再 bh open-webui start）')
    } else {
        Write-Host '[open-webui] 容器未创建（bh open-webui install 安装）'
    }
}

function Invoke-OpenWebUI {
    param([string]$SubCmd = 'status')
    switch (($SubCmd + '').ToLower()) {
        'install' {
            if (Get-OpenWebUiContainerState) { Write-Host ('[open-webui] 容器已存在（' + $OpenWebUiContainerName + '），直接 start'); Start-OpenWebUi; return }
            $img = Ensure-OpenWebUIImage
            if (-not $img) { return }
            if (New-OpenWebUiContainer $img) { Start-OpenWebUi }
        }
        'start'   { Start-OpenWebUi }
        'stop'    { Stop-OpenWebUi }
        'restart' { Stop-OpenWebUi; Start-OpenWebUi }
        'logs'    {
            $n = 50
            if ($Arg2) { $n = [int]$Arg2 }
            $r = Invoke-WslcAllowFail @('logs', '--tail', ($n.ToString()), $OpenWebUiContainerName)
            Write-Host $r.Output
        }
        default   { Show-OpenWebUiStatus }
    }
}

function Get-OpenWebUIStatus {
    # status --json / Show-Status 复用；与旧 venv 版返回同一属性形状（DSH 卡片兼容）
    $portOpen = Test-PortOpen $OpenWebUiPort
    $state = Get-OpenWebUiContainerState
    $phase = if ($portOpen) { 'Running' }
             elseif ($state) { 'Stopped' }
             else { 'NotInstalled' }
    return [pscustomobject]@{
        name = 'open-webui'
        ready = if ($portOpen) { 1 } else { 0 }
        replicas = 1
        image = 'wslc:' + $OpenWebUiContainerName
        age = ''
        restarts = 0
        phase = $phase
        imageCommit = ''
        upToDate = $true
        port = $OpenWebUiPort
        portOpen = $portOpen
        containerState = $state
    }
}

# ---- OpenObserve（指标 / 日志后端，wslc 容器 bh-openobserve，:5082）--------------
# 2026-12-09 起由 wslc 容器承载，与 ovms-gpu / bh-open-webui 同一模式：Windows 侧唯一
# 允许的容器运行时就是 WSL3 自带的 wslc.exe（AGENTS.md 明确不引入 Docker Desktop），
# 所以观测栈也走容器，不再考虑「本机装个 exe / 注册个 Windows 服务」那种形态。
#
# 端口为什么是 5082：appsettings.json 的 OpenObserve:WebUrl 早就是 http://localhost:5082，
# 而容器内 OpenObserve 默认 HTTP 监听 5080 → 映射 5082:5080，配置一行都不用改。
# 只绑回环（127.0.0.1）：指标里带接口路径与错误信息，不对局域网/外网暴露。
#
# 密码：bh start 启动 bh-server 时从 %BAIHUA_HOME%\openobserve-password.txt 读出并注入
# OpenObserve__Password（见 Start-One）。容器首启必须用**同一个密码**建 root，否则
# 「服务用 A 密码推、容器认 B 密码」→ 导出全 401，而界面与日志里都看不出是密码问题
# （OTLP exporter 失败只打一条 warning）。所以这里复用同一文件，缺了就生成。
# ⚠ ZO_ROOT_USER_* 只在**空库首启**时生效：之后改文件或改环境变量都不会改密码，
#   要换密码要么在 UI 里改 root 密码，要么删卷重来（数据一起没了）。
$OpenObserveContainerName = 'bh-openobserve'
$OpenObservePort = 5082
$OpenObserveContainerPort = 5080
$OpenObserveVolume = 'bh-openobserve-data'
$OpenObserveImage = 'openobserve/openobserve:latest'
$OpenObserveUser = 'root@localhost.com'
$OpenObservePasswordFile = Join-Path $DataHome 'openobserve-password.txt'

function Test-OpenObservePasswordStrong {
    # OpenObserve 自己的规则：8-128 位，且必须同时有小写、大写、数字、特殊字符。
    # 不满足时容器不是「起不来报错」，而是线程 panic 后反复重启——日志里才看得到原因。
    param([string]$Password)
    if ([string]::IsNullOrEmpty($Password) -or $Password.Length -lt 8 -or $Password.Length -gt 128) { return $false }
    return ($Password -cmatch '[a-z]' -and $Password -cmatch '[A-Z]' -and
            $Password -cmatch '[0-9]' -and $Password -cmatch '[^a-zA-Z0-9]')
}

function Get-OpenObservePassword {
    # 复用 bh-server 注入用的同一个口令文件；返回 '' 表示取不到（调用方降级）
    if (Test-Path $OpenObservePasswordFile) {
        $p = Get-Content $OpenObservePasswordFile -Raw -ErrorAction SilentlyContinue
        if ($p) {
            $p = $p.Trim()
            if ($p) {
                if (Test-OpenObservePasswordStrong $p) { return $p }
                # 历史文件（2026-08 生成，24 位大小写+数字、无特殊字符）过不了 v1.2 的强度校验：
                # 容器会 panic 重启，而 OTLP 侧只表现为「导出不成功」。这里直接重写。
                # 重写同时改变 bh-server 下次启动注入的值，两边仍一致；但**已初始化过的库**
                # 里 root 口令不会跟着变（ZO_ROOT_USER_* 只对空库生效），那种情况要进 UI 改。
                Write-Warning '[openobserve] 现有口令不满足强度要求（需大小写+数字+特殊字符），已重新生成'
            }
        }
    }
    # 字符集两处约束同时成立：
    # ① 只含 ASCII：Start-One 把变量写进 cmd 的 set "K=V"，且 PS 5.1 对无 BOM 文件按 ANSI
    #    解码，非 ASCII 会解坏 → 「生成时一个口令、注入时另一个口令」，这类错极难查；
    # ② 特殊字符只取 @ # $ * + - _ ? ~：% 会被 cmd 二次展开、& | < > ^ ( ) 会截断命令、
    #    " 会破引号、! 在延迟展开下会被吃掉。
    $chars = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789@#$*+-_?~'
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $buf = New-Object byte[] 1
    $pw = ''
    while (-not (Test-OpenObservePasswordStrong $pw)) {
        $sb = New-Object System.Text.StringBuilder
        while ($sb.Length -lt 32) {
            $rng.GetBytes($buf)
            $null = $sb.Append($chars[[int]$buf[0] % $chars.Length])
        }
        $pw = $sb.ToString()
    }
    $rng.Dispose()
    try {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OpenObservePasswordFile) | Out-Null
        # 无 BOM：带 BOM 时 Get-Content -Raw 会返回 \ufeff 开头的串，Trim() 去不掉
        [System.IO.File]::WriteAllText($OpenObservePasswordFile, $pw, (New-Object System.Text.UTF8Encoding($false)))
        # 收紧权限（SEC-003）：等价 unix chmod 600——禁用继承，仅当前用户可读写，
        # 另保留 SYSTEM/Administrators 兜底防自锁。mac/Linux 的 bh.sh 已 chmod 0600，
        # Windows 侧此前漏掉，历史文件可能还是 644，这里重写口令时一并修正。
        # 用 icacls 而非 Set-Acl：后者在非管理员会话下会因尝试写 SACL 报 SeSecurityPrivilege，
        # 产生误导性 warning（DACL 虽已生效但用户看不到）；icacls 只改 DACL，干净可靠。
        try {
            & icacls $OpenObservePasswordFile /inheritance:r | Out-Null
            & icacls $OpenObservePasswordFile /grant:r "$($env:USERNAME):(M)" "*S-1-5-18:(F)" "*S-1-5-32-544:(F)" | Out-Null
        } catch {
            Write-Warning ('[openobserve] 收紧口令文件权限失败：' + $_.Exception.Message)
        }
    } catch {
        Write-Warning ('[openobserve] 写入口令文件失败：' + $_.Exception.Message)
        return ''
    }
    Write-Host ('[openobserve] 已生成 root 口令 -> ' + $OpenObservePasswordFile + '（与 bh-server 注入共用）')
    return $pw
}

function Get-OpenObserveContainerState {
    # running / exited / created / ...；'' = 没有这个容器或没有 wslc（语义同 Get-OpenWebUiContainerState）
    if (-not (Get-WslcExe)) { return '' }
    $r = Invoke-WslcAllowFail @('container', 'inspect', $OpenObserveContainerName)
    if ($r.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($r.Output)) { return '' }
    return Get-WslcContainerStateFromInspect $r.Output
}

function Ensure-OpenObserveImage {
    # 返回镜像名；wslc 缺失 / 拉取失败返回 ''（调用方降级提示）
    if (-not (Get-WslcExe)) {
        Write-Warning '[openobserve] 未找到 wslc.exe（需要 WSL >= 2.9.3，wsl --update）；观测栈可选，不影响核心功能'
        return ''
    }
    if ((Invoke-WslcAllowFail @('image', 'inspect', $OpenObserveImage)).ExitCode -eq 0) { return $OpenObserveImage }
    # 国内直连 Docker Hub 常被 reset：走 daocloud 镜像站后 retag 成官方名
    # （本机 ovms-gpu / postgres 也是从这里拉的，镜像内容一致）。
    $mirror = 'docker.m.daocloud.io/openobserve/openobserve:latest'
    # 上一轮已经从镜像站拉过（官方名被清掉但镜像站名还在）→ 直接 retag，不再回源等 15s 超时
    if ((Invoke-WslcAllowFail @('image', 'inspect', $mirror)).ExitCode -eq 0) {
        $null = Invoke-WslcAllowFail @('tag', $mirror, $OpenObserveImage)
        return $OpenObserveImage
    }
    Write-Host ('[openobserve] 拉取镜像 ' + $OpenObserveImage + ' ...')
    if ((Invoke-WslcAllowFail @('pull', $OpenObserveImage)).ExitCode -eq 0) { return $OpenObserveImage }
    Write-Host ('[openobserve] 直连失败，尝试镜像站 ' + $mirror + ' ...')
    if ((Invoke-WslcAllowFail @('pull', $mirror)).ExitCode -ne 0) {
        Write-Warning ('[openobserve] 镜像拉取失败：' + $OpenObserveImage + '（网络/代理问题）；稍后重试 bh openobserve install')
        return ''
    }
    $null = Invoke-WslcAllowFail @('tag', $mirror, $OpenObserveImage)
    return $OpenObserveImage
}

function New-OpenObserveContainer {
    param([string]$Image)
    $pw = Get-OpenObservePassword
    if (-not $pw) { Write-Warning '[openobserve] 拿不到 root 口令，取消创建'; return $false }
    if ((Invoke-WslcAllowFail @('volume', 'inspect', $OpenObserveVolume)).ExitCode -ne 0) {
        Write-Host ('[openobserve] 创建数据卷 ' + $OpenObserveVolume)
        $null = Invoke-WslcAllowFail @('volume', 'create', $OpenObserveVolume)
    }
    # 口令走 -e 会出现在本机进程命令行里（Get-CimInstance Win32_Process 可见）。
    # 这是单用户开发机上的本机 root 观测台，接受该暴露；不为此引入 --env-file 的路径映射不确定性。
    $runArgs = @('run', '-d', '--name', $OpenObserveContainerName,
        '--restart', 'always',
        '-p', ('127.0.0.1:' + $OpenObservePort + ':' + $OpenObserveContainerPort),
        '-v', ($OpenObserveVolume + ':/data'),
        '-e', ('ZO_ROOT_USER_EMAIL=' + $OpenObserveUser),
        '-e', ('ZO_ROOT_USER_PASSWORD=' + $pw),
        '-e', 'ZO_DATA_DIR=/data',
        # 不自报使用遥测。
        # TZ 只影响容器内系统时区：OpenObserve 自己的日志行仍是 UTC（Rust 侧直接取 UTC，
        # 2026-12-09 实测 `bh openobserve logs` 输出 `+00:00`），UI 按浏览器时区渲染。
        '-e', 'ZO_TELEMETRY=false',
        '-e', 'TZ=Asia/Shanghai',
        $Image)
    Write-Host ('[openobserve] 创建容器 ' + $OpenObserveContainerName + ' ...')
    $r = Invoke-WslcAllowFail $runArgs
    if ($r.ExitCode -ne 0) {
        Write-Warning ('[openobserve] 创建容器失败：' + $r.Output.Trim())
        return $false
    }
    return $true
}

function Start-OpenObserve {
    if (-not (Get-WslcExe)) {
        Write-Warning '[openobserve] 未找到 wslc.exe（需要 WSL >= 2.9.3，wsl --update）；观测栈可选，不影响核心功能'
        return
    }
    $state = Get-OpenObserveContainerState
    if ($state -eq 'running' -and (Test-PortOpen $OpenObservePort)) {
        Write-Host ('[openobserve] 已在运行 http://127.0.0.1:' + $OpenObservePort)
        return
    }
    if ($state -eq 'running' -and -not (Test-PortOpen $OpenObservePort)) {
        Write-Warning ('[openobserve] 容器在跑但 :' + $OpenObservePort + ' 未监听（启动中？稍候 bh openobserve status 确认）')
        return
    }
    if (-not $state) {
        Write-Host '[openobserve] 容器未创建，首次安装（拉镜像 + 建容器）...'
        $img = Ensure-OpenObserveImage
        if (-not $img) { return }
        if (-not (New-OpenObserveContainer $img)) { return }
    } else {
        Write-Host ('[openobserve] 启动容器 ' + $OpenObserveContainerName + ' ...')
        $r = Invoke-WslcAllowFail @('container', 'start', $OpenObserveContainerName)
        if ($r.ExitCode -ne 0) {
            Write-Warning ('[openobserve] 启动失败：' + $r.Output.Trim() + '（bh openobserve logs 看日志）')
            return
        }
    }
    # 首启要建元数据库（SQLite + 默认组织/用户），比 open-webui 慢一些，给 120s
    if (Wait-Port $OpenObservePort 120) {
        Write-Host ('[openobserve] 就绪 http://127.0.0.1:' + $OpenObservePort + '（账号 ' + $OpenObserveUser + '，口令见 ' + $OpenObservePasswordFile + '）')
    } else {
        Write-Warning ('[openobserve] 120s 内 :' + $OpenObservePort + ' 未就绪（bh openobserve logs 看日志）')
    }
}

function Stop-OpenObserve {
    if (-not (Get-OpenObserveContainerState)) { Write-Host '[openobserve] 容器不存在'; return }
    $null = Invoke-WslcAllowFail @('container', 'stop', $OpenObserveContainerName)
    $null = Invoke-WslcAllowFail @('container', 'remove', '-f', $OpenObserveContainerName)
    Write-Host ('[openobserve] 已停止并移除容器（数据卷 ' + $OpenObserveVolume + ' 保留，重装不丢历史指标）')
}

function Show-OpenObserveStatus {
    if (-not (Get-WslcExe)) {
        Write-Host '[openobserve] 未找到 wslc.exe：观测栈不可用（需要 WSL >= 2.9.3，wsl --update）'
        return
    }
    $state = Get-OpenObserveContainerState
    $portOpen = Test-PortOpen $OpenObservePort
    if ($state -eq 'running' -and $portOpen) {
        Write-Host ('[openobserve] RUNNING http://127.0.0.1:' + $OpenObservePort + '（容器 ' + $OpenObserveContainerName + '，数据卷 ' + $OpenObserveVolume + '）')
        Write-Host ('[openobserve] 账号 ' + $OpenObserveUser + '，口令文件 ' + $OpenObservePasswordFile)
    } elseif ($state -eq 'running' -and -not $portOpen) {
        Write-Host ('[openobserve] 容器 ' + $OpenObserveContainerName + ' 运行中，:' + $OpenObservePort + ' 尚未就绪（启动中）')
    } elseif ($state) {
        Write-Host ('[openobserve] 容器 ' + $OpenObserveContainerName + ' 状态 ' + $state + '（bh openobserve start 启动）')
    } elseif ($portOpen) {
        Write-Host ('[openobserve] :' + $OpenObservePort + ' 被容器外进程占用（另一个 OpenObserve 实例？）')
    } else {
        Write-Host '[openobserve] 容器未创建（bh openobserve install 安装）'
    }
}

function Invoke-OpenObserve {
    param([string]$SubCmd = 'status')
    switch (($SubCmd + '').ToLower()) {
        'install' {
            if (Get-OpenObserveContainerState) { Write-Host ('[openobserve] 容器已存在（' + $OpenObserveContainerName + '），直接 start'); Start-OpenObserve; return }
            $img = Ensure-OpenObserveImage
            if (-not $img) { return }
            if (New-OpenObserveContainer $img) { Start-OpenObserve }
        }
        'start'   { Start-OpenObserve }
        'stop'    { Stop-OpenObserve }
        'restart' { Stop-OpenObserve; Start-OpenObserve }
        'open'    { Start-Process ('http://127.0.0.1:' + $OpenObservePort) }
        'preset'  {
            # 幂等预置「百花 · 股票模块可观测」仪表板 + 5 条告警（同名更新，不产生第二份）。
            # 第二个参数：https:// 开头的当作 webhook（脚本自己建目的地并挂上），
            # 否则当作已存在的目的地名。不传则告警只在界面 firing、不通知任何人。
            $preset = Join-Path $Root 'tools/observability/openobserve-preset.ps1'
            if (-not (Test-Path $preset)) { Write-Warning ('[openobserve] 找不到预置脚本：' + $preset); return }
            if (-not (Test-PortOpen $OpenObservePort)) {
                Write-Warning ('[openobserve] :' + $OpenObservePort + ' 未监听，先 bh openobserve start')
                return
            }
            # 口令不显式传：预置脚本与 bh 用同一套解析（%BAIHUA_DATA_HOME% 或 %USERPROFILE%\.baihua）。
            # 参数用显式命名调用而不是数组 splatting——实测 @presetArgs 在这里会把整组参数错位一位
            # （-BaseUrl 的值落到 -Org 上），显式写不会。
            $presetUrl = 'http://127.0.0.1:' + $OpenObservePort
            if ($Arg2 -and ($Arg2 -like 'http://*' -or $Arg2 -like 'https://*')) {
                & $preset -BaseUrl $presetUrl -WebhookUrl $Arg2
            }
            elseif ($Arg2) { & $preset -BaseUrl $presetUrl -Destination $Arg2 }
            else { & $preset -BaseUrl $presetUrl }
        }
        'logs'    {
            $n = 50
            if ($Arg2) { $n = [int]$Arg2 }
            $r = Invoke-WslcAllowFail @('logs', '--tail', ($n.ToString()), $OpenObserveContainerName)
            Write-Host $r.Output
        }
        default   { Show-OpenObserveStatus }
    }
}

function Get-OpenObserveStatus {
    # status / status --json / doctor 复用，属性形状对齐 Get-OpenWebUIStatus
    $portOpen = Test-PortOpen $OpenObservePort
    $state = Get-OpenObserveContainerState
    $phase = if ($portOpen) { 'Running' }
             elseif ($state) { 'Stopped' }
             else { 'NotInstalled' }
    return [pscustomobject]@{
        name = 'openobserve'
        ready = if ($portOpen) { 1 } else { 0 }
        replicas = 1
        image = 'wslc:' + $OpenObserveContainerName
        age = ''
        restarts = 0
        phase = $phase
        imageCommit = ''
        upToDate = $true
        port = $OpenObservePort
        portOpen = $portOpen
        containerState = $state
    }
}

# ---- backup / restore（数据目录冷备份/恢复）--------------------------------------
# 语义对齐 Linux 原生形态（tools/bh/linux/native/bh.sh 的 backup_data/restore_data）：
# 冷备份 = 服务停止后打包数据目录 → zip + .sha256；恢复 = 解包 staging →
# 旧目录改名 .pre-restore-<时间> 保留 → 搬入新数据（不删旧数据，可手动回滚）。
# 两者都要求先 bh stop：SQLite 运行中打包 WAL 会得到损坏的快照。
# 排除 bin/logs（运行产物）、models（OVMS 模型，~11GB 可重新下载）、
# open-webui-venv（已退役的 Python venv，~2.3GB 安装产物）——只备「数据」。

function Assert-ServicesStoppedForDataOp {
    $running = @()
    foreach ($svc in $Services) {
        if (Test-PortOpen $svc.Port) { $running += $svc.Name + '(:' + [string]$svc.Port + ')' }
    }
    if ($running.Count -gt 0) {
        Write-Warning ('[backup/restore] 服务仍在运行: ' + ($running -join ', ') + ' —— SQLite 运行中打包会损坏数据，请先 bh stop')
        return $false
    }
    return $true
}

function Invoke-Backup {
    param([string[]]$CmdArgs = @())
    if (-not (Assert-ServicesStoppedForDataOp)) { exit 1 }
    if (-not (Test-Path $DataHome)) {
        Write-Warning ('[backup] 数据目录不存在: ' + $DataHome)
        exit 1
    }
    # 目标目录：第一个参数，默认 $Root\backup（仓库/部署包根下，仓库形态已 gitignore）
    $destDir = if ($CmdArgs.Count -gt 0 -and -not [string]::IsNullOrWhiteSpace($CmdArgs[0])) { [string]$CmdArgs[0] } else { Join-Path $Root 'backup' }
    $destFull = [System.IO.Path]::GetFullPath($destDir)
    if ($destFull.StartsWith($DataHome.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        Write-Warning '[backup] 目标目录不能在数据目录内（会把备份卷进备份）'
        exit 1
    }
    if (-not (Test-Path $destFull)) { New-Item -ItemType Directory -Force -Path $destFull | Out-Null }

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $zipName = 'baihua-backup-' + $stamp + '.zip'
    $zipPath = Join-Path $destFull $zipName
    $stage = Join-Path ([System.IO.Path]::GetTempPath()) ('bh-backup-stage-' + $stamp)
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }

    Write-Host ('[backup] 数据目录: ' + $DataHome)
    Write-Host ('[backup] 暂存（排除 bin/logs/models/open-webui-venv）: ' + $stage)
    # robocopy：/XD 目录名任意层级匹配；exit code 0-7 = 成功（1=有文件复制），>=8 才是失败
    & robocopy $DataHome $stage /E /XD bin logs models open-webui-venv /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) {
        Write-Warning ('[backup] robocopy 失败（exit ' + $LASTEXITCODE + '），中止')
        Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
        exit 1
    }
    $fileCount = @(Get-ChildItem $stage -Recurse -File -Force).Count
    if ($fileCount -eq 0) {
        Write-Warning '[backup] 数据目录为空（没有可备份的文件），中止'
        Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
        exit 1
    }

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Write-Host ('[backup] 压缩 -> ' + $zipPath)
    # 不用 ZipFile::CreateFromDirectory：它在 Windows 下用 '\' 做条目分隔符，
    # Linux 解包工具会把 'db\baihua.db' 当成一个文件名。手动建条目、统一 '/'。
    $zipFs = [System.IO.File]::Open($zipPath, [System.IO.FileMode]::Create)
    $archive = New-Object System.IO.Compression.ZipArchive($zipFs, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        Get-ChildItem $stage -Recurse -File -Force | ForEach-Object {
            $rel = $_.FullName.Substring($stage.Length).TrimStart('\') -replace '\\', '/'
            # CreateEntryFromFile 是扩展方法，PowerShell 里不能当实例方法调，走静态类
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $_.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {
        $archive.Dispose()
        $zipFs.Dispose()
    }
    Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue

    $hash = (Get-FileHash -Algorithm SHA256 -Path $zipPath).Hash
    $shaPath = $zipPath + '.sha256'
    Set-Content -Path $shaPath -Value ($hash.ToLower() + '  ' + $zipName) -Encoding ASCII

    $sizeMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
    Write-Host ('[backup] 完成: ' + $zipPath + '（' + $fileCount + ' 个文件，' + $sizeMb + ' MB）') -ForegroundColor Green
    Write-Host ('[backup] 校验和: ' + $shaPath)
    Write-Host '[backup] 恢复: bh restore <上面的 zip>'
}

function Invoke-Restore {
    param([string]$ZipPath, [switch]$AssumeYes)
    if ([string]::IsNullOrWhiteSpace($ZipPath)) {
        Write-Warning '[restore] 用法: bh restore <backup.zip> [-y]'
        exit 1
    }
    if (-not (Test-Path $ZipPath)) {
        Write-Warning ('[restore] 备份文件不存在: ' + $ZipPath)
        exit 1
    }
    if (-not (Assert-ServicesStoppedForDataOp)) { exit 1 }
    $ZipPath = (Resolve-Path -LiteralPath $ZipPath).Path
    if ($ZipPath.StartsWith($DataHome.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        # zip 在数据目录里也能恢复（先解包到 staging 再改名，无递归风险），只提示一句
        Write-Host '[restore] 注意: 备份文件位于数据目录内，恢复完成后它会留在 .pre-restore-* 旧目录里'
    }

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $stage = Join-Path $HOME ('.baihua-restore-' + $stamp)
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Write-Host ('[restore] 解包 ' + $ZipPath + ' -> ' + $stage)
    try {
        [System.IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $stage)
    } catch {
        Write-Warning ('[restore] 解包失败: ' + $_.Exception.Message)
        Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
        exit 1
    }
    # 容错：zip 里带一层根目录（手工打包常见）→ 下钻一层
    $src = $stage
    $top = @(Get-ChildItem $stage -Force)
    if ($top.Count -eq 1 -and $top[0].PSIsContainer) {
        $inner = Join-Path $stage $top[0].Name
        if (Test-Path (Join-Path $inner 'db')) { $src = $inner }
    }
    if (-not (Test-Path (Join-Path $src 'db\baihua.db'))) {
        Write-Warning ('[restore] 备份内容不像百花数据目录（缺 db\baihua.db）: ' + $src + ' —— 中止，未改动任何现有数据')
        Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
        exit 1
    }

    if (-not $AssumeYes) {
        Write-Host ''
        Write-Host ('[restore] 目标数据目录: ' + $DataHome)
        Write-Host ('[restore] 备份来源:     ' + $ZipPath)
        if (Test-Path $DataHome) {
            Write-Host ('[restore] 当前数据将改名保留为: ' + $DataHome + '.pre-restore-' + $stamp + '（不会删除）')
        }
        $ans = Read-Host '[restore] 确认继续? (yes/no)'
        if ($ans -notin @('yes', 'y')) {
            Write-Host '[restore] 已取消'
            Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
            exit 1
        }
    }

    if (Test-Path $DataHome) {
        $old = $DataHome + '.pre-restore-' + $stamp
        Move-Item -LiteralPath $DataHome -Destination $old
        Write-Host ('[restore] 旧数据已保留: ' + $old)
    } else {
        New-Item -ItemType Directory -Force -Path $DataHome | Out-Null
    }
    Get-ChildItem $src -Force | Move-Item -Destination $DataHome
    Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host ('[restore] 完成: ' + $DataHome) -ForegroundColor Green
    Write-Host '[restore] 下一步: bh start（若数据不对可回滚：把 .pre-restore-* 目录改名回原数据目录）'
}

# ---- doctor（本机体检）--------------------------------------------------------
# native 用户第一次跑、或 bh start 失败时，一条命令说清「哪一环断了 + 下一步敲什么」。
# 只读：不改服务、不装东西、不写环境变量（唯一写入是 $DataHome 下的一次性探针文件）。
function Add-DoctorCheck($list, [string]$name, [string]$status, [string]$detail, [string]$fix) {
    [void]$list.Add([pscustomobject]@{ name = $name; status = $status; detail = $detail; fix = $fix })
}

function Invoke-DoctorChecks {
    $checks = New-Object System.Collections.ArrayList

    # 1) .NET SDK 11 —— 开发仓库 publish 的前提（部署包 apps\ 为自包含产物，不需要 .NET）
    if ($IsPackageLayout) {
        Add-DoctorCheck $checks '.NET SDK' 'ok' '部署包形态（apps\ 自包含产物），无需 .NET' ''
    } elseif (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Add-DoctorCheck $checks '.NET SDK' 'fail' 'PATH 里没有 dotnet' 'winget install --id Microsoft.DotNet.SDK.11（bh build 也会自动装）'
    } else {
        $sdks = @(& dotnet --list-sdks 2>$null)
        $v11 = @($sdks | Where-Object { $_.Trim() -match '^11\.' })
        if ($v11.Count -eq 0) {
            $have = @($sdks | ForEach-Object { ($_.Trim() -split ' ')[0] }) -join ', '
            Add-DoctorCheck $checks '.NET SDK' 'fail' ('没有 11.x SDK（现有：' + $have + '）') 'winget install --id Microsoft.DotNet.SDK.11'
        } else {
            Add-DoctorCheck $checks '.NET SDK' 'ok' ($v11[-1].Trim()) ''
        }
    }

    # 2) 构建产物
    $missing = @()
    foreach ($svc in $Services) {
        $exe = Join-Path $OutDir "$($svc.Name)\$($svc.Exe)"
        if (-not (Test-Path $exe)) { $missing += $svc.Name }
    }
    $prodLabel = if ($IsPackageLayout) { '构建产物 apps\（部署包）' } else { '构建产物 out\native' }
    if ($missing.Count -gt 0) {
        Add-DoctorCheck $checks $prodLabel 'fail' ('缺少：' + ($missing -join ', ')) 'bh build（首次 publish 需要几分钟）'
    } else {
        Add-DoctorCheck $checks $prodLabel 'ok' 'server / webui 都在' ''
    }

    # 3) 产物完整性标签（Low 标签 ⇒ 进程能读不能写，写 %TEMP%/~/.baihua 全 Access denied）
    $low = @()
    foreach ($svc in $Services) {
        $dir = Join-Path $OutDir $svc.Name
        if ((Test-Path $dir) -and ((Get-IntegrityLabel $dir) -eq 'Low')) { $low += $svc.Name }
    }
    if ($low.Count -gt 0) {
        Add-DoctorCheck $checks '产物完整性标签' 'fail' ('带 Low 标签：' + ($low -join ', ') + '（能读不能写）') ('icacls "' + $OutDir + '" /setintegritylevel (OI)(CI)Medium')
    } else {
        Add-DoctorCheck $checks '产物完整性标签' 'ok' 'Medium' ''
    }

    # 3.5) 服务日志（BUG_BH_SERVER_LOG_LOCK）：被占用 ⇒ 下次 bh start 追加失败、服务根本起不来；
    #      百兆单文件 ⇒ 打开/轮换都变慢。这两个都在这里提前暴露，别等健康检查空等 60 秒。
    $rotateMb = $LogRotateBytes / 1MB
    foreach ($svc in $Services) {
        $log = Get-ActiveLogPath $svc.Name
        $label = '日志 ' + $svc.Name
        if (-not (Test-Path $log)) {
            Add-DoctorCheck $checks $label 'ok' ('尚无日志（' + $log + '）') ''
            continue
        }
        $sizeMb = (Get-Item $log).Length / 1MB
        $serviceUp = Test-PortOpen $svc.Port
        if (-not (Test-LogAppendable $log)) {
            $lockers = @(Get-LogLockers $log)
            $who = if ($lockers.Count -gt 0) { Format-LogLockers $lockers } else { '未知进程' }
            $ageMin = ((Get-Date) - (Get-Item $log).LastWriteTime).TotalMinutes
            if ($serviceUp -and $ageMin -lt 5) {
                # 服务正在跑、而且一直在写：句柄是它自己持有的（旧版 cmd 重定向不支持共享写，属预期）
                Add-DoctorCheck $checks $label 'ok' ('{0:N1} MB，正被运行中的服务持有（正常）' -f $sizeMb) ''
            } elseif ($serviceUp) {
                # 服务在跑但这个文件已经不再增长 ⇒ 是被上一代进程留下的句柄占着（本 bug 的现场）
                $detail = ('被旧句柄占用（{0}），已 {1:N0} 分钟没写入：{2}' -f $who, $ageMin, $log)
                Add-DoctorCheck $checks $label 'warn' $detail '当前服务可能写在别的文件（旧文件解锁后删除即可）；下次 bh start 会自动轮换/改道'
            } else {
                $detail = ('被占用（{0:N1} MB，占用者：{1}）：{2}' -f $sizeMb, $who, $log)
                Add-DoctorCheck $checks $label 'fail' $detail 'bh stop 后把该文件改名/删除；或直接 bh start（被占用时会自动轮换或改道到时间戳日志）'
            }
        } elseif ($sizeMb -ge $rotateMb) {
            $detail = ('{0:N1} MB ≥ 轮换阈值 {1:N0} MB：{2}' -f $sizeMb, $rotateMb, $log)
            Add-DoctorCheck $checks $label 'warn' $detail '下次 bh start 会自动轮换成 <svc>.<时间戳>.log（也可 bh stop 后手工改名）'
        } else {
            Add-DoctorCheck $checks $label 'ok' ('{0:N1} MB，可写' -f $sizeMb) ''
        }
    }

    # 4) SQLite 数据库（单库 baihua.db；首次启动自动建库，缺失不算致命）
    if (Test-Path $DbPath) {
        $dbSize = '{0:N1} MB' -f ((Get-Item $DbPath).Length / 1MB)
        Add-DoctorCheck $checks 'SQLite 数据库' 'ok' ($DbPath + '（' + $dbSize + '）') ''
    } else {
        Add-DoctorCheck $checks 'SQLite 数据库' 'warn' ('未找到 ' + $DbPath) '首次 bh start 会自动建库；从旧 PostgreSQL 迁移用 bh db-migrate（tools/db-migrate）'
    }

    # 5) 知识库根目录（vaults；服务按需创建，缺失只提示）
    $vaultsDir = Join-Path $DataHome 'vaults'
    if (Test-Path $vaultsDir) {
        $vaultCount = @(Get-ChildItem $vaultsDir -Directory -ErrorAction SilentlyContinue).Count
        Add-DoctorCheck $checks '知识库目录 vaults' 'ok' ($vaultsDir + '（' + $vaultCount + ' 个子目录）') ''
    } else {
        Add-DoctorCheck $checks '知识库目录 vaults' 'warn' ('未找到 ' + $vaultsDir) '首次同步知识库时会自动创建'
    }

    # 7) 8788 / 5177 端口占用
    foreach ($svc in $Services) {
        $label = '端口 ' + $svc.Port + '（' + $svc.Name + '）'
        if (-not (Test-PortOpen $svc.Port)) {
            Add-DoctorCheck $checks $label 'ok' '空闲' ''
            continue
        }
        $owner = Get-PortOwnerProcess $svc.Port
        $ownerName = if ($owner) { $owner.ProcessName } else { '?' }
        if ($ownerName -like 'bh-*') {
            Add-DoctorCheck $checks $label 'ok' ('已由 ' + $ownerName + ' 占用（服务在跑）') ''
        } else {
            $pidText = if ($owner) { 'pid ' + $owner.Id } else { 'pid 未知' }
            Add-DoctorCheck $checks $label 'warn' ('被外来进程 ' + $ownerName + '(' + $pidText + ') 占用') '先 bh stop 再重试；占位进程不是百花就停掉它（taskkill /PID <pid> /F）'
        }
    }

    # 8) OVMS（可选组件：没有它百花照样跑，只是本地 AI 功能降级）
    $ov = Get-OvmsState
    switch ($ov.Engine) {
        'wslc' {
            if ($ov.PortOpen) {
                Add-DoctorCheck $checks 'OVMS 本地模型' 'ok' ('RUNNING wslc:' + $ov.Container + ' 模型 ' + ($ov.Models -join ', ')) ''
            } else {
                Add-DoctorCheck $checks 'OVMS 本地模型' 'warn' ('容器 ' + $ov.Container + ' ' + $ov.ContainerState + '（:8000 未监听）') 'bh ovms start（不影响其它模块）'
            }
        }
        'service' {
            if ($ov.PortOpen) { Add-DoctorCheck $checks 'OVMS 本地模型' 'ok' ('RUNNING windows service ' + $OpenVinoServiceName) '' }
            else { Add-DoctorCheck $checks 'OVMS 本地模型' 'warn' ('Windows 服务 ' + $ov.ServiceStatus) 'Start-Service ' + $OpenVinoServiceName }
        }
        'process' {
            Add-DoctorCheck $checks 'OVMS 本地模型' 'warn' ('外部进程 pid ' + $ov.OwnerPid + ' 占着 :8000') 'bh 不管这个进程；模型可用与否看 /v1/models'
        }
        default {
            Add-DoctorCheck $checks 'OVMS 本地模型' 'warn' '未安装（:8000 无监听）' '参考 %BAIHUA_HOME%\ovms\README.md 用 wslc 起 GPU 容器；不装也能启动百花（AI 降级）'
        }
    }

    # AI 对话页：wslc 容器 bh-open-webui（:8080）
    if (-not (Get-WslcExe)) {
        Add-DoctorCheck $checks 'AI 对话页 open-webui' 'warn' '未找到 wslc.exe（需要 WSL >= 2.9.3）' 'wsl --update；AI 对话页可选，不影响核心功能'
    } else {
        $ow = Get-OpenWebUIStatus
        if ($ow.containerState -eq 'running' -and $ow.portOpen) {
            Add-DoctorCheck $checks 'AI 对话页 open-webui' 'ok' ('RUNNING :8080（容器 ' + $OpenWebUiContainerName + '）') ''
        } elseif ($ow.portOpen) {
            Add-DoctorCheck $checks 'AI 对话页 open-webui' 'warn' ':8080 被容器外的进程占用（旧 venv open-webui？）' 'scripts\start-open-webui.ps1 -Stop 停掉旧实例后 bh open-webui start'
        } elseif ($ow.containerState) {
            Add-DoctorCheck $checks 'AI 对话页 open-webui' 'warn' ('容器 ' + $OpenWebUiContainerName + ' ' + $ow.containerState + '（:8080 未监听）') 'bh open-webui start'
        } else {
            Add-DoctorCheck $checks 'AI 对话页 open-webui' 'warn' '容器未安装（/open-webui 页会空白）' 'bh open-webui install（需 WSL3，可选组件）'
        }
    }

    # 观测栈：wslc 容器 bh-openobserve（:5082）。没装不算错——指标只在进程内聚合，日志仍可 tail。
    if (-not (Get-WslcExe)) {
        Add-DoctorCheck $checks '观测栈 openobserve' 'warn' '未找到 wslc.exe（需要 WSL >= 2.9.3）' 'wsl --update；观测栈可选，不影响核心功能'
    } else {
        $oo = Get-OpenObserveStatus
        if ($oo.containerState -eq 'running' -and $oo.portOpen) {
            Add-DoctorCheck $checks '观测栈 openobserve' 'ok' ('RUNNING :5082（容器 ' + $OpenObserveContainerName + '）') ''
        } elseif ($oo.portOpen) {
            Add-DoctorCheck $checks '观测栈 openobserve' 'warn' ':5082 被容器外的进程占用' '确认是否另有一个 OpenObserve 实例；bh openobserve status 看容器状态'
        } elseif ($oo.containerState) {
            Add-DoctorCheck $checks '观测栈 openobserve' 'warn' ('容器 ' + $OpenObserveContainerName + ' ' + $oo.containerState + '（:5082 未监听）') 'bh openobserve start'
        } else {
            Add-DoctorCheck $checks '观测栈 openobserve' 'warn' '容器未安装（股票接口指标查不到，OTLP 导出静默失败）' 'bh openobserve install（需 WSL3，可选组件）'
        }
    }

    # 9) 数据目录可写（密钥、备份、日志都在这里）
    $probe = Join-Path $DataHome ('.doctor-' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.tmp')
    try {
        New-Item -ItemType Directory -Force -Path $DataHome | Out-Null
        Set-Content -Path $probe -Value 'ok' -Encoding ASCII
        Remove-Item $probe -Force -ErrorAction SilentlyContinue
        Add-DoctorCheck $checks '数据目录可写' 'ok' $DataHome ''
    } catch {
        Add-DoctorCheck $checks '数据目录可写' 'fail' ($DataHome + ' 写入失败：' + $_.Exception.Message) '检查目录权限 / 磁盘空间'
    }

    # 10) bh 定位器（新终端里 bh 能不能直接用）
    $binDir = Join-Path $HOME '.local\bin'
    $locator = Join-Path $binDir 'bh.cmd'
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $onPath = @(($userPath -split ';') | Where-Object { $_ -and ($_.TrimEnd('\') -ieq $binDir) })
    if (-not (Test-Path $locator)) {
        Add-DoctorCheck $checks 'bh 定位器' 'warn' '未安装（新终端里没有 bh 命令）' '.\tools\bh\bh.ps1 install'
    } elseif ($onPath.Count -eq 0) {
        Add-DoctorCheck $checks 'bh 定位器' 'warn' ($binDir + ' 不在用户 PATH') '.\tools\bh\bh.ps1 install（幂等，会补 PATH）'
    } else {
        Add-DoctorCheck $checks 'bh 定位器' 'ok' ($binDir + ' 已在用户 PATH') ''
    }

    # 11) 防火墙（局域网/手机访问 8788 需要放行）——按端口判定，不认规则名
    $fwState = Get-FirewallPortState 8788
    if ($fwState.State -eq 'allowed') {
        Add-DoctorCheck $checks '防火墙 TCP 8788' 'ok' ('已放行（规则 ' + $fwState.AllowRule + '）') ''
    } elseif ($fwState.State -eq 'blocked') {
        Add-DoctorCheck $checks '防火墙 TCP 8788' 'fail' ('被入站拦截规则「' + $fwState.BlockRule + '」拦住（拦优先于放行）') ('先确认该规则不是别的软件所需，再删除：netsh advfirewall firewall delete rule name="' + $fwState.BlockRule + '"')
    } elseif ($fwState.State -eq 'disabled') {
        Add-DoctorCheck $checks '防火墙 TCP 8788' 'warn' ('规则「' + $fwState.DisabledRule + '」存在但被禁用') 'bh doctor --fix（启用该规则；需要管理员）'
    } elseif ($fwState.State -eq 'unknown') {
        Add-DoctorCheck $checks '防火墙 TCP 8788' 'warn' ('查询失败：' + $fwState.Detail) '管理员终端手动确认：netsh advfirewall firewall show rule name=all dir=in'
    } else {
        Add-DoctorCheck $checks '防火墙 TCP 8788' 'warn' '未放行（本机访问不受影响）' 'bh update 会自动放行；或 netsh advfirewall firewall add rule name="Baihua Server 8788" dir=in action=allow protocol=TCP localport=8788'
    }

    # 11.5) 局域网统一入口（宿主 :80 -> :8788 portproxy；浏览器/移动端默认 80 无显式端号）
    #   只认 "listenport=80 → connectaddress=127.0.0.1 connectport=8788" 的规则：
    #   k3s 时代会留下 :80 -> <WSL IP>:80 的规则，指向已消失的 IP —— 连接被接受但永不响应。
    $proxyOut = (netsh interface portproxy show v4tov4 2>$null | Out-String)
    $proxyRows = @($proxyOut -split "`r?`n" | Where-Object { $_ -match '^\s*\S+\s+80\s+\S+\s+\d+' })
    $goodProxy = @($proxyRows | Where-Object { $_ -match '127\.0\.0\.1\s+8788' })
    if ($goodProxy.Count -gt 0) {
        Add-DoctorCheck $checks '局域网入口 :80' 'ok' 'portproxy :80 -> 127.0.0.1:8788' ''
    } else {
        Add-DoctorCheck $checks '局域网入口 :80' 'warn' '未配置（本机访问不受影响；手机/局域网设备需要）' 'bh lan on（需要管理员授权）'
    }

    # 12) 一次性启动任务残留（bh start 用 schtasks 拉起服务；异常中断会留下 bh-start-*）
    $leftover = @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -like 'bh-start-*' })
    if ($leftover.Count -gt 0) {
        Add-DoctorCheck $checks '遗留启动任务' 'warn' (($leftover | ForEach-Object { $_.TaskName }) -join ', ') 'bh doctor --fix 删除（否则在任务计划里手点"运行"会起第二个 server）'
    } else {
        Add-DoctorCheck $checks '遗留启动任务' 'ok' '无' ''
    }

    # 13) 仓库状态（bh update 会被脏工作区拦住）
    if (Test-Path (Join-Path $Root '.git')) {
        $branch = (git -C $Root rev-parse --abbrev-ref HEAD 2>$null | Select-Object -First 1)
        $dirty = @(git -C $Root status --porcelain 2>$null)
        if ($dirty.Count -gt 0) {
            Add-DoctorCheck $checks '仓库状态' 'warn' ($branch + ' 有 ' + $dirty.Count + ' 个未提交改动') 'bh update（git pull）前先提交或 stash'
        } else {
            Add-DoctorCheck $checks '仓库状态' 'ok' ($branch + ' 干净') ''
        }
    }

    return ,$checks
}

function Show-Doctor {
    $checks = Invoke-DoctorChecks
    Write-Host 'bh doctor —— 本机体检（Windows native 形态，只读）' -ForegroundColor Cyan
    Write-Host ''
    foreach ($c in $checks) {
        $suffix = if ($c.detail) { ' — ' + $c.detail } else { '' }
        switch ($c.status) {
            'ok'   { Write-Host ('[ OK ] ' + $c.name + $suffix) -ForegroundColor Green }
            'warn' {
                Write-Host ('[WARN] ' + $c.name + $suffix) -ForegroundColor Yellow
                if ($c.fix) { Write-Host ('       → ' + $c.fix) -ForegroundColor DarkYellow }
            }
            default {
                Write-Host ('[FAIL] ' + $c.name + $suffix) -ForegroundColor Red
                if ($c.fix) { Write-Host ('       → ' + $c.fix) -ForegroundColor DarkYellow }
            }
        }
    }
    $ok = @($checks | Where-Object { $_.status -eq 'ok' }).Count
    $warn = @($checks | Where-Object { $_.status -eq 'warn' }).Count
    $fail = @($checks | Where-Object { $_.status -eq 'fail' }).Count
    Write-Host ''
    $color = if ($fail -gt 0) { 'Red' } elseif ($warn -gt 0) { 'Yellow' } else { 'Green' }
    Write-Host ('体检完成：' + $ok + ' 项通过 / ' + $warn + ' 项警告 / ' + $fail + ' 项失败') -ForegroundColor $color
    if ($fail -eq 0) { Write-Host '下一步：bh start → bh dashboard（或 bh doctor 再看一遍）' -ForegroundColor Green }
    return $fail
}

function Show-DoctorJson {
    param($Fixes = @())
    $checks = Invoke-DoctorChecks
    $ok = @($checks | Where-Object { $_.status -eq 'ok' }).Count
    $warn = @($checks | Where-Object { $_.status -eq 'warn' }).Count
    $fail = @($checks | Where-Object { $_.status -eq 'fail' }).Count
    $doc = [pscustomobject]@{
        cell = 'native'
        updatedAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        ok = ($fail -eq 0)
        summary = [pscustomobject]@{ passed = $ok; warned = $warn; failed = $fail }
        checks = @($checks)
    }
    if (@($Fixes).Count -gt 0) { $doc | Add-Member -NotePropertyName fixes -NotePropertyValue @($Fixes) }
    $doc | ConvertTo-Json -Depth 6
}

# ---- doctor --fix / 需要管理员的动作 -------------------------------------------
function Test-IsElevated {
    # 当前进程是否已是管理员（完整性标签/Startup 不需要，防火墙/服务需要）
    try {
        $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch { return $false }
}

# --fix 默认会弹 UAC 修需要管理员的项；脚本/无人值守场景用 --no-elevate 明确跳过（不弹窗）
$script:NoElevate = $false

function Invoke-ElevatedCmdFile([string[]]$Lines) {
    # 需要管理员的命令：先写成临时 .cmd 再 RunAs —— 避免 -Command 里的引号被 Start-Process 拆坏。
    # 会弹 UAC；用户取消返回 $false（预期分支，不是异常）。
    if ($script:NoElevate) {
        Write-Host ('[fix] --no-elevate：跳过需要管理员的操作 → ' + ($Lines | Select-Object -Last 1))
        return $false
    }
    # TEMP 被清空/重定向（服务账户、组策略）时 $env:TEMP 是空串，Join-Path 会拼出**相对路径**，
    # 临时 cmd 就落到了当前目录（提权后可能被别人读到）。GetTempPath 有回退，且带尾分隔符。
    $tmp = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'bh-elev-' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.cmd')
    Set-Content -LiteralPath $tmp -Value $Lines -Encoding ASCII
    try {
        $proc = Start-Process -FilePath 'cmd.exe' -ArgumentList @('/c', $tmp) -Verb RunAs -PassThru -ErrorAction Stop
        $null = $proc.WaitForExit(120000)
        try { return ($proc.ExitCode -eq 0) } catch { return $false }
    } catch {
        Write-Warning '[fix] 提权被取消（需要管理员权限的操作已跳过）'
        return $false
    } finally {
        Remove-Item $tmp -Force -ErrorAction SilentlyContinue
    }
}

# ---- doctor --fix -------------------------------------------------------------
# 只修「确定性、可回滚、不需要人判断」的项：完整性标签 / 防火墙 / lan 入口 /
# 定位器 / OVMS 容器 / open-webui 容器 / 构建产物。口令错误、数据目录权限这类只报不修。
function Invoke-DoctorFix {
    $actions = New-Object System.Collections.ArrayList

    # 1) 产物完整性标签（Low ⇒ 进程能读不能写；普通用户即可修）
    foreach ($svc in $Services) {
        $dir = Join-Path $OutDir $svc.Name
        if (-not (Test-Path $dir)) { continue }
        if ((Get-IntegrityLabel $dir) -ne 'Low') { continue }
        Write-Host ('[fix] 产物带 Low 完整性标签 → 改 Medium：' + $dir)
        & icacls $dir /setintegritylevel '(OI)(CI)Medium' 2>$null | Out-Null
        $ok = ((Get-IntegrityLabel $dir) -ne 'Low')
        $detail = ''
        if (-not $ok) { $detail = '仍失败：请在普通（非沙箱）终端执行 icacls' }
        [void]$actions.Add([pscustomobject]@{ action = '完整性标签 → Medium（' + $svc.Name + '）'; ok = $ok; detail = $detail })
        if ($ok) { Write-Host '[fix]   ok' -ForegroundColor Green } else { Write-Warning '[fix]   失败' }
    }

    # 2) 防火墙 TCP 8788（局域网/手机入口；按端口判定，需要管理员）
    $fwState = Get-FirewallPortState 8788
    if ($fwState.State -ne 'allowed') {
        if ($fwState.State -eq 'blocked') {
            Write-Warning ('[fix] 存在入站拦截规则「' + $fwState.BlockRule + '」→ 跳过（拦优先于放行，先确认该规则是否必要）')
            [void]$actions.Add([pscustomobject]@{ action = '放行防火墙 TCP 8788'; ok = $false; detail = ('存在入站拦截规则「' + $fwState.BlockRule + '」：需先删除它，放行才生效') })
        } else {
            if ($fwState.State -eq 'disabled') {
                Write-Host ('[fix] 防火墙规则「' + $fwState.DisabledRule + '」被禁用 → 启用（可能弹 UAC）')
                $fwCmd = 'netsh advfirewall firewall set rule name="' + $fwState.DisabledRule + '" new enable=yes'
            } else {
                Write-Host '[fix] 防火墙未放行 TCP 8788 → 添加规则（可能弹 UAC）'
                $fwCmd = 'netsh advfirewall firewall add rule name="Baihua Server 8788" dir=in action=allow protocol=TCP localport=8788'
            }
            $ok = Invoke-ElevatedCmdFile @('@echo off', $fwCmd)
            if ($ok) {
                if ($fwState.State -eq 'unknown') {
                    # COM 查不到规则时退回归一化检查：只看自己那条规则名
                    $null = netsh advfirewall firewall show rule name='Baihua Server 8788' 2>$null
                    $ok = ($LASTEXITCODE -eq 0)
                } else {
                    $ok = ((Get-FirewallPortState 8788).State -eq 'allowed')
                }
            }
            $detail = ''
            if (-not $ok) { $detail = '需要管理员：' + $fwCmd }
            [void]$actions.Add([pscustomobject]@{ action = '放行防火墙 TCP 8788'; ok = $ok; detail = $detail })
            if ($ok) { Write-Host '[fix]   ok' -ForegroundColor Green }
        }
    }

    # 3) 局域网统一入口 :80 portproxy 未配置 → 重建（先清可能挂死的旧规则；需要管理员）
    $proxyOut = (netsh interface portproxy show v4tov4 2>$null | Out-String)
    $proxyRows = @($proxyOut -split "`r?`n" | Where-Object { $_ -match '^\s*\S+\s+80\s+\S+\s+\d+' })
    if (@($proxyRows | Where-Object { $_ -match '127\.0\.0\.1\s+8788' }).Count -eq 0) {
        Write-Host '[fix] 局域网入口 :80 未配置 → 添加 portproxy + 防火墙规则（可能弹 UAC）'
        $ok = Invoke-ElevatedCmdFile @(
            '@echo off',
            'netsh interface portproxy delete v4tov4 listenport=80 listenaddress=0.0.0.0 >nul 2>&1',
            'netsh interface portproxy add v4tov4 listenport=80 connectport=8788 connectaddress=127.0.0.1',
            'netsh advfirewall firewall add rule name="Baihua LAN 80" dir=in action=allow protocol=TCP localport=80'
        )
        if ($ok) {
            $proxy2 = (netsh interface portproxy show v4tov4 2>$null | Out-String)
            $ok = (@(($proxy2 -split "`r?`n") | Where-Object { $_ -match '127\.0\.0\.1\s+8788' }).Count -gt 0)
        }
        $detail = ''
        if (-not $ok) { $detail = '需要管理员：bh lan on（或手动 netsh interface portproxy add v4tov4 listenport=80 connectport=8788 connectaddress=127.0.0.1）' }
        [void]$actions.Add([pscustomobject]@{ action = '配置局域网入口 :80 -> 127.0.0.1:8788'; ok = $ok; detail = $detail })
        if ($ok) { Write-Host '[fix]   ok' -ForegroundColor Green }
    }

    # 4) bh 定位器（不在 PATH 时新终端里没有 bh 命令）
    $binDir = Join-Path $HOME '.local\bin'
    $locator = Join-Path $binDir 'bh.cmd'
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $onPath = @(($userPath -split ';') | Where-Object { $_ -and ($_.TrimEnd('\') -ieq $binDir) })
    if (-not (Test-Path $locator) -or $onPath.Count -eq 0) {
        $installer = Join-Path $Root 'tools\bh\bh.ps1'
        if (Test-Path $installer) {
            Write-Host '[fix] 定位器缺失或不在 PATH → 安装（bh install）'
            & $installer install | Out-Null
            $ok = (Test-Path $locator)
            [void]$actions.Add([pscustomobject]@{ action = '安装 bh 定位器并写入用户 PATH'; ok = $ok; detail = '' })
            if ($ok) { Write-Host '[fix]   ok（新开的终端才生效）' -ForegroundColor Green }
        }
    }

    # 5) OVMS 容器停着 → 拉起（只在容器已存在的前提下；没装交给 doctor 的 WARN）
    $ov = Get-OvmsState -SkipModels
    if ($ov.Engine -eq 'wslc' -and $ov.ContainerState -ne 'running') {
        Write-Host ('[fix] OVMS 容器 ' + $ov.Container + ' 停着 → 启动')
        Start-Ovms | Out-Null
        $ov2 = Get-OvmsState -SkipModels
        [void]$actions.Add([pscustomobject]@{ action = '启动 OVMS 容器 ' + $ov.Container; ok = $ov2.PortOpen; detail = '' })
    }

    # 6) AI 对话页容器已创建未运行 → 拉起（容器不存在交给 doctor 的 WARN，不自动拉镜像）
    if ((Get-WslcExe) -and -not (Test-PortOpen $OpenWebUiPort)) {
        $owState = Get-OpenWebUiContainerState
        if ($owState -and $owState -ne 'running') {
            Write-Host '[fix] open-webui 容器未运行 → 启动'
            Start-OpenWebUi
            [void]$actions.Add([pscustomobject]@{ action = '启动 open-webui 容器'; ok = (Test-PortOpen $OpenWebUiPort); detail = '' })
        }
    }

    # 7) 清理遗留的一次性启动任务
    $leftover = @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -like 'bh-start-*' })
    foreach ($t in $leftover) {
        Write-Host ('[fix] 删除遗留计划任务 ' + $t.TaskName)
        $ok = $true
        try { Unregister-ScheduledTask -TaskName $t.TaskName -Confirm:$false -ErrorAction Stop } catch { $ok = $false }
        $detail = ''
        if (-not $ok) { $detail = '需要管理员：Unregister-ScheduledTask -TaskName ' + $t.TaskName }
        [void]$actions.Add([pscustomobject]@{ action = '删除遗留启动任务 ' + $t.TaskName; ok = $ok; detail = $detail })
    }

    # 8) 构建产物缺失 → bh build（最慢，放最后；部署包形态不能 build，只提示）
    $missing = @()
    foreach ($svc in $Services) {
        $exe = Join-Path $OutDir ($svc.Name + '\' + $svc.Exe)
        if (-not (Test-Path $exe)) { $missing += $svc.Name }
    }
    if ($missing.Count -gt 0) {
        if ($IsPackageLayout) {
            Write-Warning ('[fix] 部署包产物缺失（apps\：' + ($missing -join ', ') + '）：请重新下载部署包并解压')
            [void]$actions.Add([pscustomobject]@{ action = '构建产物'; ok = $false; detail = '部署包形态不能 bh build；请重新下载部署包' })
        } else {
            Write-Host ('[fix] 缺少构建产物（' + ($missing -join ', ') + '）→ 执行 bh build（首次要几分钟）')
            # build 会先停掉在跑的服务（否则 exe 被占用）；记下来，构建成功后原样拉回去
            $wereUp = @()
            foreach ($svc in $Services) { if (Test-PortOpen $svc.Port) { $wereUp += $svc.Name } }
            try {
                Invoke-Build -WillRestart
                $ok = $true
                foreach ($svc in $Services) {
                    if (-not (Test-Path (Join-Path $OutDir ($svc.Name + '\' + $svc.Exe)))) { $ok = $false }
                }
                [void]$actions.Add([pscustomobject]@{ action = '构建产物（dotnet publish）'; ok = $ok; detail = '' })
                if ($ok -and $wereUp.Count -gt 0) {
                    Write-Host ('[fix] 构建前在跑的服务（' + ($wereUp -join ', ') + '）→ 重新拉起')
                    Start-Services
                }
            } catch {
                [void]$actions.Add([pscustomobject]@{ action = '构建产物（dotnet publish）'; ok = $false; detail = $_.Exception.Message })
            }
        }
    }

    return ,$actions
}

# ---- 登录自启（用户级 Startup 目录：不需要管理员，也不碰系统服务）----------------
$StartupDir = Get-KnownFolder 'Startup'
if (-not $StartupDir) { $StartupDir = [IO.Path]::Combine($env:APPDATA, 'Microsoft', 'Windows', 'Start Menu', 'Programs', 'Startup') }
$AutostartFile = Join-Path $StartupDir 'baihua-native.cmd'
$OvmsStartupFile = Join-Path $StartupDir 'ovms-wslc.cmd'

function Get-BhShimPath {
    # 优先已安装的定位器（仓库搬家/改名都不失效），否则用仓库内入口
    $loc = Join-Path $HOME '.local\bin\bh.cmd'
    if (Test-Path $loc) { return $loc }
    return (Join-Path $Root 'tools\bh\bh.cmd')
}

function Show-Autostart {
    $lnk = Join-Path $StartupDir 'baihua-native.lnk'
    $cmdFile = Join-Path $StartupDir 'baihua-native.cmd'
    # 旧名（wslc 时代，2026-11-25 前生成）：指向的仍是 bh start，功能等价，只是文件名叫 wslc。
    # 以前只认 native 两个名字 → 明明有自启项却报「未启用」，重新跑 on 又留下两份。
    $legacyLnk = Join-Path $StartupDir 'baihua-wslc.lnk'
    $legacyCmd = Join-Path $StartupDir 'baihua-wslc.cmd'
    Write-Host '[autostart] 百花（native）登录自启（用户级 Startup 目录，不需要管理员）'
    if (Test-Path $lnk) {
        Write-Host '[autostart] 状态: 已启用（无窗口：.lnk → bh-launch.exe）' -ForegroundColor Green
        Write-Host ('[autostart] 文件: ' + $lnk)
    } elseif (Test-Path $cmdFile) {
        Write-Host '[autostart] 状态: 已启用（旧式 .cmd，登录时会闪一个最小化控制台）' -ForegroundColor Yellow
        Write-Host ('[autostart] 文件: ' + $cmdFile + '  ← 重新执行 bh autostart on 可换成无窗口的 .lnk')
    } elseif ((Test-Path $legacyLnk) -or (Test-Path $legacyCmd)) {
        $f = if (Test-Path $legacyLnk) { $legacyLnk } else { $legacyCmd }
        Write-Host '[autostart] 状态: 已启用（旧名遗留项，功能正常）' -ForegroundColor Yellow
        Write-Host ('[autostart] 文件: ' + $f + '  ← 重新执行 bh autostart on 会换成新名字')
    } else {
        Write-Host '[autostart] 状态: 未启用' -ForegroundColor DarkGray
        Write-Host '[autostart] 开启: bh autostart on'
    }
    Write-Host '[autostart] 动作: 登录时执行 bh start（幂等：已在跑的服务不会重复起）'
    $ps1Shim = if (Test-Path (Join-Path $HOME '.local\bin\bh.ps1')) { Join-Path $HOME '.local\bin\bh.ps1' } else { Join-Path $Root 'tools\bh\bh.ps1' }
    Write-Host ('[autostart] 入口: ' + $ps1Shim)
    if (Test-Path (Join-Path $HOME '.local\bin\bh.cmd')) {
        Write-Host ('[autostart] 入口: ' + (Join-Path $HOME '.local\bin\bh.cmd') + '（已安装定位器，仓库搬家不影响）')
    } else {
        Write-Host ('[autostart] 入口: ' + (Join-Path $Root 'tools\bh\bh.cmd') + '（仓库内入口；仓库搬家后需重新 bh autostart on）')
    }
    if (Test-Path $OvmsStartupFile) {
        Write-Host '[autostart] OVMS: 有自己的自启项 ovms-wslc.cmd（模型服务独立于百花本体）'
    } else {
        Write-Host '[autostart] OVMS: 没有开机自启项（需要时参考 %BAIHUA_HOME%\ovms\README.md）'
    }
    Write-Host '[autostart] 说明: 只启动已构建的产物（仓库 out\native / 部署包 apps\）；仓库形态改了代码要先 bh build；日志见 bh logs server|webui'
}

function Get-BhPs1ShimPath {
    # 自启走 powershell -File <ps1>：优先已安装的定位器（仓库搬家不失效），否则仓库入口
    $loc = Join-Path $HOME '.local\bin\bh.ps1'
    if (Test-Path $loc) { return $loc }
    return (Join-Path $Root 'tools\bh\bh.ps1')
}

function Enable-Autostart {
    if (-not (Test-Path $StartupDir)) { New-Item -ItemType Directory -Force -Path $StartupDir | Out-Null }
    $launcher = Get-BhLauncherExe
    $ps1Shim = Get-BhPs1ShimPath
    if ($launcher) {
        # .lnk → bh-launch.exe（GUI 子系统，无控制台）→ powershell -File bh.ps1 start
        # 必须用 .lnk 而不是 .cmd：Explorer 跑 .cmd 一定会分配一个控制台窗口（start /min 只是最小化）
        $lnk = Join-Path $StartupDir 'baihua-native.lnk'
        $shell = New-Object -ComObject WScript.Shell
        $sc = $shell.CreateShortcut($lnk)
        $sc.TargetPath = $launcher
        $sc.Arguments = '--ps1 "' + $ps1Shim + '" start'
        $sc.WorkingDirectory = Split-Path -Parent $ps1Shim
        $sc.WindowStyle = 7
        $sc.Description = 'baihua dev autostart (silent)'
        $sc.Save()
        Remove-Item (Join-Path $StartupDir 'baihua-native.cmd') -Force -ErrorAction SilentlyContinue
        Write-Host ('[autostart] 已启用: ' + $lnk) -ForegroundColor Green
        Write-Host '[autostart] 走 bh-launch.exe（GUI 子系统，无控制台）：登录时不会弹黑框'
    } else {
        $shim = Get-BhShimPath
        $lines = @(
            '@echo off',
            'rem baihua native autostart - generated by: bh autostart on',
            'rem action: bh start (idempotent). disable with: bh autostart off',
            ('start "baihua" /min "' + $shim + '" start')
        )
        Set-Content -Path (Join-Path $StartupDir 'baihua-native.cmd') -Value $lines -Encoding ASCII
        Write-Warning '[autostart] 没能生成 bh-launch.exe，退回 .cmd（登录时会有个最小化控制台窗口）'
    }
    if (-not (Test-Path (Join-Path $HOME '.local\bin\bh.ps1'))) {
        Write-Warning '[autostart] 用的是仓库内入口；建议先 bh install（装定位器），仓库搬家后才不用重开自启'
    }
    # 旧名（wslc 时代）清理：留着会和新的 .lnk 各跑一次 bh start（幂等，但没必要）
    foreach ($legacy in @('baihua-wslc.lnk', 'baihua-wslc.cmd')) {
        $p = Join-Path $StartupDir $legacy
        if (Test-Path $p) {
            Remove-Item $p -Force -ErrorAction SilentlyContinue
            Write-Host ('[autostart] 已清理旧名自启项: ' + $legacy)
        }
    }
    Write-Host '[autostart] 下次登录生效（现在想看效果：bh start）'
}

function Disable-Autostart {
    $removed = @()
    foreach ($f in @('baihua-native.lnk', 'baihua-native.cmd', 'baihua-wslc.lnk', 'baihua-wslc.cmd')) {
        $path = Join-Path $StartupDir $f
        if (Test-Path $path) { Remove-Item $path -Force -ErrorAction SilentlyContinue; $removed += $f }
    }
    if ($removed.Count -gt 0) {
        Write-Host ('[autostart] 已关闭（删除 ' + ($removed -join ', ') + '）') -ForegroundColor Green
    } else {
        Write-Host '[autostart] 本来就是关闭状态' -ForegroundColor DarkGray
    }
}

switch ($Command.ToLower()) {
    'build'     { Invoke-Build (Get-ServiceArgs) }
    'build-restart' {
        $names = Get-ServiceArgs
        # open-webui / openvino 是本仓库之外的东西（wslc 容器 / 外部 OVMS），没有编译目标，
        # 明确提示而不是走 Resolve-ServiceList 打一句 unknown 就静默退出。
        $split = Split-ServiceArgs $names
        foreach ($s in $split.Special) {
            $why = if ($s -eq 'open-webui') { 'wslc 容器，非本仓库构建' } else { '外部 OVMS，非本仓库构建' }
            Write-Warning "[build-restart] $s 没有编译目标（$why）；如需重启请用: bh restart $s"
            $script:ExitCode = 1   # 什么都没编译也没重启，不能算成功
        }
        $regular = @($split.Regular | Where-Object { $_ })
        if ($names.Count -gt 0 -and $regular.Count -eq 0) { break }
        $targets = Resolve-ServiceList $regular
        if ($targets.Count -eq 0) { break }
        Invoke-Build $targets.Name -WillRestart
        if ($targets.Count -eq $Services.Count) {
            Start-Services
        } else {
            $failed = Start-Targets $targets 'build-restart'
            # 以前这里无条件打印 done：服务根本没监听也报「done: server」（2026-12-12 实测）
            if ($failed.Count -eq 0) { Write-Host "[build-restart] done: $($targets.Name -join ', ')" }
        }
    }
    'start'     {
        $names = Get-ServiceArgs
        if ($names.Count -eq 0) { Start-Services; break }
        # 特殊服务（open-webui/openvino）先处理；其余交给 $Services。
        # 注意：过滤后若为空不能再调 Resolve-ServiceList —— 它对空数组会返回**全部**
        # $Services，那样 `bh start open-webui` 会误把 server+webui 一起拉起来。
        $split = Split-ServiceArgs $names
        foreach ($s in $split.Special) { Start-Special $s }
        $regular = @($split.Regular | Where-Object { $_ })
        if ($regular.Count -gt 0) {
            $targets = Resolve-ServiceList $regular
            if ($targets.Count -gt 0) { $null = Start-Targets $targets 'start' }
        }
    }
    'stop'      {
        $names = Get-ServiceArgs
        if ($names.Count -eq 0) { Stop-Services; break }
        $split = Split-ServiceArgs $names
        foreach ($s in $split.Special) { Stop-Special $s }
        $regular = @($split.Regular | Where-Object { $_ })
        if ($regular.Count -gt 0) {
            $targets = Resolve-ServiceList $regular
            if ($targets.Count -gt 0) {
                $failed = Stop-Targets $targets
                if ($failed.Count -eq 0) { Write-Host "[stop] done: $($targets.Name -join ', ')" }
            }
        }
    }
    'restart'   {
        $names = Get-ServiceArgs
        if ($names.Count -eq 0) { Stop-Services; Start-Services; break }
        $split = Split-ServiceArgs $names
        foreach ($s in $split.Special) { Stop-Special $s }
        foreach ($s in $split.Special) { Start-Special $s }
        $regular = @($split.Regular | Where-Object { $_ })
        if ($regular.Count -gt 0) {
            $targets = Resolve-ServiceList $regular
            if ($targets.Count -gt 0) {
                $failed = Stop-Targets $targets
                Write-Host "[restart] restarting: $($targets.Name -join ', ')"
                foreach ($svc in $targets) {
                    if ($failed -contains $svc.Name) { Write-Warning "[restart] $($svc.Name) 未停下，跳过启动" }
                }
                $toStart = @($targets | Where-Object { $failed -notcontains $_.Name })
                if ($toStart.Count -gt 0) { $null = Start-Targets $toStart 'restart' }
            }
        }
    }
    'update'    { Update-Services }
    'status'    { if ($Arg1 -eq '--json') { Show-StatusJson } else { Show-Status } }
    'backup'    { Invoke-Backup (Get-ServiceArgs) }
    'restore'   {
        # 用法: bh restore <backup.zip> [-y|--yes]；-y 跳过确认（脚本/CI 用）
        $rArgs = @(Get-ServiceArgs)
        $zip = ''
        $assumeYes = $false
        foreach ($a in $rArgs) {
            if ([string]::IsNullOrWhiteSpace($a)) { continue }
            if ($a -in @('-y', '--yes')) { $assumeYes = $true }
            elseif (-not $zip) { $zip = $a }
            else { Write-Warning ("[restore] 忽略多余参数: $a") }
        }
        Invoke-Restore $zip -AssumeYes:$assumeYes
    }
    'doctor'    {
        # --fix 先自动修「可确定修的项」，再照常体检（体检失败 => 退出码 1，便于脚本/CI 判断）
        $docArgs = @(Get-ServiceArgs)
        $asJson = ($docArgs -contains '--json')
        $doFix = ($docArgs -contains '--fix')
        $script:NoElevate = ($docArgs -contains '--no-elevate') -or ($docArgs -contains '--no-uac')
        $fixes = @()
        if ($doFix) {
            if ($asJson) {
                # --json 时 stdout 必须是纯 JSON：Write-Host/Write-Warning 走 info/warning 流（6/3），
                # 调用方 `*>&1` 会把它们混进来，直接丢弃（修复结果在 JSON 的 fixes 字段里）
                $fixes = Invoke-DoctorFix 3>$null 6>$null
            } else {
                $fixes = Invoke-DoctorFix
                Write-Host ''
            }
        }
        if ($asJson) { Show-DoctorJson -Fixes $fixes }
        else {
            $failCount = Show-Doctor
            if ($failCount -gt 0) { exit 1 }
        }
    }
    'launcher-path' {
        # 内部用：确保 bh-launch.exe 存在并打印路径（wslc 的 autostart 也复用它）
        $lp = Get-BhLauncherExe
        if ($lp) { Write-Output $lp; exit 0 }
        exit 1
    }
    'autostart' {
        # 用户级 Startup 目录（不需要管理员）；on=写 baihua-native.cmd，登录时跑 bh start
        switch ($Arg1.ToLower()) {
            'on'      { Enable-Autostart }
            'enable'  { Enable-Autostart }
            'off'     { Disable-Autostart }
            'disable' { Disable-Autostart }
            default   { Show-Autostart }
        }
    }
    'logs'      {
        # 支持: bh logs server 100 / bh logs server -f（跟随）/ bh logs server -e（stderr 日志）
        $svcName = ''; $count = 50; $follow = $false; $errLog = $false
        foreach ($a in @(Get-ServiceArgs)) {
            if ([string]::IsNullOrWhiteSpace($a)) { continue }
            switch -Regex ($a) {
                '^(-f|--follow)$'       { $follow = $true }
                '^(-e|--err|--stderr)$' { $errLog = $true }
                '^\d+$'                 { $count = [int]$a }
                default {
                    if (-not $svcName) { $svcName = $a.ToLower() }
                    else { Write-Warning ("[logs] 忽略多余参数: $a") }
                }
            }
        }
        if (-not $svcName) { $svcName = 'server' }
        Show-Logs $svcName $count -Follow:$follow -ErrLog:$errLog
    }
    'ovms'      { Invoke-OvmsCommand }
    'openvino'  { Invoke-OvmsCommand }
    'dashboard' {
        $dArgs = @(Get-ServiceArgs)
        Open-Dashboard -NoOpen:($dArgs -contains '--no-open') -NoStart:($dArgs -contains '--no-start')
    }
    'shortcut'  { Invoke-Shortcut (Get-ServiceArgs) }
    'open'      { Start-Process 'http://127.0.0.1:5177' }
    'open-webui' { Invoke-OpenWebUI $Arg1 }
    'openobserve' { Invoke-OpenObserve $Arg1 }
    'help'      { Help-Text }
    default     { Help-Text }
}

# 失败一律体现在退出码上（脚本 / CI / DSH 桥据此判断）：以前这里无条件 exit 0，
# 编译失败、服务没监听、外来进程占端口、服务名写错，调用方全都看到「成功」。
exit $script:ExitCode
