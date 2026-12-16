using System.Net;
using System.Text;
using System.Text.Json;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Core.Services;
using Baihua.Family.Tests.Services.Studio;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I12：发票 OCR 辅助识别（图片校验、模型 JSON 解析、方向映射、OVMS 调用错误处理）。</summary>
public class CompanyAccountingInvoiceOcrTests
{
    // ---------------- 图片与请求校验 ----------------

    [Fact]
    public async Task Recognize_ValidatesDirectionAndImageContent()
    {
        var (svc, handler) = CreateService();

        var empty = await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest { ContentBase64 = "  " }));
        Assert.Contains("请先选择", empty.Message);

        var badBase64 = await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest { ContentBase64 = "not-base64!!!" }));
        Assert.Contains("Base64", badBase64.Message);

        var badDirection = await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                Direction = "transfer",
                ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
            }));
        Assert.Contains("方向", badDirection.Message);

        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4 fake invoice").Concat(new byte[16]).ToArray();
        var notImage = await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest { ContentBase64 = Convert.ToBase64String(pdf) }));
        Assert.Contains("仅支持 JPG / PNG / WebP / GIF", notImage.Message);
        Assert.Contains("不支持 PDF", notImage.Message);

        // 9MB PNG：超过图片 8MB 上限，但未超过结构化文档 20MB 上限
        byte[] largePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[9 * 1024 * 1024]];
        var large = await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                FileName = "large.png",
                ContentBase64 = Convert.ToBase64String(largePng)
            }));
        Assert.Contains("图片过大（最多 8 MB）", large.Message);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Recognize_RejectsOver20MBStructuredFile_WithoutImageWording()
    {
        var (svc, handler) = CreateService();
        var overLimitBase64 = new string('A', (CompanyInvoiceOcrService.MaxStructuredBytes * 4 / 3) + 128);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                FileName = "large.ofd",
                ContentBase64 = overLimitBase64
            }));

        Assert.Equal("文件过大（最多 20 MB）", ex.Message);
        Assert.DoesNotContain("图片", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void IsSupportedImage_RecognisesJpegPngWebpGif()
    {
        Assert.True(CompanyInvoiceOcrService.IsSupportedImage(StudioHost.TinyPng()));
        Assert.True(CompanyInvoiceOcrService.IsSupportedImage(StudioHost.TinyJpeg()));
        Assert.True(CompanyInvoiceOcrService.IsSupportedImage(StudioHost.TinyGif()));
        byte[] webp = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, 0, 0, 0, 0];
        Assert.True(CompanyInvoiceOcrService.IsSupportedImage(webp));
        Assert.False(CompanyInvoiceOcrService.IsSupportedImage([1, 2, 3, 4]));
        Assert.False(CompanyInvoiceOcrService.IsSupportedImage(Encoding.ASCII.GetBytes("GIF7")));
    }

    // ---------------- 解析与映射 ----------------

    [Fact]
    public void ParseModelOutput_FullJson_WithThinkAndCodeFence_MapsFieldsByDirection()
    {
        var modelText = """
            <think>先看发票抬头再看金额 {"fake":1}</think>
            这是识别结果：
            ```json
            {
              "kind": "增值税专用发票",
              "number": "26000000012345678901",
              "invoiceCode": "011002600111",
              "issueDate": "2026年12月15日",
              "sellerName": "某某科技有限公司",
              "sellerTaxNo": "91110000MA01ABCDEF",
              "buyerName": "另一家客户有限公司",
              "buyerTaxNo": "91310000MA02XYZ123",
              "itemName": "技术服务费",
              "amountExclTax": "¥1,000.00",
              "taxRate": "6%",
              "taxAmount": "¥60.00",
              "totalAmount": "1,060.00"
            }
            ```
            以上仅供参考。
            """;

        var output = CompanyInvoiceOcrService.ParseModelOutput(modelText, CompanyInvoiceDirections.Output);
        Assert.Equal(CompanyInvoiceDirections.Output, output.Direction);
        Assert.Equal(CompanyInvoiceKinds.Special, output.Kind);
        Assert.Equal("26000000012345678901", output.Number);
        Assert.Equal("011002600111", output.InvoiceCode);
        Assert.Equal(new DateTime(2026, 12, 15), output.IssueDate);
        Assert.Equal("另一家客户有限公司", output.CounterpartyName);
        Assert.Equal("91310000MA02XYZ123", output.CounterpartyTaxNo);
        Assert.Equal("某某科技有限公司", output.SellerName);
        Assert.Equal("91110000MA01ABCDEF", output.SellerTaxNo);
        Assert.Equal("另一家客户有限公司", output.BuyerName);
        Assert.Equal("91310000MA02XYZ123", output.BuyerTaxNo);
        Assert.Equal("技术服务费", output.ItemName);
        Assert.Equal(1000.00m, output.AmountExclTax);
        Assert.Equal(0.06m, output.TaxRate);
        Assert.Equal(60.00m, output.TaxAmount);
        Assert.Equal(1060.00m, output.TotalAmount);
        Assert.Contains("增值税专用发票", output.RawText);

        var input = CompanyInvoiceOcrService.ParseModelOutput(modelText, CompanyInvoiceDirections.Input);
        Assert.Equal("某某科技有限公司", input.CounterpartyName);
        Assert.Equal("91110000MA01ABCDEF", input.CounterpartyTaxNo);
        Assert.Equal("另一家客户有限公司", input.BuyerName);
    }

    [Fact]
    public void ParseModelOutput_MissingOrMalformedFields_DegradeToNullsAndDefaults()
    {
        var result = CompanyInvoiceOcrService.ParseModelOutput("""
            {
              "kind": "",
              "number": 12345678,
              "issueDate": "2026-99-99",
              "sellerName": "  销售方  ",
              "amountExclTax": "abc",
              "taxRate": "150%",
              "totalAmount": "￥ 1,234.5",
              "invoiceCode": null,
              "buyerName": null
            }
            """, CompanyInvoiceDirections.Output);

        Assert.Equal(CompanyInvoiceKinds.General, result.Kind);
        Assert.Equal("12345678", result.Number);
        Assert.Null(result.IssueDate);
        Assert.Null(result.InvoiceCode);
        Assert.Equal("销售方", result.SellerName);
        Assert.Equal("", result.CounterpartyName);
        Assert.Null(result.CounterpartyTaxNo);
        Assert.Null(result.AmountExclTax);
        Assert.Null(result.TaxRate);
        Assert.Null(result.TaxAmount);
        Assert.Equal(1234.50m, result.TotalAmount);
    }

    [Fact]
    public void ParseModelOutput_ReportsWhetherKindWasRecognized()
    {
        var decided = CompanyInvoiceOcrService.ParseModelOutput(
            """{"kind":"增值税专用发票"}""", CompanyInvoiceDirections.Output);
        Assert.True(decided.KindRecognized);
        Assert.Equal(CompanyInvoiceKinds.Special, decided.Kind);

        // 未识别票种：KindRecognized=false，Kind 仍保持旧默认值 general 兼容旧调用方
        var missing = CompanyInvoiceOcrService.ParseModelOutput(
            """{"number":"1"}""", CompanyInvoiceDirections.Output);
        Assert.False(missing.KindRecognized);
        Assert.Equal(CompanyInvoiceKinds.General, missing.Kind);

        var garbled = CompanyInvoiceOcrService.ParseModelOutput(
            """{"kind":"看不懂"}""", CompanyInvoiceDirections.Output);
        Assert.False(garbled.KindRecognized);

        var other = CompanyInvoiceOcrService.ParseModelOutput(
            """{"kind":"其他凭证"}""", CompanyInvoiceDirections.Input);
        Assert.True(other.KindRecognized);
        Assert.Equal(CompanyInvoiceKinds.Other, other.Kind);
    }

    [Fact]
    public void ParseModelOutput_TruncatesLongTextFields()
    {
        var result = CompanyInvoiceOcrService.ParseModelOutput(
            JsonSerializer.Serialize(new
            {
                number = new string('9', 80),
                invoiceCode = new string('8', 80),
                buyerName = new string('买', 150),
                buyerTaxNo = new string('T', 80),
                itemName = new string('项', 150)
            }),
            CompanyInvoiceDirections.Output);

        Assert.Equal(40, result.Number.Length);
        Assert.Equal(40, result.InvoiceCode!.Length);
        Assert.Equal(100, result.CounterpartyName.Length);
        Assert.Equal(40, result.CounterpartyTaxNo!.Length);
        Assert.Equal(100, result.ItemName!.Length);
    }

    [Theory]
    [InlineData("{", null)]
    [InlineData("没有 JSON", null)]
    [InlineData("<think>{\"a\":1}</think>{\"number\":\"1\"}", "{\"number\":\"1\"}")]
    [InlineData("{\"itemName\":\"服务 {A} \\\"带引号\\\"\"}", "{\"itemName\":\"服务 {A} \\\"带引号\\\"\"}")]
    [InlineData("前文 {\"a\":{\"b\":1}} 后文 {x}", "{\"a\":{\"b\":1}}")]
    public void ExtractJsonObject_HandlesFencesThinkAndNestedBraces(string input, string? expected)
    {
        Assert.Equal(expected, CompanyInvoiceOcrService.ExtractJsonObject(input));
    }

    [Fact]
    public void ParseModelOutput_InvalidOrNonJsonModelText_ThrowsReadableError()
    {
        var noJson = Assert.Throws<InvalidOperationException>(() =>
            CompanyInvoiceOcrService.ParseModelOutput("抱歉，我看不清这张图片。", CompanyInvoiceDirections.Output));
        Assert.Contains("不是可识别的发票", noJson.Message);
        Assert.Contains("手工填写", noJson.Message);

        var broken = Assert.Throws<InvalidOperationException>(() =>
            CompanyInvoiceOcrService.ParseModelOutput("{\"number\": }", CompanyInvoiceDirections.Output));
        Assert.Contains("无法读取", broken.Message);
        Assert.Contains("手工填写", broken.Message);
    }

    [Theory]
    [InlineData("增值税专用发票", CompanyInvoiceKinds.Special)]
    [InlineData("数电专票", CompanyInvoiceKinds.Special)]
    [InlineData("special", CompanyInvoiceKinds.Special)]
    [InlineData("增值税普通发票", CompanyInvoiceKinds.General)]
    [InlineData("电子普票", CompanyInvoiceKinds.General)]
    [InlineData("general", CompanyInvoiceKinds.General)]
    [InlineData("", CompanyInvoiceKinds.General)]
    [InlineData("定额发票", CompanyInvoiceKinds.Other)]
    [InlineData("other", CompanyInvoiceKinds.Other)]
    public void NormalizeKind_RecognisesChineseAndEnglish(string raw, string expected)
    {
        Assert.Equal(expected, CompanyInvoiceOcrService.NormalizeKind(raw));
    }

    [Theory]
    [InlineData("2026-12-15", true, 2026, 12, 15)]
    [InlineData("2026/12/5", true, 2026, 12, 5)]
    [InlineData("2026.12.15", true, 2026, 12, 15)]
    [InlineData("2026年12月15日", true, 2026, 12, 15)]
    [InlineData("20261215", true, 2026, 12, 15)]
    [InlineData("2026-12-15 10:30:00", true, 2026, 12, 15)]
    [InlineData("2026-99-99", false, 0, 0, 0)]
    [InlineData("1999-01-01", false, 0, 0, 0)]
    [InlineData("", false, 0, 0, 0)]
    public void ParseDate_HandlesCommonFormatsAndRejectsOutOfRange(
        string raw, bool ok, int year, int month, int day)
    {
        var result = CompanyInvoiceOcrService.ParseDate(raw);
        if (ok)
        {
            Assert.NotNull(result);
            Assert.Equal(new DateTime(year, month, day), result.Value);
        }
        else
        {
            Assert.Null(result);
        }
    }

    [Theory]
    [InlineData("¥1,234.56", "1234.56")]
    [InlineData("￥ 1,000", "1000")]
    [InlineData("-100.5", "-100.5")]
    [InlineData("(88.8)", "-88.8")]
    [InlineData("（88.8）", "-88.8")]
    [InlineData("10.005", "10.01")]
    [InlineData("abc", null)]
    [InlineData("", null)]
    public void ParseAmount_HandlesCurrencyCommasAndNegatives(string raw, string? expected)
    {
        var expectedValue = expected == null ? (decimal?)null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expectedValue, CompanyInvoiceOcrService.ParseAmount(raw));
    }

    [Theory]
    [InlineData("13%", "0.13")]
    [InlineData("0.13", "0.13")]
    [InlineData("13", "0.13")]
    [InlineData("6％", "0.06")]
    [InlineData("1%", "0.01")]
    [InlineData("0", "0")]
    [InlineData("免税", "0")]
    [InlineData("不征税", "0")]
    [InlineData("150%", null)]
    [InlineData("-1%", null)]
    [InlineData("abc", null)]
    [InlineData("", null)]
    public void ParseTaxRate_NormalisesPercentAndDecimals(string raw, string? expected)
    {
        var expectedValue = expected == null ? (decimal?)null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expectedValue, CompanyInvoiceOcrService.ParseTaxRate(raw));
    }

    // ---------------- OVMS 调用 ----------------

    [Fact]
    public async Task RecognizeAsync_CallsVisionClient_WithImageDataUrlAndAcceptsFencedJson()
    {
        var (svc, handler) = CreateService();
        const string content = """
            ```json
            {"kind":"general","number":"0001","issueDate":"2026-12-15","sellerName":"销售方","sellerTaxNo":"TAX-S","buyerName":"购买方","buyerTaxNo":"TAX-B","itemName":"咨询服务","amountExclTax":"100.00","taxRate":"0.01","taxAmount":"1.00","totalAmount":"101.00"}
            ```
            """;
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, Completion(content));

        var result = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            Direction = CompanyInvoiceDirections.Input,
            FileName = "invoice.png",
            ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
        });

        Assert.Equal(CompanyInvoiceKinds.General, result.Kind);
        Assert.Equal("0001", result.Number);
        Assert.Equal(new DateTime(2026, 12, 15), result.IssueDate);
        Assert.Equal("销售方", result.CounterpartyName);
        Assert.Equal("TAX-S", result.CounterpartyTaxNo);
        Assert.Equal("购买方", result.BuyerName);
        Assert.Equal("咨询服务", result.ItemName);
        Assert.Equal(100m, result.AmountExclTax);
        Assert.Equal(0.01m, result.TaxRate);
        Assert.Equal(1m, result.TaxAmount);
        Assert.Equal(101m, result.TotalAmount);

        var req = Assert.Single(handler.Requests);
        Assert.Equal("/v1/chat/completions", req.RequestUri!.AbsolutePath);
        using var doc = JsonDocument.Parse(handler.RequestBodies[0]!);
        Assert.Equal("qwen3-vl-4b", doc.RootElement.GetProperty("model").GetString());
        var contentArr = doc.RootElement.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToList();
        Assert.Contains(contentArr, c =>
            c.GetProperty("type").GetString() == "text" &&
            c.GetProperty("text").GetString()!.Contains("amountExclTax"));
        Assert.Contains(contentArr, c =>
            c.GetProperty("type").GetString() == "image_url" &&
            c.GetProperty("image_url").GetProperty("url").GetString()!.StartsWith("data:image/png;base64,"));
    }

    [Fact]
    public async Task RecognizeAsync_SelfConsistentAmounts_DoesNotRefocus()
    {
        var (svc, handler) = CreateService();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, Completion("""
            {"kind":"general","number":"0001","sellerName":"销售方","buyerName":"购买方",
             "amountExclTax":"5345.54","taxAmount":"53.46","totalAmount":"5399.00"}
            """));

        var result = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
        });

        Assert.Equal(5345.54m, result.AmountExclTax);
        Assert.Equal(53.46m, result.TaxAmount);
        Assert.Equal(5399.00m, result.TotalAmount);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RecognizeAsync_InconsistentAmounts_UsesOnlySelfConsistentFocusedAmounts()
    {
        var (svc, handler) = CreateService();
        const string firstResponse = """
            {"kind":"special","number":"26222000000083048881","invoiceCode":"",
             "issueDate":"2026-12-15","sellerName":"原销售方","sellerTaxNo":"TAX-S",
             "buyerName":"原购买方","buyerTaxNo":"TAX-B","itemName":"笔记本","taxRate":"1%",
             "amountExclTax":5345,"taxAmount":53,"totalAmount":5399}
            """;
        var callCount = 0;
        handler.Handler = (_, _) =>
        {
            callCount++;
            return callCount == 1
                ? Json(HttpStatusCode.OK, Completion(firstResponse))
                : Json(HttpStatusCode.OK, Completion("""
                    识别结果如下（附加说明）：
                    不含税金额 = 5345.54 元
                    税额：53.46元
                    价税合计 =
                    5399.00 元
                    以上三个金额供核对。
                    """));
        };

        var result = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
        });

        Assert.Equal(5345.54m, result.AmountExclTax);
        Assert.Equal(53.46m, result.TaxAmount);
        Assert.Equal(5399.00m, result.TotalAmount);
        Assert.Equal("26222000000083048881", result.Number);
        Assert.Equal(new DateTime(2026, 12, 15), result.IssueDate);
        Assert.Equal("原销售方", result.SellerName);
        Assert.Equal("原购买方", result.BuyerName);
        Assert.Equal("原购买方", result.CounterpartyName);
        Assert.Equal("笔记本", result.ItemName);
        Assert.Equal(0.01m, result.TaxRate);
        Assert.Equal(firstResponse, result.RawText);
        Assert.Equal(2, handler.Requests.Count);

        using var secondRequest = JsonDocument.Parse(handler.RequestBodies[1]!);
        var prompt = secondRequest.RootElement.GetProperty("messages")[0]
            .GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("不含税金额=", prompt);
        Assert.DoesNotContain("amountExclTax", prompt);
    }

    [Theory]
    [InlineData("inconsistent")]
    [InlineData("malformed")]
    [InlineData("http-error")]
    public async Task RecognizeAsync_FocusedReadFails_KeepsInitialResult(string mode)
    {
        var (svc, handler) = CreateService();
        var callCount = 0;
        handler.Handler = (_, _) =>
        {
            callCount++;
            if (callCount == 1)
                return Json(HttpStatusCode.OK, Completion("""
                    {"kind":"general","number":"0001","sellerName":"销售方","buyerName":"购买方",
                     "itemName":"笔记本","taxRate":"1%","amountExclTax":5345,"taxAmount":53,"totalAmount":5399}
                    """));
            if (mode == "http-error") throw new HttpRequestException("focused read failed");
            return Json(HttpStatusCode.OK, Completion(mode == "inconsistent"
                ? "不含税金额=5345.54元\n税额=53元\n价税合计=5399元"
                : "看不清，三项留空，没有可解析的金额。"));
        };

        var result = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
        });

        Assert.Equal(5345m, result.AmountExclTax);
        Assert.Equal(53m, result.TaxAmount);
        Assert.Equal(5399m, result.TotalAmount);
        Assert.Equal("0001", result.Number);
        Assert.Equal("销售方", result.SellerName);
        Assert.Equal("购买方", result.BuyerName);
        Assert.Equal("笔记本", result.ItemName);
        Assert.Equal(0.01m, result.TaxRate);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task RecognizeAsync_OvmsHttpError_ReportsPlainServiceUnavailableMessage()
    {
        var (svc, handler) = CreateService();
        handler.Handler = (_, _) => Json(HttpStatusCode.InternalServerError, "{\"error\":\"model not loaded\"}");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
            }));
        Assert.Contains("暂时不可用", ex.Message);
        Assert.Contains("手工填写", ex.Message);
        Assert.DoesNotContain("OVMS", ex.Message);
        Assert.DoesNotContain("500", ex.Message);
    }

    /// <summary>D2：显存不足要与「AI 没响应」分开归类，文案指向「换小图」而不是「重试」。</summary>
    [Fact]
    public async Task RecognizeAsync_ImageTooLargeForModel_ReportsResolutionTooHigh()
    {
        var (svc, handler) = CreateService();
        // OVMS（Intel GPU 插件）对 2600×1733 大图的真实 400 响应体
        handler.Handler = (_, _) => Json(HttpStatusCode.BadRequest,
            "{\"error\":\"[GPU] Exceeded max size of memory object allocation: requested 1224440064 bytes\"}");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
            }));

        Assert.Contains("分辨率太高", ex.Message);
        Assert.Contains("显存放不下", ex.Message);
        Assert.Contains("手工填写", ex.Message);
        Assert.DoesNotContain("没有响应", ex.Message);
        Assert.DoesNotContain("暂时不可用", ex.Message);
        Assert.DoesNotContain("OVMS", ex.Message);
        Assert.DoesNotContain("400", ex.Message);
        Assert.DoesNotContain("Exceeded", ex.Message);
    }

    /// <summary>多端点全部因大图失败时，聚合错误消息仍要归类到「分辨率太高」。</summary>
    [Fact]
    public async Task RecognizeAsync_AllEndpointsMemoryError_ReportsResolutionTooHigh()
    {
        var (svc, handler) = CreateService(o =>
        {
            o.VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "mlx-vlm", Label = "MLX 视觉模型", BaseUrl = "http://127.0.0.1:8011",
                    Model = "mlx-vl", Priority = 10, Runtime = "mlx-vlm"
                },
                new VisionEndpointOption
                {
                    Id = "ovms", Label = "OVMS", BaseUrl = "http://127.0.0.1:8000",
                    Model = "qwen3-vl-4b", Priority = 20, Runtime = "ovms"
                }
            ];
        });
        handler.Handler = (_, _) => Json(HttpStatusCode.BadRequest,
            "{\"error\":\"CUDA out of memory: requested 1224440064 bytes\"}");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
            }));

        Assert.Contains("分辨率太高", ex.Message);
        Assert.DoesNotContain("没有响应", ex.Message);
        Assert.DoesNotContain("所有视觉模型端点", ex.Message);
        Assert.DoesNotContain("out of memory", ex.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("OVMS 返回 400: [GPU] Exceeded max size of memory object allocation: requested 1 bytes", true)]
    [InlineData("CUDA out of memory", true)]
    [InlineData("显存不足，换个小一点的图", true)]
    [InlineData("invalid image format", false)]
    [InlineData("请求超时", false)]
    [InlineData("", false)]
    public void IsImageTooLargeForModel_DetectsOomPhrasing(string message, bool expected)
        => Assert.Equal(expected, CompanyInvoiceOcrService.IsImageTooLargeForModel(new InvalidOperationException(message)));

    [Fact]
    public void IsImageTooLargeForModel_WalksInnerExceptions()
    {
        var inner = new InvalidOperationException("Exceeded max size of memory object allocation");
        Assert.True(CompanyInvoiceOcrService.IsImageTooLargeForModel(
            new InvalidOperationException("调用失败", inner)));
        Assert.False(CompanyInvoiceOcrService.IsImageTooLargeForModel(
            new InvalidOperationException("调用失败", new HttpRequestException("Connection refused"))));
    }

    [Fact]
    public async Task RecognizeAsync_OvmsUnreachable_ReportsPlainServiceUnavailableMessage()
    {
        var (svc, handler) = CreateService(o => o.VisionModel = "qwen3-vl-4b-test");
        handler.Handler = (_, _) => throw new HttpRequestException("Connection refused");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                ContentBase64 = Convert.ToBase64String(StudioHost.TinyJpeg())
            }));
        Assert.Contains("暂时不可用", ex.Message);
        Assert.Contains("手工填写", ex.Message);
        Assert.DoesNotContain("视觉模型", ex.Message);
        Assert.DoesNotContain("OVMS", ex.Message);
        Assert.DoesNotContain("qwen3-vl-4b-test", ex.Message);
        Assert.DoesNotContain("127.0.0.1", ex.Message);
    }

    [Fact]
    public async Task RecognizeAsync_TimeoutAndEmptyOrNonJsonContent_ThrowFriendlyErrors()
    {
        var (svc, handler) = CreateService();
        var request = new CompanyInvoiceOcrRequest { ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng()) };

        handler.Handler = (_, _) => throw new TaskCanceledException("timeout");
        var timeout = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RecognizeAsync(request));
        Assert.Contains("超时", timeout.Message);
        Assert.Contains("手工填写", timeout.Message);
        Assert.DoesNotContain("视觉模型", timeout.Message);

        handler.Handler = (_, _) => Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":null}}]}");
        var empty = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RecognizeAsync(request));
        Assert.Contains("不是可识别的发票", empty.Message);
        Assert.Contains("手工填写", empty.Message);

        handler.Handler = (_, _) => Json(HttpStatusCode.OK, Completion("我无法识别这张图片"));
        var nonJson = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RecognizeAsync(request));
        Assert.Contains("不是可识别的发票", nonJson.Message);
        Assert.Contains("手工填写", nonJson.Message);
    }

    [Fact]
    public async Task RecognizeAsync_NonInvoiceOutput_ReportsNotAnInvoice()
    {
        var (svc, handler) = CreateService();
        var request = new CompanyInvoiceOcrRequest { ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng()) };

        handler.Handler = (_, _) => Json(HttpStatusCode.OK, Completion("""{"kind":"other"}"""));
        var other = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RecognizeAsync(request));
        Assert.Contains("不是可识别的发票", other.Message);
        Assert.Contains("手工填写", other.Message);

        handler.Handler = (_, _) => Json(HttpStatusCode.OK, Completion("""{"number":"","sellerName":""}"""));
        var blank = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RecognizeAsync(request));
        Assert.Contains("不是可识别的发票", blank.Message);
        Assert.Contains("手工填写", blank.Message);
    }

    /// <summary>
    /// 2026-12-16 第 7 轮实测：上传百花自己的界面截图，4bit 小模型「补全」出发票号码与一整套
    /// 自洽金额（1200 + 72 = 1272），但抬头（销售方 / 购买方）全空。真实发票不可能没有销售方名称，
    /// 所以这种情况必须判为不可识别，不能让臆造数据进预填表单。
    /// </summary>
    [Fact]
    public async Task RecognizeAsync_FabricatedInvoiceWithoutPartyName_IsRejected()
    {
        var (svc, handler) = CreateService();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, Completion("""
            {"kind":"general","number":"00334234","issueDate":"2024-12-16",
             "sellerName":"","buyerName":"","itemName":"笔记本",
             "amountExclTax":1200,"taxRate":"0.06","taxAmount":72,"totalAmount":1272}
            """));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                Direction = CompanyInvoiceDirections.Output,
                FileName = "截图.png",
                ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
            }));

        Assert.Contains("没有识别到销售方或购买方名称", ex.Message);
        Assert.Contains("手工填写", ex.Message);
    }

    /// <summary>同一条守门规则不能误伤真实发票：只要读到销售方名称就照常返回。</summary>
    [Fact]
    public async Task RecognizeAsync_InvoiceWithSellerName_IsAccepted()
    {
        var (svc, handler) = CreateService();
        handler.Handler = (_, _) => Json(HttpStatusCode.OK, Completion("""
            {"kind":"general","number":"00334234","issueDate":"2024-12-16",
             "sellerName":"长春市恒晟通信设备有限公司","buyerName":"","itemName":"笔记本",
             "amountExclTax":1200,"taxRate":"0.06","taxAmount":72,"totalAmount":1272}
            """));

        var result = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            FileName = "发票.png",
            ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
        });

        Assert.Equal("00334234", result.Number);
        Assert.Equal("长春市恒晟通信设备有限公司", result.SellerName);
        Assert.Equal(1272m, result.TotalAmount);
    }

    [Fact]
    public async Task RecognizeAsync_FallsBackAcrossVisionEndpoints_AndUsesWinner()
    {
        var (svc, handler) = CreateService(o =>
        {
            o.VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "mlx-vlm", Label = "MLX 视觉模型", BaseUrl = "http://127.0.0.1:8011",
                    Model = "mlx-vl", Priority = 10, Runtime = "mlx-vlm"
                },
                new VisionEndpointOption
                {
                    Id = "ovms", Label = "OVMS", BaseUrl = "http://127.0.0.1:8000",
                    Model = "qwen3-vl-4b", Priority = 20, Runtime = "ovms"
                }
            ];
        });
        handler.Handler = (request, _) =>
        {
            if (request.RequestUri!.Port == 8011)
                throw new HttpRequestException("Connection refused");
            return Json(HttpStatusCode.OK, Completion("""
                {"kind":"special","number":"123","sellerName":"销售方","buyerName":"购买方","totalAmount":"106.00"}
                """));
        };

        var result = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
        });

        Assert.Equal("123", result.Number);
        Assert.Equal("购买方", result.CounterpartyName);
        Assert.Equal(106.00m, result.TotalAmount);
        Assert.Equal(2, handler.Requests.Count);
        using var first = JsonDocument.Parse(handler.RequestBodies[0]!);
        Assert.Equal("mlx-vl", first.RootElement.GetProperty("model").GetString());
        using var second = JsonDocument.Parse(handler.RequestBodies[1]!);
        Assert.Equal("qwen3-vl-4b", second.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task RecognizeAsync_AllEndpointsUnreachable_ReportsPlainUnavailableMessage()
    {
        var (svc, handler) = CreateService(o =>
        {
            o.VisionEndpoints =
            [
                new VisionEndpointOption
                {
                    Id = "mlx-vlm", Label = "MLX 视觉模型", BaseUrl = "http://127.0.0.1:8011",
                    Model = "mlx-vl", Priority = 10, Runtime = "mlx-vlm"
                },
                new VisionEndpointOption
                {
                    Id = "ovms", Label = "OVMS", BaseUrl = "http://127.0.0.1:8000",
                    Model = "qwen3-vl-4b", Priority = 20, Runtime = "ovms"
                }
            ];
        });
        handler.Handler = (_, _) => throw new HttpRequestException("Connection refused");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                ContentBase64 = Convert.ToBase64String(StudioHost.TinyJpeg())
            }));

        Assert.Contains("暂时不可用", ex.Message);
        Assert.Contains("手工填写", ex.Message);
        Assert.DoesNotContain("MLX", ex.Message);
        Assert.DoesNotContain("OVMS", ex.Message);
        Assert.DoesNotContain("127.0.0.1", ex.Message);
        Assert.DoesNotContain("qwen3-vl-4b", ex.Message);
    }

    // ---------------- 辅助 ----------------

    private static (CompanyInvoiceOcrService Service, StubHttpHandler Handler) CreateService(
        Action<ComfyStudioOptions>? configure = null)
    {
        var options = new ComfyStudioOptions { MlxVisionUrl = "" };
        configure?.Invoke(options);
        var handler = new StubHttpHandler();
        var vision = new ComfyStudioVisionClient(
            new StubHttpClientFactory(handler),
            NullLogger<ComfyStudioVisionClient>.Instance,
            Options.Create(options));
        var service = new CompanyInvoiceOcrService(
            vision,
            NullLogger<CompanyInvoiceOcrService>.Instance,
            Options.Create(options));
        return (service, handler);
    }

    private static string Completion(string content)
        => JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { message = new { role = "assistant", content } }
            }
        });

    private static Task<HttpResponseMessage> Json(HttpStatusCode status, string body)
        => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
}
