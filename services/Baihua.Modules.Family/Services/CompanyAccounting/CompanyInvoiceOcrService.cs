using System.Globalization;
using System.Text.Json;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Core.Services;
using Microsoft.Extensions.Options;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>
/// 发票识别（I12 / I13）：图片交给已配置的视觉模型端点抽取字段；XML / OFD 电子发票直接解析结构化字段。
/// 仅返回结果用于表单预填，不读写数据库、不自动保存；PDF 不自动识别（仅作为发票原件保存）。
/// 模型输出按严格 JSON 解析，字段缺失时返回 null/空值由用户补齐。
/// </summary>
public sealed class CompanyInvoiceOcrService
{
    public const int MaxImageBytes = 8 * 1024 * 1024;
    public const int MaxStructuredBytes = 20 * 1024 * 1024;

    private readonly ComfyStudioVisionClient _vision;
    private readonly ILogger<CompanyInvoiceOcrService> _logger;
    private readonly ComfyStudioOptions _options;

    public CompanyInvoiceOcrService(
        ComfyStudioVisionClient vision,
        ILogger<CompanyInvoiceOcrService> logger,
        IOptions<ComfyStudioOptions> options)
    {
        _vision = vision;
        _logger = logger;
        _options = options.Value;
    }

    public async Task<CompanyInvoiceOcrResultDto> RecognizeAsync(
        CompanyInvoiceOcrRequest req, CancellationToken ct = default)
    {
        var direction = NormalizeDirection(req.Direction);
        var bytes = DecodeContent(req.ContentBase64);
        var fileInfo = CompanyInvoiceFileTypes.TryDetect(bytes, req.FileName);

        if (fileInfo?.Kind == InvoiceFileKind.Image && bytes.Length > MaxImageBytes)
            throw new ArgumentException("图片过大（最多 8 MB）");
        if (fileInfo?.Kind == InvoiceFileKind.Pdf)
            throw new ArgumentException(
                "PDF 不支持自动识别，可保存为发票原件后手工填写；仅支持 JPG / PNG / WebP / GIF 图片与 XML / OFD 电子发票（不支持 PDF 识别）");
        if (fileInfo?.Kind == InvoiceFileKind.Xml)
        {
            var structured = CompanyInvoiceDocumentParser.ParseXml(bytes, direction);
            _logger.LogInformation("电子发票 XML 解析完成（方向 {Direction}，号码 {Number}）", direction, structured.Number);
            return structured;
        }
        if (fileInfo?.Kind == InvoiceFileKind.Ofd)
        {
            var structured = CompanyInvoiceDocumentParser.ParseOfd(bytes, direction);
            _logger.LogInformation("电子发票 OFD 解析完成（方向 {Direction}，号码 {Number}）", direction, structured.Number);
            return structured;
        }
        if (fileInfo?.Kind != InvoiceFileKind.Image)
            throw new ArgumentException("仅支持 JPG / PNG / WebP / GIF 格式的发票图片、XML / OFD 电子发票（不支持 PDF）");

        VisionDescribeResult described;
        try
        {
            described = await _vision.DescribeDetailedAsync(InvoicePrompt, [bytes], ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "发票 OCR 识别超时（端点 {Targets}）", DescribeTargets());
            throw new InvalidOperationException(
                "发票自动识别超时（本机 AI 没有在预期时间内返回结果，与图片内容无关），可稍后重试或手工填写下方表单后保存。", ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "无法连接发票 OCR 视觉模型服务（端点 {Targets}）", DescribeTargets());
            throw new InvalidOperationException(UnavailableMessage, ex);
        }
        catch (InvalidOperationException ex)
        {
            // 显存不足（图片分辨率过高）是独立的失败类别：OVMS/MLX-VLM 会以 400 返回
            // "Exceeded max size of memory object allocation"，与「AI 没响应」无关。
            // 必须单独归类，否则用户会把「图太大」当成服务故障反复重试（第 12 轮 D2）。
            if (IsImageTooLargeForModel(ex))
            {
                _logger.LogWarning(ex, "发票 OCR 视觉模型显存不足，图片分辨率过高（端点 {Targets}）", DescribeTargets());
                throw new InvalidOperationException(ImageTooLargeForModelMessage, ex);
            }
            _logger.LogWarning(ex, "发票 OCR 视觉模型调用失败（端点 {Targets}）", DescribeTargets());
            throw new InvalidOperationException(UnavailableMessage, ex);
        }

        if (string.IsNullOrWhiteSpace(described.Text))
        {
            _logger.LogWarning(
                "发票 OCR 视觉模型未返回文本（端点 {Endpoint}，模型 {Model}）",
                described.Endpoint.DisplayName, described.Endpoint.Model);
            throw new InvalidOperationException(
                "这张图片看起来不是可识别的发票，或图片不够清晰，请核对文件是否正确；可换一张发票图片重试，或手工填写下方表单后保存。");
        }

        _logger.LogInformation(
            "发票 OCR 识别完成（方向 {Direction}，端点 {Endpoint}，模型 {Model}，文本长度 {Length}）",
            direction, described.Endpoint.DisplayName, described.Endpoint.Model, described.Text.Length);

        var parsed = ParseModelOutput(described.Text, direction);
        if (parsed.KindRecognized && parsed.Kind == CompanyInvoiceKinds.Other)
        {
            _logger.LogInformation("发票 OCR 判断图片不是发票（方向 {Direction}，kind=other）", direction);
            throw new InvalidOperationException(NonInvoiceMessage);
        }
        if (!parsed.KindRecognized && !HasSubstantiveInvoiceFields(parsed))
        {
            _logger.LogInformation("发票 OCR 未识别出票种与任何发票字段（方向 {Direction}）", direction);
            throw new InvalidOperationException(NonInvoiceMessage);
        }
        if (string.IsNullOrWhiteSpace(parsed.SellerName)
            && string.IsNullOrWhiteSpace(parsed.BuyerName)
            && string.IsNullOrWhiteSpace(parsed.CounterpartyName))
        {
            _logger.LogInformation(
                "发票 OCR 未识别出销售方或购买方名称，判定为不可识别（方向 {Direction}，模型给出的号码 {Number}）",
                direction, string.IsNullOrWhiteSpace(parsed.Number) ? "(空)" : parsed.Number);
            throw new InvalidOperationException(NoInvoiceHeadMessage);
        }
        if (NeedsFocusedAmountRead(parsed))
            await TryRefocusAmountsAsync(bytes, parsed, ct);
        return parsed;
    }

