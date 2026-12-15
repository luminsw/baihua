using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Baihua.Contracts.CompanyAccounting;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

internal enum InvoiceFileKind
{
    Image,
    Pdf,
    Ofd,
    Xml
}

internal sealed record InvoiceFileInfo(InvoiceFileKind Kind, string ContentType, string Extension);

/// <summary>
/// 电子发票文件类型识别与文件名清洗（附件存储与 OCR 共用）。
/// 类型以文件头/ZIP 内容为准，不信任扩展名；文件名只保留基名并过滤非法字符。
/// </summary>
internal static class CompanyInvoiceFileTypes
{
    public const int MaxAttachmentBytes = 20 * 1024 * 1024;

    public static InvoiceFileInfo? TryDetect(byte[] bytes, string? fileName)
    {
        if (bytes.Length == 0) return null;

        if (IsPdf(bytes))
            return new InvoiceFileInfo(InvoiceFileKind.Pdf, "application/pdf", ".pdf");

        var image = DetectImage(bytes);
        if (image != null) return image;

        if (IsZip(bytes))
        {
            var isOfd = string.Equals(Path.GetExtension(SafeBaseName(fileName)), ".ofd", StringComparison.OrdinalIgnoreCase);
            if (!isOfd)
            {
                try
                {
                    using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
                    isOfd = archive.Entries.Any(e =>
                        string.Equals(Path.GetFileName(e.FullName), "OFD.xml", StringComparison.OrdinalIgnoreCase));
                }
                catch
                {
                    // 损坏的 ZIP 不当作 OFD
                }
            }
            if (isOfd)
                return new InvoiceFileInfo(InvoiceFileKind.Ofd, "application/ofd", ".ofd");
        }

        if (LooksLikeXml(bytes, fileName))
            return new InvoiceFileInfo(InvoiceFileKind.Xml, "application/xml", ".xml");

        return null;
    }

    public static InvoiceFileInfo DetectAttachment(byte[] bytes, string? fileName)
        => TryDetect(bytes, fileName)
           ?? throw new ArgumentException("仅支持发票原件格式：JPG / PNG / WebP / GIF 图片、PDF、OFD、XML 电子发票");

    public static string ComputeSha256Hex(byte[] bytes)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

