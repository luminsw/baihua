using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Baihua.Contracts.CompanyAccounting;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>解析出的一条银行/支付平台流水（尚未入账）。</summary>
public sealed record BankStatementRow(
    int LineNumber, DateTime Date, string Type, decimal Amount, string? Counterparty, string? Note,
    string? Category = null);

public sealed record BankStatementRowError(int LineNumber, string Message);

public sealed record BankStatementParseResult(
    List<BankStatementRow> Rows, List<BankStatementRowError> Errors, int SkippedCount);

/// <summary>
/// 银行流水 CSV 解析（纯函数，无 IO）：
/// 兼容常见网银导出（元数据抬头 + 表头 + 明细 + 页脚）、支付宝账单、微信支付账单；
/// 自动识别编码（UTF-8 / UTF-16 / GB18030）、分隔符（逗号 / 制表符 / 分号）、表头列与收支方向。
/// </summary>
public static class BankStatementCsvParser
{
    public const int MaxCsvBytes = 2 * 1024 * 1024;
    public const int MaxRows = 5000;
    public const int MaxCounterpartyLength = 100;
    public const int MaxNoteLength = 500;
    public const int MaxCategoryLength = 50;

    private const int HeaderScanLimit = 60;
    private const int DelimiterScanChars = 16000;

    private static readonly string[] DateKeywords =
        ["交易日期", "记账日期", "入账日期", "发生日期", "付款时间", "交易时间", "交易创建时间", "日期", "时间"];

    private static readonly string[] SingleAmountKeywords = ["交易金额", "发生额", "金额", "交易额"];
    private static readonly string[] IncomeColumnKeywords = ["收入", "贷方", "存入", "转入", "进账"];
    private static readonly string[] ExpenseColumnKeywords = ["支出", "借方", "支取", "转出", "出账"];

    private static readonly string[] CounterpartyKeywords =
        ["对方户名", "对方名称", "对方单位", "交易对方", "对方", "商户名称", "收款方", "付款方", "商家名称"];

    private static readonly string[] NoteKeywords =
        ["商品说明", "商品名称", "商品", "摘要", "用途", "附言", "交易说明", "交易类型", "交易备注", "备注", "说明"];

    private static readonly string[] RemarkKeywords = ["交易备注", "备注"];
    private static readonly string[] CategoryKeywords = ["分类"];

    private static readonly string[] StatusSkipKeywords =
        ["关闭", "失败", "取消", "撤销", "未支付", "等待付款", "待付款"];

    private sealed record ColumnMap(
        int DateColumn,
        int AmountColumn,
        int IncomeColumn,
        int ExpenseColumn,
        int DirectionColumn,
        int CounterpartyColumn,
        int NoteColumn,
        int RemarkColumn,
        int CategoryColumn,
        int StatusColumn);

    private sealed record CsvRecord(int LineNumber, List<string> Fields);

    private enum RowOutcome { Row, Skip, Error }