    private const string NonInvoiceMessage =
        "这张图片看起来不是可识别的发票，请核对文件是否正确并换一张发票图片，或手工填写下方表单后保存。";

    /// <summary>
    /// 抬头缺失（销售方、购买方、对方名称三者全空）时的文案。
    /// 真实增值税发票（含数电票）一定有销售方名称，三者全空只能是：图片不是发票，或只截到了发票的一部分。
    /// 此时小模型往往仍会「补全」出号码与金额——4bit 量化模型对含「发票」字样的界面截图尤其容易中招，
    /// 会编出发票号、日期与一整套自洽的金额。必须在服务端挡住，不能让臆造数据进入预填表单。
    /// </summary>
    private const string NoInvoiceHeadMessage =
        "没有识别到销售方或购买方名称，这张图片可能不是发票，或只截到了发票的一部分；请换一张完整的发票图片，或手工填写下方表单后保存。";

    private const string UnavailableMessage =
        "发票自动识别服务暂时不可用（本机 AI 没有响应，与图片内容无关），可稍后重试或手工填写下方表单后保存。";

    /// <summary>
    /// 显存不足（图片分辨率过高）专用文案。与 UnavailableMessage 严格区分：
    /// 这条失败是「图太大撑爆显存」，用户该换小图，而不是重试等 AI 恢复。
    /// </summary>
    private const string ImageTooLargeForModelMessage =
        "图片分辨率太高，本机模型显存放不下，无法自动识别；请换一张更小的图片（前端会自动把长边压到 1600），或手工填写下方表单后保存。";

