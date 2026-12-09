using Baihua.Contracts;
using Baihua.Contracts.Stock;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 账本自动备份：收盘快照之后把整本账本（七表 + 费率）写成一个 JSON 到 $BAIHUA_HOME/backups，
/// 并按保留份数轮转（旧的先删）。备份是「能读、能带走、能灌回来」的明文文件，
/// 和数据库文件放一起，但不依赖 SQLite 能否打开——库坏了也能从最近一份备份恢复。
/// </summary>
public class StockLedgerBackupService
{
    private readonly StockPortfolioService _portfolio;
    private readonly ILogger<StockLedgerBackupService> _logger;
    private readonly string _dir;

    /// <summary>保留最近多少份（1–365，默认 14，约三周交易日）</summary>
    public int Keep { get; }

    /// <summary>是否启用自动备份（Stock:BackupEnabled，默认 true）</summary>
    public bool Enabled { get; }

    public StockLedgerBackupService(
        StockPortfolioService portfolio,
        IConfiguration configuration,
        ILogger<StockLedgerBackupService> logger)
    {
        _portfolio = portfolio;
        _logger = logger;
        Enabled = configuration.GetValue<bool?>("Stock:BackupEnabled") ?? true;
        Keep = Math.Clamp(configuration.GetValue<int?>("Stock:BackupKeep") ?? 14, 1, 365);
        // 默认 $BAIHUA_HOME/backups；可用 Stock:BackupDirectory 指到别处（测试也走这个键）
        _dir = configuration.GetValue<string?>("Stock:BackupDirectory") is { Length: > 0 } custom
            ? custom
            : Path.Combine(BaihuaPaths.Home, "backups");
    }

    /// <summary>备份目录（测试可传临时目录）</summary>
    public string Directory => _dir;

    /// <summary>
    /// 写一份备份并按 Keep 轮转。空账本不写（避免每天生成一堆 0 条文件的噪音）。
    /// reason 会进文件名，便于区分 close / manual。
    /// </summary>
    public async Task<StockBackupResultDto> CreateAsync(string reason = "manual", CancellationToken ct = default)
    {
        var result = new StockBackupResultDto { Reason = reason };
        StockLedgerExportDto ledger;
        try
        {
            ledger = await _portfolio.GetExportAsync(sinceUtc: null, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "自动备份：读取账本失败");
            result.Message = "读取账本失败：" + ex.Message;
            return result;
        }

        var total = ledger.Counts.Values.Sum();
        if (total == 0)
        {
            result.Message = "账本还是空的，没有可备份的数据";
            return result;
        }

        try
        {
            System.IO.Directory.CreateDirectory(_dir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var baseName = $"baihua-stock-ledger-{stamp}-{Sanitize(reason)}";
            var fileName = baseName + ".json";
            var path = Path.Combine(_dir, fileName);
            // 同一秒连点两次不能互相覆盖：撞名就加序号
            var seq = 1;
            while (System.IO.File.Exists(path))
            {
                seq++;
                fileName = $"{baseName}-{seq}.json";
                path = Path.Combine(_dir, fileName);
            }
            // 直接写文件流：Serialize 成字符串再落盘，大账本下会同时占「对象 + 整串 JSON」两份内存。
            // 缩进打开：备份是可读的明文，出事时能直接翻文件确认内容。
            await using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
                             64 * 1024, useAsync: true))
            {
                await System.Text.Json.JsonSerializer.SerializeAsync(fs, ledger,
                    StockPortfolioService.LedgerFileJson, ct);
            }
            result.Success = true;
            result.FileName = fileName;
            result.Path = path;
            result.Bytes = new FileInfo(path).Length;
            result.Counts = ledger.Counts;
            result.Removed = Prune();
            result.KeptCount = ListFiles().Count;
            result.Message = $"已备份 {total} 条数据 → {fileName}（{result.Bytes:N0} 字节，保留 {result.KeptCount} 份）";
            _logger.LogInformation("账本备份完成：{Message}", result.Message);
            if (result.Removed.Count > 0)
                _logger.LogInformation("账本备份轮转，删除旧备份 {Count} 份：{Files}",
                    result.Removed.Count, string.Join(" / ", result.Removed));
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "自动备份：写文件失败");
            result.Message = "写备份文件失败：" + ex.Message;
            return result;
        }
    }

    /// <summary>当前备份列表（新的在前）</summary>
    public List<StockBackupFileDto> ListFiles()
    {
        if (!System.IO.Directory.Exists(_dir)) return new List<StockBackupFileDto>();
        return new DirectoryInfo(_dir).EnumerateFiles("baihua-stock-ledger-*.json")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new StockBackupFileDto
            {
                FileName = f.Name, Bytes = f.Length, CreatedAt = f.LastWriteTime
            })
            .ToList();
    }

    /// <summary>只留最近 Keep 份，返回被删的文件名</summary>
    public List<string> Prune()
    {
        var removed = new List<string>();
        if (!System.IO.Directory.Exists(_dir)) return removed;
        var files = new DirectoryInfo(_dir).EnumerateFiles("baihua-stock-ledger-*.json")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();
        foreach (var f in files.Skip(Keep))
        {
            try
            {
                f.Delete();
                removed.Add(f.Name);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "删除旧备份失败：{File}", f.Name);
            }
        }
        return removed;
    }

    private static string Sanitize(string reason)
    {
        var cleaned = new string((reason ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        return string.IsNullOrEmpty(cleaned) ? "manual" : cleaned;
    }
}
