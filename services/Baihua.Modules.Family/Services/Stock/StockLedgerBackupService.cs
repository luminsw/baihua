using Baihua.Contracts;
using Baihua.Contracts.Stock;
using Baihua.Data;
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
    /// 库文件与备份目录的落盘关系。默认两者都在 $BAIHUA_HOME 下，也就是同一块盘——
    /// 这块盘坏掉时库和备份一起没，备份只是防「误删/误恢复」，防不了「盘坏」。
    /// 用户看不到这一点，所以直接算给他看。
    ///
    /// 判定只比路径根（Windows 盘符 / UNC 共享名）。Linux 上所有挂载点在路径上都是 "/"，
    /// 要分辨得 stat 设备号，这里不做——「不知道」比「猜一个」诚实。
    /// </summary>
    public StockStorageLayoutDto DescribeStorage()
    {
        var dbPath = DbConnections.DatabasePath;
        var dbRoot = TryGetPathRoot(dbPath);
        var backupRoot = TryGetPathRoot(_dir);

        var same = ClassifyVolume(dbRoot, backupRoot);

        var hint = same switch
        {
            "same" => "备份与数据库在同一块盘：盘坏了两者一起丢，建议把 Stock:BackupDirectory 指到另一块盘或 NAS。",
            "different" => "备份与数据库不在同一卷，库里数据损坏或整盘损坏时还能从备份恢复。",
            _ => "无法判断是否同盘（非 Windows 盘符路径，或路径不可达），请自行确认备份是否落在独立磁盘上。"
        };

        return new StockStorageLayoutDto
        {
            DatabasePath = dbPath,
            BackupDirectory = _dir,
            SameVolume = same,
            Hint = hint
        };
    }

    /// <summary>
    /// 由两个路径根判定是否同卷。单独抽出来是为了能脱离文件系统测：
    /// 「同盘」这个结论一旦是猜的，用户就会以为备份是安全的。
    /// </summary>
    internal static string ClassifyVolume(string? databaseRoot, string? backupRoot)
    {
        if (databaseRoot == null || backupRoot == null) return "unknown";
        // Linux / macOS 上任何挂载点都表现为 "/"，从路径上分不出是不是同一块盘
        if (databaseRoot == "/" && backupRoot == "/") return "unknown";
        return string.Equals(databaseRoot, backupRoot, StringComparison.OrdinalIgnoreCase)
            ? "same"
            : "different";
    }

    private static string? TryGetPathRoot(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : root;
        }
        catch (Exception)
        {
            // 非法字符、路径过长、网络路径不可达都可能抛；这个字段只是提示，不该让接口 500
            return null;
        }
    }

    /// <summary>
    /// 写一份备份并按 Keep 轮转。空账本不写（避免每天生成一堆 0 条文件的噪音）。
    /// reason 会进文件名，便于区分 close / manual。
    /// </summary>
    public async Task<StockBackupResultDto> CreateAsync(string reason = "manual", CancellationToken ct = default)
    {
        var result = new StockBackupResultDto { Reason = reason };
        string? tmpPath = null;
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
            tmpPath = path + ".tmp";

            // 与 HTTP 导出共用同一份流式实现（PascalCase + 缩进，备份是给人读的明文）。
            // 先写 .tmp 再原子替换：流式是「边查边写」，中途失败会留下半个 JSON；
            // .tmp 不匹配 ListFiles 的 *.json 过滤，用户永远不会看到一份不完整的备份。
            StockLedgerExportMeta meta;
            await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None,
                             64 * 1024, useAsync: true))
            {
                meta = await _portfolio.WriteExportAsync(fs, StockLedgerExportStyle.File, null, ct);
            }

            var total = meta.Total;
            if (total == 0)
            {
                System.IO.File.Delete(tmpPath);
                tmpPath = null;
                result.Message = "账本还是空的，没有可备份的数据";
                return result;
            }

            System.IO.File.Move(tmpPath, path);
            tmpPath = null;

            result.Success = true;
            result.FileName = fileName;
            result.Path = path;
            result.Bytes = new FileInfo(path).Length;
            result.Counts = meta.Counts;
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
            // 取数或写文件失败：删掉半成品，别让 .tmp 变成看得见的备份
            if (tmpPath != null)
            {
                try { System.IO.File.Delete(tmpPath); } catch { /* 删不掉也只留 .tmp，不会被当备份读 */ }
            }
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
