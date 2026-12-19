# ============================================================
# 重启本机 OVMS（:8000）并等待配置里的模型全部就绪
# ------------------------------------------------------------
# 为什么会存在这个脚本：
#   早期版本用 `sc.exe stop/start ovms`，而本机自 2026-11-15 起 OVMS 已改为
#   WSL3 容器（wslc，容器名 ovms-gpu），Windows 服务 ovms 也已卸载 —— 于是
#   sc.exe 直接报 1060「服务不存在」，脚本静默往下走，等于「重启」了空气。
#   现在按实际形态分派，三种情况都覆盖：
#     1) 存在 wslc 容器 ovms-gpu  → wslc stop / wslc start   （现行形态）
#     2) 否则存在 Windows 服务 ovms → sc.exe stop / start     （历史形态，回滚后才会命中）
#     3) 两者都没有               → 明确报错，改用 bh ovms start
#   等待方式也不再固定 sleep，而是按 config.container.json 的期望模型清单轮询
#   /v1/models，全部出现才算就绪（OVMS 首次加载 3B+ 模型通常 40–120s）。
#
# 用法（普通 PowerShell 即可，不需要管理员）:
#   powershell -ExecutionPolicy Bypass -File restart-ovms.ps1
#   powershell -ExecutionPolicy Bypass -File restart-ovms.ps1 -ConfigName config.container.cpu.json
#
# 输出：控制台进度 + 结果写回 $BAIHUA_HOME\models\ovms_restart_result.txt
#      （首行 OK: <模型清单> 或 Error: <原因>，退出码 0 / 1）
# 说明：日常启停优先用 `bh ovms start|stop|restart|status|logs`；本脚本用于
#      不进 bh 的场景（开机脚本、CI、改了 config 之后的自检）。
# ============================================================
param(
    [string]$ContainerName  = 'ovms-gpu',
    [string]$ServiceName    = 'ovms',
    [string]$ModelsDir      = '',
    [string]$ConfigName     = 'config.container.json',
    [string]$Url            = 'http://127.0.0.1:8000',
    [int]$ReadyTimeoutSec   = 300
)
$ErrorActionPreference = 'Stop'

if (-not $ModelsDir) {
    $DataHome  = if ($env:BAIHUA_HOME) { $env:BAIHUA_HOME } else { Join-Path $HOME '.baihua' }
    $ModelsDir = Join-Path $DataHome 'models'
}

$outFile = Join-Path $ModelsDir 'ovms_restart_result.txt'
$wslc    = 'C:\Program Files\WSL\wslc.exe'

function Get-ExpectedModels {
    $cfgPath = Join-Path $ModelsDir $ConfigName
    if (-not (Test-Path -LiteralPath $cfgPath)) { return @() }
    $cfg = Get-Content -LiteralPath $cfgPath -Raw | ConvertFrom-Json
    return @($cfg.model_config_list | ForEach-Object { $_.config.name })
}

function Wait-ModelsReady {
    param([string[]]$Expected, [int]$TimeoutSec = 300)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    do {
        try {
            $ids = @((Invoke-RestMethod -Uri ($Url + '/v1/models') -TimeoutSec 3).data | ForEach-Object { $_.id })
            $missing = @($Expected | Where-Object { $ids -notcontains $_ })
            if ($missing.Count -eq 0) { return ($ids -join ', ') }
        } catch { }
        Start-Sleep -Seconds 5
    } while ((Get-Date) -lt $deadline)
    return $null
}

$expected = Get-ExpectedModels
$isContainer = $false
if (Test-Path -LiteralPath $wslc) {
    & $wslc inspect $ContainerName *> $null
    $isContainer = ($LASTEXITCODE -eq 0)
}
$hasService = [bool](Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)

try {
    if ($isContainer) {
        Write-Host "[restart] wslc 容器 $ContainerName → stop / start"
        & $wslc stop $ContainerName | Out-Null
        Start-Sleep -Seconds 3
        & $wslc start $ContainerName | Out-Null
    }
    elseif ($hasService) {
        Write-Host "[restart] Windows 服务 $ServiceName → stop / start"
        & sc.exe stop $ServiceName | Out-Null
        Start-Sleep -Seconds 5
        & sc.exe start $ServiceName | Out-Null
    }
    else {
        throw "本机既没有 wslc 容器 $ContainerName，也没有 Windows 服务 $ServiceName；请改用 bh ovms start 或 %BAIHUA_HOME%\ovms\start-ovms-wslc.ps1"
    }

    if ($expected.Count -eq 0) {
        Write-Host "[restart] $ConfigName 未解析到模型清单，仅等待 $Url 可达"
    } else {
        Write-Host "[restart] 等待模型就绪（最多 ${ReadyTimeoutSec}s）：$($expected -join ', ')"
    }
    $ready = Wait-ModelsReady -Expected $expected -TimeoutSec $ReadyTimeoutSec
    if ($ready) {
        ('OK: ' + $ready) | Out-File -LiteralPath $outFile -Encoding UTF8
        Write-Host "[restart] 就绪：$ready"
        exit 0
    }

    $logHint = if ($isContainer) { 'wslc logs --tail 100 ' + $ContainerName } else { 'Get-EventLog -LogName Application -Source ovms -Newest 20' }
    ('Error: ' + $ReadyTimeoutSec + 's 内未就绪（期望 ' + ($expected -join ', ') + '）') | Out-File -LiteralPath $outFile -Encoding UTF8
    Write-Warning "[restart] ${ReadyTimeoutSec}s 内未就绪；日志：$logHint"
    exit 1
}
catch {
    ('Error: ' + $_.Exception.Message) | Out-File -LiteralPath $outFile -Encoding UTF8
    Write-Warning ('[restart] ' + $_.Exception.Message)
    exit 1
}
