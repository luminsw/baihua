#Requires -Version 7.0
<#
.SYNOPSIS
    拦截 WebUI 里「新增的」硬编码颜色字面量，防暗色模式再出现白纸黑字 / 深灰压深灰。

.DESCRIPTION
    KNOWN_ISSUES_2026-12-09 第一节的问题全是同一个模式：**前景写死、背景走变量**。
    全局覆盖只能救走变量的那部分，页面内 <style> 与 inline style= 的字面量会绕过所有全局覆盖。

    存量很长（首次接入时 500+ 处），所以这里用的是「棘轮」而不是「一把清零」：

      · 基线文件 scripts/webui-colors-baseline.txt 记录每个文件当前的违规条数；
      · 违规数 > 基线 → 失败（新增了字面量）；
      · 违规数 < 基线 → 通过，并提示把基线调小（鼓励顺手清理，不强制）；
      · 基线里没有的文件出现字面量 → 失败（新页面一律不许写字面量）。

    这样今天就能绿灯进 CI，同时保证债只减不增。

    判定口径（只看 .razor；.css 里定义令牌本身必须写字面量）：
      1. 十六进制颜色：#rgb / #rgba / #rrggbb / #rrggbbaa
      2. 颜色属性上的具名颜色：color / background / border-color / fill / stroke ...

.PARAMETER Path
    扫描根目录，默认 services/Baihua.Web。

.PARAMETER WriteBaseline
    用当前扫描结果重写基线文件（清理完存量后用它，或首次接入时用）。

.PARAMETER Warn
    只报告不失败（退出码 0）。

.EXAMPLE
    pwsh scripts/check-webui-colors.ps1                 # CI / 提交前：严格模式
    pwsh scripts/check-webui-colors.ps1 -Warn           # 本地先看看
    pwsh scripts/check-webui-colors.ps1 -WriteBaseline  # 清理后刷新基线
#>
[CmdletBinding()]
param(
    [string]$Path,
    [switch]$WriteBaseline,
    [switch]$Warn
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $Path) { $Path = Join-Path $repoRoot 'services/Baihua.Web' }
if (-not (Test-Path -LiteralPath $Path)) { throw "扫描目录不存在: $Path" }

$baselineFile = Join-Path $PSScriptRoot 'webui-colors-baseline.txt'

# ── 判定规则 ───────────────────────────────────────────────────────────
$hexColor = '#(?:[0-9a-fA-F]{8}|[0-9a-fA-F]{6}|[0-9a-fA-F]{4}|[0-9a-fA-F]{3})\b'
$namedColor = '(?:color|background|background-color|border-color|border|outline-color|fill|stroke|box-shadow)\s*:\s*(?:white|black|silver|gray|grey|navy|maroon|olive|teal|purple|fuchsia|lime|aqua)\b'
$violation = [regex]::new("($hexColor)|($namedColor)")

$files = Get-ChildItem -LiteralPath $Path -Recurse -Filter *.razor -File |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj|node_modules)[\\/]' } |
    Sort-Object FullName