    /// <summary>
    /// 判断错误是否来自视觉模型的显存/图片过大限制。OVMS（Intel GPU 插件）会返回
    /// 400 + "Exceeded max size of memory object allocation"，MLX-VLM 也可能用
    /// "out of memory" 之类的措辞；多端点失败时 DescribeDetailedAsync 会把原始
    /// 消息聚合进外层异常，所以沿 InnerException 链一路找。
    /// </summary>
    internal static bool IsImageTooLargeForModel(Exception ex)
    {
        if (ex is null) return false;
        // 命中的关键字（大小写不敏感）：覆盖 OVMS / CUDA / MLX 常见措辞
        string[] markers =
        [
            "exceeded max size of memory object allocation",
            "max size of memory object allocation",
            "out of memory",
            "显存不足",
            "显存不够"
        ];
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            var msg = cur.Message;
            if (string.IsNullOrEmpty(msg)) continue;
            foreach (var marker in markers)
                if (msg.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return true;
        }
        return false;
    }

    private static bool HasSubstantiveInvoiceFields(CompanyInvoiceOcrResultDto parsed)
        => !string.IsNullOrWhiteSpace(parsed.Number)
            || !string.IsNullOrWhiteSpace(parsed.CounterpartyName)
            || !string.IsNullOrWhiteSpace(parsed.SellerName)
            || !string.IsNullOrWhiteSpace(parsed.BuyerName)
            || parsed.IssueDate.HasValue
            || parsed.TotalAmount.HasValue
            || parsed.AmountExclTax.HasValue
            || parsed.TaxAmount.HasValue;

    private const string FocusedAmountsPrompt = """
        这是一张增值税发票。只回答下面三个数字，逐位抄录，保留小数点后两位，不要四舍五入，
        不要加千分位，不要输出任何其他内容。看不清就留空。
        不含税金额=
        税额=
        价税合计=
        """;

    private static bool NeedsFocusedAmountRead(CompanyInvoiceOcrResultDto parsed)
        => parsed.AmountExclTax.HasValue && parsed.TaxAmount.HasValue && parsed.TotalAmount.HasValue
            && !AmountsAreSelfConsistent(parsed.AmountExclTax, parsed.TaxAmount, parsed.TotalAmount);

    private static bool AmountsAreSelfConsistent(decimal? amountExclTax, decimal? taxAmount, decimal? totalAmount)
        => amountExclTax.HasValue && taxAmount.HasValue && totalAmount.HasValue
            && Math.Abs(totalAmount.Value - amountExclTax.Value - taxAmount.Value) <= 0.02m;