    /// <summary>
    /// 解析 CSV 字节为流水行。无法识别的表头 / 空文件 / 过大 / 行数超限抛 <see cref="ArgumentException"/>；
    /// 单行数据问题进入 Errors（带物理行号），交易关闭 / 不计收支 / 页脚等静默计入 SkippedCount。
    /// </summary>
    public static BankStatementParseResult Parse(byte[] content, string? fileName = null)
    {
        if (content is null || content.Length == 0)
            throw new ArgumentException("CSV 文件为空");
        if (content.Length > MaxCsvBytes)
            throw new ArgumentException($"文件过大（最多 {MaxCsvBytes / 1024 / 1024} MB）");

        var text = DecodeText(content);
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("CSV 文件为空");

        var delimiter = DetectDelimiter(text);
        var records = ParseCsvRecords(text, delimiter);

        ColumnMap? map = null;
        var headerIndex = -1;
        var scanLimit = Math.Min(records.Count, HeaderScanLimit);
        for (var i = 0; i < scanLimit; i++)
        {
            if (TryMapHeader(records[i].Fields, out var candidate))
            {
                headerIndex = i;
                map = candidate;
                break;
            }
        }
        if (map is null)
            throw new ArgumentException("未识别到表头：需要包含「日期」列和「金额」列（或「收入 / 支出」两列）");

        var rows = new List<BankStatementRow>();
        var errors = new List<BankStatementRowError>();
        var skipped = 0;
        var dataRowCount = 0;

        for (var i = headerIndex + 1; i < records.Count; i++)
        {
            var rec = records[i];
            if (rec.Fields.Count == 0 || rec.Fields.All(string.IsNullOrWhiteSpace)) continue;

            dataRowCount++;
            if (dataRowCount > MaxRows)
                throw new ArgumentException($"数据行过多（最多 {MaxRows} 行），请拆分文件后再导入");

            var outcome = ParseRow(rec, map, out var row, out var error);
            if (outcome == RowOutcome.Row)
                rows.Add(row!);
            else if (outcome == RowOutcome.Skip)
                skipped++;
            else
                errors.Add(new BankStatementRowError(rec.LineNumber, error!));
        }

        return new BankStatementParseResult(rows, errors, skipped);
    }

    /// <summary>按对方与备注关键词推断建议分类（仅建议，用户可在预览里逐行改）。</summary>
    public static string SuggestCategory(string type, string? counterparty, string? note)
    {
        var text = $"{counterparty} {note}";
        if (type == CompanyTransactionTypes.Income)
        {
            if (ContainsAny(text, "利息", "结息")) return "利息收入";
            if (ContainsAny(text, "补贴", "财政")) return "政府补贴";
            return "主营业务收入";
        }

        if (ContainsAny(text, "工资", "薪资", "代发", "社保", "公积金", "薪酬")) return "工资社保";
        if (ContainsAny(text, "税")) return "税费";
        if (ContainsAny(text, "房租", "租金", "物业")) return "房租物业";
        // 云服务先于「年费」判定：如「云服务器年费」应归云服务而非银行手续费
        if (ContainsAny(text, "云服务", "云服务器", "服务器", "阿里云", "腾讯云", "华为云", "域名", "软件", "订阅", "saas", "api"))
            return "云服务与软件";
        if (ContainsAny(text, "手续费", "工本费", "短信费", "账户管理费", "汇划费", "年费", "结算费"))
            return "银行手续费";
        if (ContainsAny(text, "差旅", "机票", "航空", "酒店", "住宿", "火车", "高铁", "铁路", "滴滴", "打车"))
            return "差旅费";
        if (ContainsAny(text, "市场推广", "推广", "广告", "投放", "营销")) return "市场推广";
        if (ContainsAny(text, "外包")) return "外包服务";
        if (ContainsAny(text, "咨询", "顾问", "律师", "代账", "代理记账")) return "咨询服务";
        if (ContainsAny(text, "办公", "文具", "打印", "耗材", "快递", "邮费")) return "办公费";
        if (ContainsAny(text, "招待", "餐饮", "聚餐")) return "业务招待";
        return "其他支出";
    }

    /// <summary>该分类默认是否需票（利息、手续费、税费、工资社保不需要）。</summary>
    public static bool SuggestRequiresInvoice(string category)
        => CompanyAccountingCategories.SuggestRequiresInvoice(category);

    /// <summary>去重键的公共部分（不含同批次内重复笔序号）。</summary>
    public static string ImportKey(Guid accountId, DateTime date, string type, decimal amount, string? counterparty, string? note)
        => string.Join('\u001F',
            accountId.ToString("N"),
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            type,
            amount.ToString("0.00", CultureInfo.InvariantCulture),
            counterparty ?? "",
            note ?? "");