# ── 扫描 ───────────────────────────────────────────────────────────────
$counts = @{}
$details = @{}
foreach ($file in $files) {
    $rel = $file.FullName.Substring($repoRoot.Length).TrimStart('\', '/').Replace('\', '/')
    $n = 0
    $rows = [System.Collections.Generic.List[string]]::new()
    $lineNo = 0
    foreach ($line in Get-Content -LiteralPath $file.FullName -Encoding utf8) {
        $lineNo++
        # 一行只算一处：同一行里 #fff 出现三次也只代表「这行有字面量」
        if ($violation.IsMatch($line)) {
            $n++
            $rows.Add(("  {0}:{1}  {2}" -f $rel, $lineNo, $line.Trim()))
        }
    }
    if ($n -gt 0) { $counts[$rel] = $n; $details[$rel] = $rows }
}

# ── 写基线 ─────────────────────────────────────────────────────────────
if ($WriteBaseline) {
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine('# WebUI 颜色字面量基线（由 scripts/check-webui-colors.ps1 -WriteBaseline 生成）')
    [void]$sb.AppendLine('# 格式：<相对路径>=<当前违规行数>；只允许减少，不允许增加。')
    [void]$sb.AppendLine("# 生成时间：$(Get-Date -Format 'yyyy-MM-dd HH:mm')  文件数：$($counts.Count)  合计：$(($counts.Values | Measure-Object -Sum).Sum)")
    foreach ($k in ($counts.Keys | Sort-Object)) { [void]$sb.AppendLine("$k=$($counts[$k])") }
    [System.IO.File]::WriteAllText($baselineFile, $sb.ToString(), (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "已写入基线 $baselineFile（$($counts.Count) 个文件，合计 $(($counts.Values | Measure-Object -Sum).Sum) 处）" -ForegroundColor Green
    exit 0
}

# ── 读基线 ─────────────────────────────────────────────────────────────
$baseline = @{}
if (Test-Path -LiteralPath $baselineFile) {
    foreach ($line in Get-Content -LiteralPath $baselineFile -Encoding utf8) {
        $t = $line.Trim()
        if (-not $t -or $t.StartsWith('#')) { continue }
        $i = $t.LastIndexOf('=')
        if ($i -le 0) { continue }
        $baseline[$t.Substring(0, $i).Trim()] = [int]$t.Substring($i + 1).Trim()
    }
}

# ── 比对 ───────────────────────────────────────────────────────────────
$新增 = @()
$恶化 = @()
$改善 = @()
foreach ($rel in $counts.Keys) {
    $now = $counts[$rel]
    if (-not $baseline.ContainsKey($rel)) { $新增 += $rel; continue }
    $was = $baseline[$rel]
    if ($now -gt $was) { $恶化 += [pscustomobject]@{ File = $rel; Was = $was; Now = $now } }
    elseif ($now -lt $was) { $改善 += [pscustomobject]@{ File = $rel; Was = $was; Now = $now } }
}
foreach ($rel in $baseline.Keys) {
    if (-not $counts.ContainsKey($rel)) { $改善 += [pscustomobject]@{ File = $rel; Was = $baseline[$rel]; Now = 0 } }
}

$failed = ($新增.Count -gt 0) -or ($恶化.Count -gt 0)

if ($改善.Count -gt 0) {
    Write-Host "↓ 有 $($改善.Count) 个文件的字面量比基线更少了（可以 -WriteBaseline 收紧基线）：" -ForegroundColor Green
    foreach ($x in $改善) { Write-Host ("  {0}  {1} → {2}" -f $x.File, $x.Was, $x.Now) -ForegroundColor DarkGreen }
    Write-Host ""
}

if (-not $failed) {
    Write-Host "✔ WebUI 颜色检查通过：没有新增颜色字面量（扫描 $($files.Count) 个 .razor）" -ForegroundColor Green
    exit 0
}

Write-Host "✘ WebUI 颜色检查失败：出现了新的硬编码颜色（暗色模式下不会跟随主题）" -ForegroundColor Red
Write-Host ""
if ($新增.Count -gt 0) {
    Write-Host "新文件里用了字面量（基线中没有这些文件）：" -ForegroundColor Yellow
    foreach ($rel in $新增) {
        Write-Host ("  {0}  （{1} 处）" -f $rel, $counts[$rel]) -ForegroundColor Yellow
        if ($details.ContainsKey($rel)) { $details[$rel] | ForEach-Object { Write-Host $_ -ForegroundColor DarkGray } }
    }
    Write-Host ""
}
if ($恶化.Count -gt 0) {
    Write-Host "已有文件的字面量变多了：" -ForegroundColor Yellow
    foreach ($x in $恶化) {
        Write-Host ("  {0}  {1} → {2}" -f $x.File, $x.Was, $x.Now) -ForegroundColor Yellow
        if ($details.ContainsKey($x.File)) {
            $details[$x.File] | Select-Object -First $x.Now | ForEach-Object { Write-Host $_ -ForegroundColor DarkGray }
        }
    }
    Write-Host ""
}

Write-Host '改法：换成 --bh-* 令牌（surface / surface-2 / surface-3 / ink-300..900 / border /' -ForegroundColor Cyan
Write-Host '      border-strong / brand-* / cta / on-cta / danger(-bg) / warning(-bg) / success(-bg) / chip-text）' -ForegroundColor Cyan
Write-Host '      确实无法变量化的（如二维码黑白色块），把该文件记进基线并写明理由。' -ForegroundColor Cyan

if ($Warn) {
    Write-Host ""
    Write-Host '（-Warn 模式：只报告，不阻断）' -ForegroundColor DarkGray
    exit 0
}
exit 1