    public static string SanitizeFileName(string? raw, string fallbackExtension)
    {
        var name = raw ?? "";
        var slash = name.LastIndexOfAny(['/', '\\']);
        if (slash >= 0) name = name[(slash + 1)..];
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            if (char.IsControl(ch) || invalid.Contains(ch)) continue;
            builder.Append(ch);
        }
        var cleaned = builder.ToString().Trim().TrimEnd('.');
        if (cleaned.Length == 0)
            cleaned = "发票原件" + fallbackExtension;
        if (cleaned.Length > 200)
        {
            var ext = Path.GetExtension(cleaned);
            if (ext.Length > 20) ext = fallbackExtension;
            cleaned = cleaned[..(200 - ext.Length)] + ext;
        }
        return cleaned;
    }

    private static string SafeBaseName(string? raw)
    {
        var name = raw ?? "";
        var slash = name.LastIndexOfAny(['/', '\\']);
        return slash >= 0 ? name[(slash + 1)..] : name;
    }

    private static InvoiceFileInfo? DetectImage(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
            return new InvoiceFileInfo(InvoiceFileKind.Image, "image/jpeg", ".jpg");
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47
            && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A)
            return new InvoiceFileInfo(InvoiceFileKind.Image, "image/png", ".png");
        if (b.Length >= 12 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F'
            && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P')
            return new InvoiceFileInfo(InvoiceFileKind.Image, "image/webp", ".webp");
        if (b.Length >= 6 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'8')
            return new InvoiceFileInfo(InvoiceFileKind.Image, "image/gif", ".gif");
        return null;
    }

    private static bool IsPdf(byte[] b)
        => b.Length >= 5 && b[0] == (byte)'%' && b[1] == (byte)'P' && b[2] == (byte)'D' && b[3] == (byte)'F' && b[4] == (byte)'-';

    private static bool IsZip(byte[] b)
        => b.Length >= 4 && b[0] == 0x50 && b[1] == 0x4B && (b[2] == 0x03 || b[2] == 0x05) && (b[3] == 0x04 || b[3] == 0x06);

    private static bool LooksLikeXml(byte[] bytes, string? fileName)
    {
        var ext = Path.GetExtension(SafeBaseName(fileName));
        var isXmlExt = string.Equals(ext, ".xml", StringComparison.OrdinalIgnoreCase);
        var start = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) start = 3;
        while (start < bytes.Length && (bytes[start] == (byte)' ' || bytes[start] == (byte)'\t'
                                        || bytes[start] == (byte)'\r' || bytes[start] == (byte)'\n'))
            start++;
        if (start >= bytes.Length || bytes[start] != (byte)'<') return false;
        if (!isXmlExt)
        {
            var headLen = Math.Min(bytes.Length - start, 16);
            var head = Encoding.ASCII.GetString(bytes, start, headLen);
            if (!head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)
                && !head.StartsWith("<e", StringComparison.OrdinalIgnoreCase)
                && !head.StartsWith("<E", StringComparison.OrdinalIgnoreCase)
                && !head.StartsWith("<发票", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}

/// <summary>
/// XML / OFD 电子发票结构化解析（不依赖视觉模型）：
/// 把 XML 展平成「路径 + 字段名 → 文本」，按常见数电票 / 增值税电子发票标签别名取值。
/// </summary>
internal static class CompanyInvoiceDocumentParser
{
    public static CompanyInvoiceOcrResultDto ParseXml(byte[] bytes, string direction)
    {
        var doc = LoadXml(bytes, "XML 电子发票");
        return FromXDocument(doc, direction, TruncateXml(doc));
    }

    public static CompanyInvoiceOcrResultDto ParseOfd(byte[] bytes, string direction)
    {
        const int maxEntryBytes = 24 * 1024 * 1024;
        const int maxTotalBytes = 24 * 1024 * 1024;
        CompanyInvoiceOcrResultDto? best = null;
        var bestScore = -1;
        var bestRaw = "";
        var totalBytes = 0;

        try
        {
            using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            var entries = archive.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name)
                            && !e.FullName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)
                            && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => ScoreOfdEntry(e.FullName))
                .ToList();

            foreach (var entry in entries)
            {
                var remaining = maxTotalBytes - totalBytes;
                if (remaining <= 0) break;
                var entryLimit = Math.Min(maxEntryBytes, remaining);
                byte[] entryBytes;
                var exceeded = false;
                try
                {
                    using var stream = entry.Open();
                    using var ms = new MemoryStream();
                    var buffer = new byte[81920];
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (ms.Length + read > entryLimit)
                        {
                            exceeded = true;
                            break;
                        }
                        ms.Write(buffer, 0, read);
                    }
                    if (exceeded) break;
                    entryBytes = ms.ToArray();
                }
                catch
                {
                    continue;
                }
                totalBytes += entryBytes.Length;

                XDocument doc;
                try
                {
                    doc = LoadXml(entryBytes, "OFD 内 XML");
                }
                catch (Exception)
                {
                    continue;
                }
                var candidate = FromXDocument(doc, direction, $"{entry.FullName}\n{TruncateXml(doc)}");
                var score = Score(candidate);
                if (score > bestScore)
                {
                    best = candidate;
                    bestScore = score;
                    bestRaw = candidate.RawText ?? "";
                }
            }
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException($"OFD 文件不是有效的压缩包：{ex.Message}", ex);
        }

        if (best == null || bestScore <= 0)
        {
            throw new InvalidOperationException("未能从 OFD 文件中解析出发票字段，请手工填写或改用 XML 原件");
        }
        best.RawText = bestRaw.Length > 2000 ? bestRaw[..2000] : bestRaw;
        return best;
    }

    private static int ScoreOfdEntry(string name)
    {
        var n = name.ToLowerInvariant();
        var score = 0;
        if (n.Contains("invoice")) score += 50;
        if (n.Contains("attach")) score += 30;
        if (n.Contains("content")) score += 10;
        if (n.Contains("document")) score += 5;
        if (n.EndsWith("ofd.xml")) score -= 20;
        return score;
    }

    private static int Score(CompanyInvoiceOcrResultDto dto)
    {
        var score = 0;
        if (!string.IsNullOrWhiteSpace(dto.Number)) score += 100;
        if (!string.IsNullOrWhiteSpace(dto.SellerName)) score += 30;
        if (!string.IsNullOrWhiteSpace(dto.BuyerName)) score += 30;
        if (dto.AmountExclTax.HasValue) score += 20;
        if (dto.TaxAmount.HasValue) score += 20;
        if (dto.TotalAmount.HasValue) score += 20;
        if (dto.IssueDate.HasValue) score += 10;
        if (!string.IsNullOrWhiteSpace(dto.ItemName)) score += 10;
        return score;
    }

    private static XDocument LoadXml(byte[] bytes, string what)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                MaxCharactersInDocument = Math.Max(8 * 1024 * 1024, bytes.Length * 2L),
                MaxCharactersFromEntities = 1024
            };
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, settings);
            return XDocument.Load(reader, LoadOptions.None);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or DecoderFallbackException)
        {
            throw new ArgumentException($"无法解析{what}：{ex.Message}", ex);
        }
    }

    private static string TruncateXml(XDocument doc)
    {
        var text = doc.ToString(SaveOptions.DisableFormatting);
        return text.Length > 2000 ? text[..2000] : text;
    }

    private static CompanyInvoiceOcrResultDto FromXDocument(XDocument doc, string direction, string rawText)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = new List<string>();
        if (doc.Root != null) Walk(doc.Root, path, fields);

        string? Get(params string[] aliases)
        {
            foreach (var alias in aliases)
            {
                if (fields.TryGetValue(NormalizePathKey(alias), out var value) && !string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }
            return null;
        }

        var sellerName = NullIfEmpty(Truncate(Get(
            "sellername", "sellerinformation.sellername", "sellerinformation.name", "seller.name",
            "xsf.mc", "xsfmc", "销售方名称", "销售方.名称"), 100));
        var sellerTaxNo = NullIfEmpty(Truncate(Get(
            "sellertaxno", "selleridnum", "sellertaxid", "sellertaxnumber",
            "sellerinformation.sellertaxno", "sellerinformation.selleridnum",
            "sellerinformation.sellertaxid", "sellerinformation.taxno", "seller.taxno",
            "xsfsbh", "xsfnsrsbh", "销售方纳税人识别号", "销售方税号"), 40));
        var buyerName = NullIfEmpty(Truncate(Get(
            "buyername", "buyerinformation.buyername", "buyerinformation.name", "buyer.name",
            "gmf.mc", "gmfmc", "购买方名称", "购买方.名称"), 100));
        var buyerTaxNo = NullIfEmpty(Truncate(Get(
            "buyertaxno", "buyeridnum", "buyertaxid", "buyertaxnumber",
            "buyerinformation.buyertaxno", "buyerinformation.buyeridnum",
            "buyerinformation.buyertaxid", "buyerinformation.taxno", "buyer.taxno",
            "gmfsbh", "gmfnsrsbh", "购买方纳税人识别号", "购买方税号"), 40));

        var isInput = direction == CompanyInvoiceDirections.Input;
        var counterpartyName = (isInput ? sellerName : buyerName) ?? "";
        var counterpartyTaxNo = isInput ? sellerTaxNo : buyerTaxNo;

        var kindSource = Get("invoicetype", "invoicekind", "einvoicetype", "invoicecategory", "type",
            "发票类型", "票种", "发票种类");
        var (kind, kindRecognized) = DetectKind(kindSource, rawText);

        var number = Truncate(Get(
            "invoicenumber", "einvoicenumber", "invoiceno", "invoicebillno", "billnumber",
            "fphm", "发票号码", "号码"), 40) ?? "";
        var invoiceCode = NullIfEmpty(Truncate(Get(
            "invoicecode", "invoicecodeno", "billcode", "fpdm", "发票代码"), 40));
        var issueDateRaw = Get(
            "issuetime", "issuedate", "billingdate", "billingtime", "invoicedate", "invoicedatetime",
            "kprq", "开票日期", "开具日期");
        var issueDate = ParseXmlDate(issueDateRaw);
        var itemName = NullIfEmpty(Truncate(Get(
            "itemname", "goodsname", "commodityname", "issuitemname", "item.name", "iteminformation.itemname",
            "xmmc", "项目名称", "货物或应税劳务服务名称", "货物或应税劳务、服务名称", "商品名称"), 100));
        var amountExcl = CompanyInvoiceOcrService.ParseAmount(Get(
            "totalamwithouttax", "totalamountwithouttax", "amountexcltax", "amountwithouttax",
            "taxexclusiveamount", "hjje", "amountexcl", "不含税金额", "合计金额", "金额合计"));
        var taxRate = CompanyInvoiceOcrService.ParseTaxRate(Get(
            "taxrate", "sl", "税率", "税率或征收率", "征收率"));
        var taxAmount = CompanyInvoiceOcrService.ParseAmount(Get(
            "totaltaxam", "totalamounttax", "taxamount", "tax", "hjse", "合计税额", "税额合计", "税额"));
        var totalAmount = CompanyInvoiceOcrService.ParseAmount(Get(
            "totaltaxincludedamount", "totalamwithtax", "totalamountwithtax",
            "amountwithtax", "jshj", "taxinclusiveamount", "价税合计", "含税金额", "小写金额"));

        return new CompanyInvoiceOcrResultDto
        {
            Direction = direction,
            Kind = kind,
            KindRecognized = kindRecognized,
            Number = number,
            InvoiceCode = invoiceCode,
            IssueDate = issueDate,
            CounterpartyName = counterpartyName,
            CounterpartyTaxNo = counterpartyTaxNo,
            SellerName = sellerName,
            SellerTaxNo = sellerTaxNo,
            BuyerName = buyerName,
            BuyerTaxNo = buyerTaxNo,
            ItemName = itemName,
            AmountExclTax = amountExcl,
            TaxRate = taxRate,
            TaxAmount = taxAmount,
            TotalAmount = totalAmount,
            RawText = rawText.Length > 2000 ? rawText[..2000] : rawText
        };
    }

    private static (string Kind, bool Recognized) DetectKind(string? rawKind, string rawText)
    {
        static (string, bool) FromText(string? text)
        {
            var t = (text ?? "").Trim().ToLowerInvariant();
            if (t.Length == 0) return (CompanyInvoiceKinds.General, false);
            if (t.Contains("专用") || t.Contains("专票") || t.Contains("special"))
                return (CompanyInvoiceKinds.Special, true);
            if (t.Contains("普通") || t.Contains("普票") || t.Contains("general"))
                return (CompanyInvoiceKinds.General, true);
            if (t.Contains("其他") || t.Contains("other"))
                return (CompanyInvoiceKinds.Other, true);
            return (CompanyInvoiceKinds.General, false);
        }

        var direct = FromText(rawKind);
        if (direct.Item2) return direct;

        // 常见数字代码：01/08 专票，04/10 普票（仅在没有明确文字时兜底）
        var code = (rawKind ?? "").Trim();
        if (code is "01" or "08" || rawKind?.Trim() == "1") return (CompanyInvoiceKinds.Special, true);
        if (code is "04" or "10" || rawKind?.Trim() == "2") return (CompanyInvoiceKinds.General, true);
        if (code == "3") return (CompanyInvoiceKinds.Other, true);

        foreach (var phrase in new[] { "数电专票", "电子专用发票", "增值税专用发票" })
            if (rawText.Contains(phrase, StringComparison.Ordinal)) return (CompanyInvoiceKinds.Special, true);
        foreach (var phrase in new[] { "数电普票", "电子普通发票", "增值税普通发票" })
            if (rawText.Contains(phrase, StringComparison.Ordinal)) return (CompanyInvoiceKinds.General, true);

        return (CompanyInvoiceKinds.General, false);
    }

    private static DateTime? ParseXmlDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        if (text.Length >= 14 && text[..14].All(char.IsDigit))
            text = text[..14];
        if (text.Length == 14 && text.All(char.IsDigit))
            return CompanyInvoiceOcrService.ParseDate(text[..8]);
        return CompanyInvoiceOcrService.ParseDate(text);
    }

    private static void Walk(XElement element, List<string> path, Dictionary<string, string> fields)
    {
        var segment = NormalizeSegment(element.Name.LocalName);
        if (segment.Length == 0) segment = "node";
        path.Add(segment);

        var children = element.Elements().ToList();
        if (children.Count == 0)
        {
            var value = element.Value.Trim();
            if (value.Length > 0)
            {
                var local = segment;
                // 只保留末尾 1..5 段的路径键，兼容命名空间/根节点层级差异
                for (var take = 1; take <= Math.Min(5, path.Count); take++)
                {
                    var key = string.Join('.', path.Skip(path.Count - take));
                    fields.TryAdd(key, value);
                }
                if (local == "name")
                {
                    if (PathHas(path, "seller", "销售方")) fields.TryAdd("sellername", value);
                    if (PathHas(path, "buyer", "购买方")) fields.TryAdd("buyername", value);
                }
                if (local is "taxno" or "taxid" or "taxnumber" or "nsrsbh" or "sh" or "sbh")
                {
                    if (PathHas(path, "seller", "销售方")) fields.TryAdd("sellertaxno", value);
                    if (PathHas(path, "buyer", "购买方")) fields.TryAdd("buyertaxno", value);
                }
                if (PathHas(path, "seller", "销售方"))
                {
                    if (local is "name" or "mc") fields.TryAdd("sellername", value);
                    if (local is "taxno" or "taxid" or "taxnumber" or "nsrsbh" or "sbh")
                        fields.TryAdd("sellertaxno", value);
                }
            }
        }
        else
        {
            foreach (var child in children) Walk(child, path, fields);
        }
        path.RemoveAt(path.Count - 1);
    }

    private static bool PathHas(List<string> path, params string[] tokens)
    {
        foreach (var p in path)
            foreach (var token in tokens)
                if (p.Contains(token, StringComparison.Ordinal)) return true;
        return false;
    }

    private static string NormalizeSegment(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var builder = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch > 127) builder.Append(char.ToLowerInvariant(ch));
        }
        return builder.ToString();
    }

    private static string NormalizePathKey(string raw)
        => string.Join('.', raw.Split('.').Select(NormalizeSegment));

    private static string? Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return null;
        return text.Length <= max ? text : text[..max];
    }

    private static string? NullIfEmpty(string? text)
        => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