    /// <summary>
    /// 导入指纹：同一账户下「日期 + 收支 + 金额 + 对方 + 备注 + 同键出现序号」的 SHA-256（小写十六进制）。
    /// 同文件内完全相同的两笔（occurrenceIndex 依次为 1、2）互不冲突；重复导入同一文件仍能逐笔判重。
    /// </summary>
    public static string ComputeImportHash(Guid accountId, DateTime date, string type, decimal amount,
        string? counterparty, string? note, int occurrenceIndex = 1)
    {
        var payload = ImportKey(accountId, date, type, amount, counterparty, note)
                      + '\u001F' + occurrenceIndex.ToString(CultureInfo.InvariantCulture);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    // ---------------- 编码与分隔符 ----------------

    private static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // 国内网银 / 支付宝导出常见 GBK / GB18030
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding("GB18030").GetString(bytes);
            }
            catch
            {
                return Encoding.UTF8.GetString(bytes);
            }
        }
    }

    private static char DetectDelimiter(string text)
    {
        var limit = Math.Min(text.Length, DelimiterScanChars);
        int comma = 0, tab = 0, semi = 0;
        var inQuotes = false;
        for (var i = 0; i < limit; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (inQuotes) continue;
            if (c == ',') comma++;
            else if (c == '\t') tab++;
            else if (c == ';') semi++;
        }
        if (comma >= tab && comma >= semi && comma > 0) return ',';
        if (tab >= semi && tab > 0) return '\t';
        if (semi > 0) return ';';
        return ',';
    }

    private static List<CsvRecord> ParseCsvRecords(string text, char delimiter)
    {
        var records = new List<CsvRecord>();
        var fields = new List<string>();
        var sb = new StringBuilder();
        var line = 1;
        var recordLine = 1;
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    sb.Append('\n');
                    line++;
                }
                else
                {
                    sb.Append(c);
                }
                continue;
            }

            if (c == '"' && sb.Length == 0)
            {
                inQuotes = true;
                continue;
            }
            if (c == delimiter)
            {
                fields.Add(sb.ToString());
                sb.Clear();
                continue;
            }
            if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                fields.Add(sb.ToString());
                sb.Clear();
                if (fields.Count > 1 || fields.Any(f => f.Trim().Length > 0))
                    records.Add(new CsvRecord(recordLine, fields));
                fields = new List<string>();
                line++;
                recordLine = line;
                continue;
            }
            sb.Append(c);
        }

        if (sb.Length > 0 || fields.Count > 0)
        {
            fields.Add(sb.ToString());
            if (fields.Count > 1 || fields.Any(f => f.Trim().Length > 0))
                records.Add(new CsvRecord(recordLine, fields));
        }
        return records;
    }

    // ---------------- 表头识别 ----------------

    private static bool TryMapHeader(List<string> fields, out ColumnMap? map)
    {
        map = null;
        if (fields.Count < 2) return false;
        var names = fields.Select(NormalizeHeader).ToList();

        var dateCol = FindFirst(names, DateKeywords);
        if (dateCol < 0)
            dateCol = names.FindIndex(n => n.Length > 0 && (n.Contains("时间") || n.Contains("日期")));
        if (dateCol < 0) return false;

        var directionCol = names.FindIndex(n =>
            n.Length > 0 && (n.Contains("收/支") || n.Contains("收支") || n.Contains("借贷") ||
                             n.Contains("交易方向") || n.Contains("资金方向") || n.Contains("收付标志") ||
                             n == "方向" ||
                             (n.Contains('/') && (n.Contains('收') || n.Contains('支') || n.Contains('借') || n.Contains('贷')))));

        var incomeCol = FindFirst(names, IncomeColumnKeywords,
            i => i != dateCol && i != directionCol && !names[i].Contains("余额"));
        var expenseCol = FindFirst(names, ExpenseColumnKeywords,
            i => i != dateCol && i != directionCol && i != incomeCol && !names[i].Contains("余额"));
        var singleCol = FindFirst(names, SingleAmountKeywords,
            i => i != dateCol && i != directionCol && i != incomeCol && i != expenseCol &&
                 !names[i].Contains("余额") && !names[i].Contains("手续费") && !names[i].Contains("服务费"));

        var hasPaired = incomeCol >= 0 || expenseCol >= 0;
        var usePaired = hasPaired;
        if (singleCol >= 0 && (directionCol >= 0 || !hasPaired)) usePaired = false;
        if (!usePaired && singleCol < 0) return false;
        if (usePaired && incomeCol < 0 && expenseCol < 0) return false;

        var statusCol = names.FindIndex(n => n.Length > 0 && n.Contains("状态"));
        var categoryCol = FindFirst(names, CategoryKeywords,
            i => i != dateCol && i != directionCol && i != singleCol && i != incomeCol && i != expenseCol && i != statusCol);
        var counterpartyCol = FindFirst(names, CounterpartyKeywords,
            i => i != dateCol && i != directionCol && i != singleCol && i != incomeCol && i != expenseCol &&
                 i != statusCol && i != categoryCol);
        var noteCol = FindFirst(names, NoteKeywords,
            i => i != dateCol && i != directionCol && i != singleCol && i != incomeCol && i != expenseCol &&
                 i != statusCol && i != counterpartyCol && i != categoryCol);
        var remarkCol = FindFirst(names, RemarkKeywords,
            i => i != dateCol && i != directionCol && i != singleCol && i != incomeCol && i != expenseCol &&
                 i != statusCol && i != counterpartyCol && i != noteCol && i != categoryCol);

        map = new ColumnMap(
            DateColumn: dateCol,
            AmountColumn: usePaired ? -1 : singleCol,
            IncomeColumn: usePaired ? incomeCol : -1,
            ExpenseColumn: usePaired ? expenseCol : -1,
            DirectionColumn: directionCol,
            CounterpartyColumn: counterpartyCol,
            NoteColumn: noteCol,
            RemarkColumn: remarkCol,
            CategoryColumn: categoryCol,
            StatusColumn: statusCol);
        return true;
    }

    private static string NormalizeHeader(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Trim())
        {
            if (ch == '\uFEFF' || ch == '\u3000' || char.IsWhiteSpace(ch)) continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static int FindFirst(List<string> names, string[] keywords, Func<int, bool>? allow = null)
    {
        foreach (var kw in keywords)
        {
            for (var i = 0; i < names.Count; i++)
            {
                if (allow != null && !allow(i)) continue;
                if (names[i].Contains(kw, StringComparison.OrdinalIgnoreCase)) return i;
            }
        }
        return -1;
    }

    private static string? CombineNote(string? note, string? remark)
    {
        var primary = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        var extra = string.IsNullOrWhiteSpace(remark) ? null : remark.Trim();
        if (primary is null) return extra;
        if (extra is null || string.Equals(primary, extra, StringComparison.Ordinal)) return primary;
        return $"{primary}；{extra}";
    }

    // ---------------- 逐行解析 ----------------

    private static RowOutcome ParseRow(CsvRecord rec, ColumnMap map, out BankStatementRow? row, out string? error)
    {
        row = null;
        error = null;
        var fields = rec.Fields;

        string? Cell(int index) => index >= 0 && index < fields.Count ? fields[index].Trim() : null;

        var dateRaw = Cell(map.DateColumn) ?? "";
        var statusRaw = Cell(map.StatusColumn);

        if (!TryParseDate(dateRaw, out var date))
        {
            // 重复表头 / 页脚 / 说明行
            if (dateRaw.Contains("日期") || dateRaw.Contains("时间")) return RowOutcome.Skip;
            if (fields.Count(f => !string.IsNullOrWhiteSpace(f)) <= 2 || LooksLikeSummaryRow(fields))
                return RowOutcome.Skip;
            error = dateRaw.Length == 0 ? "日期为空" : $"日期无法识别：{dateRaw}";
            return RowOutcome.Error;
        }

        if (date.Year < 2000 || date.Year > 2100)
        {
            error = "日期超出合理范围";
            return RowOutcome.Error;
        }

        if (statusRaw != null && ContainsAny(statusRaw, StatusSkipKeywords))
            return RowOutcome.Skip;

        string? direction = null;
        if (map.DirectionColumn >= 0)
        {
            var directionRaw = Cell(map.DirectionColumn);
            if (directionRaw != null &&
                (directionRaw.Contains("不计") || directionRaw.Contains("其他") || directionRaw.Contains('/')))
                return RowOutcome.Skip;
            if (!string.IsNullOrWhiteSpace(directionRaw))
            {
                direction = ClassifyDirection(directionRaw);
                if (direction == null)
                {
                    error = $"收支方向无法识别：{directionRaw}";
                    return RowOutcome.Error;
                }
            }
        }

        string type;
        decimal amount;
        if (map.AmountColumn < 0)
        {
            var incomeRaw = Cell(map.IncomeColumn);
            var expenseRaw = Cell(map.ExpenseColumn);
            var income = 0m;
            var expense = 0m;
            if (!string.IsNullOrWhiteSpace(incomeRaw) && !IsPlaceholderAmount(incomeRaw) && !TryParseAmount(incomeRaw, out income))
            {
                error = $"收入金额无法识别：{incomeRaw}";
                return RowOutcome.Error;
            }
            if (!string.IsNullOrWhiteSpace(expenseRaw) && !IsPlaceholderAmount(expenseRaw) && !TryParseAmount(expenseRaw, out expense))
            {
                error = $"支出金额无法识别：{expenseRaw}";
                return RowOutcome.Error;
            }
            income = RoundMoney(Math.Abs(income));
            expense = RoundMoney(Math.Abs(expense));
            if (income > 0 && expense > 0)
            {
                error = "收入与支出同时有金额，无法判断方向";
                return RowOutcome.Error;
            }
            if (income <= 0 && expense <= 0)
            {
                error = "金额为空或为 0";
                return RowOutcome.Error;
            }
            type = income > 0 ? CompanyTransactionTypes.Income : CompanyTransactionTypes.Expense;
            amount = income > 0 ? income : expense;
        }
        else
        {
            var amountRaw = Cell(map.AmountColumn);
            if (string.IsNullOrWhiteSpace(amountRaw))
            {
                error = "金额为空";
                return RowOutcome.Error;
            }
            if (IsPlaceholderAmount(amountRaw))
            {
                error = "金额为空或为 0";
                return RowOutcome.Error;
            }
            if (!TryParseAmount(amountRaw, out var signed))
            {
                error = $"金额无法识别：{amountRaw}";
                return RowOutcome.Error;
            }
            if (signed == 0m)
            {
                error = "金额不能为 0";
                return RowOutcome.Error;
            }
            if (map.DirectionColumn >= 0)
            {
                if (direction == null)
                {
                    error = "无法判断收入还是支出（方向列为空）";
                    return RowOutcome.Error;
                }
                type = direction;
                amount = Math.Abs(signed);
            }
            else
            {
                type = signed < 0 ? CompanyTransactionTypes.Expense : CompanyTransactionTypes.Income;
                amount = Math.Abs(signed);
            }
        }

        amount = RoundMoney(amount);
        if (amount == 0m)
        {
            error = "金额不能为 0";
            return RowOutcome.Error;
        }

        if (amount > 1_000_000_000_000m)
        {
            error = "金额超出合理范围";
            return RowOutcome.Error;
        }

        var counterparty = Cell(map.CounterpartyColumn);
        if (string.IsNullOrWhiteSpace(counterparty)) counterparty = null;
        else if (counterparty.Length > MaxCounterpartyLength) counterparty = counterparty[..MaxCounterpartyLength];

        var note = CombineNote(Cell(map.NoteColumn), Cell(map.RemarkColumn));
        if (string.IsNullOrWhiteSpace(note)) note = null;
        else if (note.Length > MaxNoteLength) note = note[..MaxNoteLength];

        var category = Cell(map.CategoryColumn);
        if (string.IsNullOrWhiteSpace(category)) category = null;
        else if (category.Length > MaxCategoryLength) category = category[..MaxCategoryLength];

        row = new BankStatementRow(rec.LineNumber, date, type, amount, counterparty, note, category);
        return RowOutcome.Row;
    }

    private static bool LooksLikeSummaryRow(List<string> fields)
        => fields.Any(f =>
        {
            var t = f.Trim();
            return t.StartsWith("合计", StringComparison.Ordinal)
                   || t.StartsWith("总计", StringComparison.Ordinal)
                   || t.StartsWith("小计", StringComparison.Ordinal)
                   || t.Equals("total", StringComparison.OrdinalIgnoreCase);
        });

    private static string? ClassifyDirection(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0) return null;
        if (s is "+" or "＋") return CompanyTransactionTypes.Income;
        if (s is "-" or "－") return CompanyTransactionTypes.Expense;
        if (s.Contains("收入") || s == "收" || s.Contains("贷") || s.Contains("转入") ||
            s.Contains("存入") || s.Contains("进账") ||
            s.Equals("in", StringComparison.OrdinalIgnoreCase) || s.Contains("credit", StringComparison.OrdinalIgnoreCase))
            return CompanyTransactionTypes.Income;
        if (s.Contains("支出") || s == "支" || s.Contains("借") || s.Contains("转出") ||
            s.Contains("支取") || s.Contains("出账") ||
            s.Equals("out", StringComparison.OrdinalIgnoreCase) || s.Contains("debit", StringComparison.OrdinalIgnoreCase))
            return CompanyTransactionTypes.Expense;
        return null;
    }

    private static bool TryParseDate(string raw, out DateTime date)
    {
        date = default;
        var s = (raw ?? "").Trim().Trim('\uFEFF');
        if (s.Length == 0) return false;

        var cut = s.IndexOfAny([' ', '\t', 'T']);
        var token = cut > 0 ? s[..cut] : s;

        if (token.Length >= 8 && token[..8].All(char.IsDigit))
        {
            var rest = token.Length > 8 ? token[8..] : "";
            if (rest.Length == 0 || rest.All(char.IsDigit))
            {
                if (DateTime.TryParseExact(token[..8], "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out date))
                    return true;
            }
        }

        var normalized = token
            .Replace('年', '-').Replace('月', '-').Replace('日', '-')
            .Replace('/', '-').Replace('.', '-')
            .Trim('-');
        var parts = normalized.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3
            && int.TryParse(parts[0], out var y)
            && int.TryParse(parts[1], out var m)
            && int.TryParse(parts[2], out var d)
            && y >= 2000 && y <= 2100
            && m >= 1 && m <= 12
            && d >= 1 && d <= DateTime.DaysInMonth(y, m))
        {
            date = new DateTime(y, m, d);
            return true;
        }
        return false;
    }

    private static bool IsPlaceholderAmount(string raw)
        => raw.Trim() is "-" or "—" or "–" or "－" or "/" or "／" or "N/A" or "n/a" or "无";

    private static bool TryParseAmount(string raw, out decimal amount)
    {
        amount = 0m;
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return false;

        var negative = false;
        if (s.Length >= 2 && s[0] == '(' && s[^1] == ')')
        {
            negative = true;
            s = s[1..^1].Trim();
        }

        s = s.Replace("¥", "").Replace("￥", "").Replace("$", "")
            .Replace("CNY", "", StringComparison.OrdinalIgnoreCase)
            .Replace("RMB", "", StringComparison.OrdinalIgnoreCase)
            .Replace("元", "")
            .Replace(",", "").Replace("，", "")
            .Replace(" ", "").Replace("\u00A0", "")
            .Replace("＋", "+").Replace("－", "-");
        if (s.Length == 0) return false;
        if (s[0] == '+') s = s[1..];
        else if (s[0] == '-')
        {
            negative = !negative;
            s = s[1..];
        }
        if (s.Length == 0 ||
            !decimal.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            return false;
        amount = negative ? -value : value;
        return true;
    }

    private static bool ContainsAny(string text, params string[] keywords)
    {
        foreach (var kw in keywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static decimal RoundMoney(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