    private async Task TryRefocusAmountsAsync(
        byte[] bytes, CompanyInvoiceOcrResultDto parsed, CancellationToken ct)
    {
        try
        {
            var focused = await _vision.DescribeDetailedAsync(FocusedAmountsPrompt, [bytes], ct);
            if (string.IsNullOrWhiteSpace(focused.Text)) return;

            var text = StripThinkBlocks(focused.Text);
            var amountExclTax = ReadFocusedAmount(text, "不含税金额");
            var taxAmount = ReadFocusedAmount(text, "税额");
            var totalAmount = ReadFocusedAmount(text, "价税合计");
            if (!AmountsAreSelfConsistent(amountExclTax, taxAmount, totalAmount))
            {
                _logger.LogInformation("发票 OCR 聚焦重读金额不完整或仍不自洽，保留首次识别结果");
                return;
            }

            parsed.AmountExclTax = amountExclTax;
            parsed.TaxAmount = taxAmount;
            parsed.TotalAmount = totalAmount;
            _logger.LogInformation("发票 OCR 聚焦重读得到自洽金额，已仅替换三个金额字段");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "发票 OCR 聚焦重读失败，保留首次识别结果");
        }
    }

    private static decimal? ReadFocusedAmount(string text, string label)
    {
        var labelAt = text.IndexOf(label, StringComparison.OrdinalIgnoreCase);
        if (labelAt < 0) return null;

        var value = text[(labelAt + label.Length)..].TrimStart();
        value = value.TrimStart('=', ':', '：').TrimStart();
        value = value.TrimStart('¥', '￥', '$').TrimStart();
        if (value.Length == 0) return null;

        var length = value[0] is '+' or '-' ? 1 : 0;
        var hasDigit = false;
        while (length < value.Length)
        {
            var ch = value[length];
            if (char.IsDigit(ch))
            {
                hasDigit = true;
            }
            else if (ch is not ('.' or ',' or '，'))
            {
                break;
            }
            length++;
        }
        return hasDigit ? ParseAmount(value[..length]) : null;
    }

    private string DescribeTargets()
    {
        try
        {
            var endpoints = VisionEndpointResolver.Resolve(_options);
            return string.Join("；", endpoints.Select(e => e.Target));
        }
        catch (InvalidOperationException)
        {
            return $"OVMS {_options.OvmsUrl}，模型 {_options.VisionModel}";
        }
    }

    internal const string InvoicePrompt = """
        你是发票识别助手。请仔细读取图片中的发票，只输出一个 JSON 对象，不要输出解释文字、Markdown 代码块或思考过程。
        JSON 字段必须使用下列英文键名（无法确认的字段用空字符串或 null，不要猜测）：
        {
          "kind": "special（增值税专用发票/数电专票）或 general（增值税普通发票/数电普票）或 other（其他凭证）",
          "number": "发票号码",
          "invoiceCode": "发票代码（没有则为空字符串）",
          "issueDate": "开票日期，格式 yyyy-MM-dd",
          "sellerName": "销售方名称",
          "sellerTaxNo": "销售方纳税人识别号",
          "buyerName": "购买方名称",
          "buyerTaxNo": "购买方纳税人识别号",
          "itemName": "货物或应税劳务、服务名称",
          "amountExclTax": "不含税金额。逐位抄录发票上印的数字，保留发票上的小数位（发票印 5345.54 就写 5345.54），不要四舍五入、不要省略角分、不要自行换算；不带货币符号和千分位逗号",
          "taxRate": "税率，如 0.13 或 13%",
          "taxAmount": "税额。要求同 amountExclTax：逐位抄录、保留发票上的小数位，不要四舍五入或省略角分",
          "totalAmount": "价税合计。要求同 amountExclTax：逐位抄录、保留发票上的小数位，不要四舍五入或省略角分"
        }
        金额三字段（amountExclTax / taxAmount / totalAmount）必须与发票印刷字符逐位一致：印了两位小数就必须输出两位小数，含 0 的角分位也要写出来，不得为了凑整数而截断。
        """;

    // ---------------- 校验与解码 ----------------

    private static string NormalizeDirection(string? direction)
    {
        var d = (direction ?? "").Trim().ToLowerInvariant();
        if (d.Length == 0) return CompanyInvoiceDirections.Output;
        if (d is not (CompanyInvoiceDirections.Output or CompanyInvoiceDirections.Input))
            throw new ArgumentException("发票方向只能是 output / input");
        return d;
    }

    private static byte[] DecodeContent(string? contentBase64)
    {
        if (string.IsNullOrWhiteSpace(contentBase64))
            throw new ArgumentException("请先选择要识别的发票图片");
        var trimmed = contentBase64.Trim();
        if (trimmed.Length > (MaxStructuredBytes * 4 / 3) + 64)
            throw new ArgumentException("文件过大（最多 20 MB）");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(trimmed);
        }
        catch (FormatException)
        {
            throw new ArgumentException("文件内容不是有效的 Base64 编码");
        }
        if (bytes.Length == 0) throw new ArgumentException("发票图片为空");
        if (bytes.Length > MaxStructuredBytes)
            throw new ArgumentException("文件过大（最多 20 MB）");
        return bytes;
    }

    internal static bool IsSupportedImage(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return true;
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A) return true;
        if (bytes.Length >= 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P') return true;
        if (bytes.Length >= 6 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8') return true;
        return false;
    }

    // ---------------- 模型输出解析 ----------------

    internal static CompanyInvoiceOcrResultDto ParseModelOutput(string modelText, string direction)
    {
        var json = ExtractJsonObject(modelText)
            ?? throw new InvalidOperationException(
                "这张图片看起来不是可识别的发票，或图片不够清晰，请核对文件是否正确；可换一张发票图片重试，或手工填写下方表单后保存。");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                "无法读取这张图片的发票识别结果，请换一张发票图片重试，或手工填写下方表单后保存。");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException(
                    "无法读取这张图片的发票识别结果，请换一张发票图片重试，或手工填写下方表单后保存。");

            var props = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in doc.RootElement.EnumerateObject())
                props[p.Name.Trim()] = p.Value;

            var sellerName = NullIfEmpty(Truncate(ReadText(props, "sellerName", "seller", "销售方名称"), 100));
            var sellerTaxNo = NullIfEmpty(Truncate(ReadText(props, "sellerTaxNo", "sellerTaxId", "销售方税号", "销售方纳税人识别号"), 40));
            var buyerName = NullIfEmpty(Truncate(ReadText(props, "buyerName", "buyer", "购买方名称"), 100));
            var buyerTaxNo = NullIfEmpty(Truncate(ReadText(props, "buyerTaxNo", "buyerTaxId", "购买方税号", "购买方纳税人识别号"), 40));

            var isInput = direction == CompanyInvoiceDirections.Input;
            var counterpartyName = (isInput ? sellerName : buyerName) ?? "";
            var counterpartyTaxNo = isInput ? sellerTaxNo : buyerTaxNo;
            var rawKind = ReadText(props, "kind", "invoiceKind", "type", "invoiceType");

            return new CompanyInvoiceOcrResultDto
            {
                Direction = direction,
                Kind = NormalizeKind(rawKind),
                KindRecognized = IsKindRecognized(rawKind),
                Number = Truncate(ReadText(props, "number", "invoiceNumber", "invoiceNo", "发票号码"), 40) ?? "",
                InvoiceCode = NullIfEmpty(Truncate(ReadText(props, "invoiceCode", "code", "发票代码"), 40)),
                IssueDate = ParseDate(ReadText(props, "issueDate", "date", "billingDate", "开票日期")),
                CounterpartyName = counterpartyName,
                CounterpartyTaxNo = counterpartyTaxNo,
                SellerName = sellerName,
                SellerTaxNo = sellerTaxNo,
                BuyerName = buyerName,
                BuyerTaxNo = buyerTaxNo,
                ItemName = NullIfEmpty(Truncate(ReadText(props, "itemName", "item", "goodsName", "项目名称"), 100)),
                AmountExclTax = ParseAmount(ReadText(props, "amountExclTax", "amountExcludingTax", "amountWithoutTax", "exclTax", "amount", "不含税金额")),
                TaxRate = ParseTaxRate(ReadText(props, "taxRate", "rate", "税率")),
                TaxAmount = ParseAmount(ReadText(props, "taxAmount", "tax", "税额")),
                TotalAmount = ParseAmount(ReadText(props, "totalAmount", "total", "amountWithTax", "价税合计")),
                RawText = Truncate(modelText, 2000)
            };
        }
    }

    /// <summary>从模型输出中截取第一个完整的 JSON 对象（忽略 think 块、Markdown 代码围栏与前后解释文字）。</summary>
    internal static string? ExtractJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = StripThinkBlocks(raw);
        var start = text.IndexOf('{');
        if (start < 0) return null;
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (ch == '\\') { escaped = true; continue; }
                if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') { inString = true; continue; }
            if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0) return text[start..(i + 1)];
            }
        }
        return null;
    }

    private static string StripThinkBlocks(string raw)
    {
        var text = raw;
        while (true)
        {
            var start = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
            if (start < 0) break;
            var end = text.IndexOf("</think>", start + 7, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                text = text[..start];
                break;
            }
            text = text.Remove(start, end + 8 - start);
        }
        return text;
    }

    private static string? ReadText(Dictionary<string, JsonElement> props, params string[] names)
    {
        foreach (var name in names)
        {
            if (!props.TryGetValue(name, out var el)) continue;
            var text = el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null
            };
            text = text?.Trim();
            if (!string.IsNullOrEmpty(text)) return text;
        }
        return null;
    }

    internal static string NormalizeKind(string? raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return CompanyInvoiceKinds.General;
        if (text.Contains("专用") || text.Contains("专票") || text.Contains("special") || text == "1")
            return CompanyInvoiceKinds.Special;
        if (text.Contains("普通") || text.Contains("普票") || text.Contains("general") || text == "2")
            return CompanyInvoiceKinds.General;
        return CompanyInvoiceKinds.Other;
    }

    /// <summary>模型给出的票种文本是否可明确归入专票/普票/其他（未识别或乱码返回 false）。</summary>
    internal static bool IsKindRecognized(string? raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return false;
        return text.Contains("专用") || text.Contains("专票") || text.Contains("special") || text == "1"
            || text.Contains("普通") || text.Contains("普票") || text.Contains("general") || text == "2"
            || text.Contains("其他") || text.Contains("other") || text == "3";
    }

    internal static DateTime? ParseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        string[] formats =
        [
            "yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d", "yyyy.MM.dd", "yyyy.M.d",
            "yyyy年MM月dd日", "yyyy年M月d日", "yyyyMMdd"
        ];
        if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
            && IsReasonableDate(dt))
            return dt.Date;
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)
            && IsReasonableDate(dt))
            return dt.Date;
        return null;
    }

    private static bool IsReasonableDate(DateTime dt) => dt.Year >= 2000 && dt.Year <= 2100;

    internal static decimal? ParseAmount(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        var negative = (text.StartsWith('(') && text.EndsWith(')'))
                       || (text.StartsWith('（') && text.EndsWith('）'));
        if (negative) text = text[1..^1];
        foreach (var token in new[] { "¥", "￥", "$", ",", "，", " ", "\u00A0", "元", "CNY", "RMB", "cny", "rmb" })
            text = text.Replace(token, "", StringComparison.Ordinal);
        text = text.TrimStart('：', ':');
        if (!decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            return null;
        if (negative) value = -value;
        if (Math.Abs(value) > 1_000_000_000_000m) return null;
        return Math.Round(value, 2, MidpointRounding.AwayFromZero);
    }

    internal static decimal? ParseTaxRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        if (text.Contains("免税") || text.Contains("不征税")) return 0m;
        var isPercent = text.Contains('%') || text.Contains('％');
        foreach (var token in new[] { "%", "％", " ", "\u00A0", "税率", ":", "：" })
            text = text.Replace(token, "", StringComparison.Ordinal);
        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)) return null;
        if (isPercent || value > 1m) value /= 100m;
        if (value < 0m || value > 1m) return null;
        return Math.Round(value, 4, MidpointRounding.AwayFromZero);
    }

    private static string? Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return null;
        return text.Length <= max ? text : text[..max];
    }

    private static string? NullIfEmpty(string? text)
        => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
