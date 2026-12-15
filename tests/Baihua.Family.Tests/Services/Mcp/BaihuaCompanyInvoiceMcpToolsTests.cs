using System.Text;
using System.Text.Json;
using Baihua.Contracts;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Core.Services;
using Baihua.Family.Tests.Helpers;
using Baihua.Family.Tests.Services.Studio;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Baihua.Modules.Family.Services.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Baihua.Family.Tests.Services.Mcp;

/// <summary>
/// 百花 MCP 电子发票工具：
/// ① 原件上传（file_path / content_base64）/ 读取（Base64 / save_path）/ 删除，写操作默认 dryRun；
/// ② 匹配流水建议与转记账（confirm 确认、默认值/覆盖、拒绝作废/红冲/已关联/未知账户）；
/// ③ 发票识别（XML 结构化解析、PDF 拒绝、参数校验）。
/// </summary>
[Collection(ProcessEnvCollection.Name)]
public class BaihuaCompanyInvoiceMcpToolsTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private readonly CompanyInvoiceOcrService _ocr;
    private readonly string _tempDir;
    private readonly string? _oldHome;
    private CompanyAccountingService Svc => _host.Service;
    private BaihuaCompanyTools Tools => new(_host.Service, _ocr);

    public BaihuaCompanyInvoiceMcpToolsTests()
    {
        _oldHome = Environment.GetEnvironmentVariable("BAIHUA_HOME");
        _tempDir = Path.Combine(Path.GetTempPath(), "CompanyInvoiceMcpTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Environment.SetEnvironmentVariable("BAIHUA_HOME", _tempDir);
        BaihuaPaths.Reset();
        var options = new ComfyStudioOptions { MlxVisionUrl = "" };
        var vision = new ComfyStudioVisionClient(
            new StubHttpClientFactory(new StubHttpHandler()),
            NullLogger<ComfyStudioVisionClient>.Instance,
            Options.Create(options));
        _ocr = new CompanyInvoiceOcrService(
            vision, NullLogger<CompanyInvoiceOcrService>.Instance, Options.Create(options));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BAIHUA_HOME", _oldHome);
        BaihuaPaths.Reset();
        _host.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 临时目录清理失败不影响测试 */ }
    }

    private static async Task<JsonElement> ParseAsync(Task<string> task)
    {
        using var doc = JsonDocument.Parse(await task);
        return doc.RootElement.Clone();
    }

    private static CompanyInvoiceRequest InvoiceReq(
        string number, string direction = CompanyInvoiceDirections.Output, decimal total = 113m,
        string counterparty = "客户甲", DateTime? date = null) => new()
    {
        Direction = direction,
        Kind = CompanyInvoiceKinds.General,
        Number = number,
        IssueDate = date ?? new DateTime(2026, 4, 5),
        CounterpartyName = counterparty,
        TotalAmount = total,
        TaxRate = 0.13m
    };

    [Fact]
    public async Task Attachment_Upload_Download_SaveAndDelete_RoundTrips()
    {
        var invoice = await Svc.CreateInvoiceAsync(InvoiceReq("MCP-ATT-1"));
        var png = StudioHost.TinyPng();
        var pngPath = Path.Combine(_tempDir, "invoice.png");
        await File.WriteAllBytesAsync(pngPath, png);

        // 默认 dryRun：校验并返回预览，不写库不落盘
        var dry = await ParseAsync(Tools.UploadInvoiceAttachment(invoice.Id.ToString(), file_path: pngPath));
        Assert.True(dry.GetProperty("ok").GetBoolean());
        Assert.True(dry.GetProperty("dryRun").GetBoolean());
        Assert.Equal("invoice.png", dry.GetProperty("file").GetProperty("fileName").GetString());
        Assert.Equal("image/png", dry.GetProperty("file").GetProperty("contentType").GetString());
        Assert.Equal(png.Length, dry.GetProperty("file").GetProperty("sizeBytes").GetInt32());
        Assert.Null((await Svc.GetInvoicesAsync()).Single(i => i.Id == invoice.Id).AttachmentFileName);

        // confirm=true 才真正写入
        var uploadedRoot = await ParseAsync(Tools.UploadInvoiceAttachment(
            invoice.Id.ToString(), file_path: pngPath, confirm: true));
        Assert.True(uploadedRoot.GetProperty("ok").GetBoolean());
        var uploaded = uploadedRoot.GetProperty("invoice");
        Assert.Equal("invoice.png", uploaded.GetProperty("attachmentFileName").GetString());
        Assert.Equal("image/png", uploaded.GetProperty("attachmentContentType").GetString());
        Assert.Equal(png.Length, uploaded.GetProperty("attachmentSizeBytes").GetInt32());

        // 不传 save_path：返回 Base64 原件与元信息
        var inlineRoot = await ParseAsync(Tools.InvoiceAttachment(invoice.Id.ToString()));
        Assert.True(inlineRoot.GetProperty("ok").GetBoolean());
        var inline = inlineRoot.GetProperty("attachment");
        Assert.Equal(Convert.ToBase64String(png), inline.GetProperty("contentBase64").GetString());
        Assert.Equal("invoice.png", inline.GetProperty("fileName").GetString());
        Assert.Equal("image/png", inline.GetProperty("contentType").GetString());
        Assert.Equal(png.Length, inline.GetProperty("sizeBytes").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(inline.GetProperty("sha256").GetString()));

        // save_path：保存到本地文件，只返回元信息（不带 Base64）
        var savedPath = Path.Combine(_tempDir, "downloads", "saved.png");
        var savedRoot = await ParseAsync(Tools.InvoiceAttachment(invoice.Id.ToString(), save_path: savedPath));
        Assert.True(savedRoot.GetProperty("ok").GetBoolean());
        var saved = savedRoot.GetProperty("attachment");
        Assert.Equal(Path.GetFullPath(savedPath), saved.GetProperty("savedPath").GetString());
        Assert.False(saved.TryGetProperty("contentBase64", out _));
        Assert.Equal(png, await File.ReadAllBytesAsync(savedPath));

        // 替换为 XML（content_base64 方式）
        var xml = Encoding.UTF8.GetBytes("<EInvoice><InvoiceNumber>X1</InvoiceNumber></EInvoice>");
        var replacedRoot = await ParseAsync(Tools.UploadInvoiceAttachment(
            invoice.Id.ToString(), content_base64: Convert.ToBase64String(xml),
            file_name: "电子发票.xml", confirm: true));
        Assert.True(replacedRoot.GetProperty("ok").GetBoolean());
        var replaced = replacedRoot.GetProperty("invoice");
        Assert.Equal("电子发票.xml", replaced.GetProperty("attachmentFileName").GetString());
        Assert.Equal("application/xml", replaced.GetProperty("attachmentContentType").GetString());
        Assert.Equal(xml.Length, replaced.GetProperty("attachmentSizeBytes").GetInt32());

        // 删除原件默认 dryRun，不删除
        var delDry = await ParseAsync(Tools.DeleteInvoiceAttachment(invoice.Id.ToString()));
        Assert.True(delDry.GetProperty("ok").GetBoolean());
        Assert.True(delDry.GetProperty("dryRun").GetBoolean());
        Assert.True(delDry.GetProperty("hasAttachment").GetBoolean());
        Assert.Equal("电子发票.xml", (await Svc.GetInvoicesAsync()).Single(i => i.Id == invoice.Id).AttachmentFileName);

        // confirm=true 删除原件，发票记录保留
        var deletedRoot = await ParseAsync(Tools.DeleteInvoiceAttachment(invoice.Id.ToString(), confirm: true));
        Assert.True(deletedRoot.GetProperty("ok").GetBoolean());
        Assert.Equal(JsonValueKind.Null,
            deletedRoot.GetProperty("invoice").GetProperty("attachmentFileName").ValueKind);
        Assert.Equal("MCP-ATT-1", deletedRoot.GetProperty("invoice").GetProperty("number").GetString());

        var missing = await ParseAsync(Tools.InvoiceAttachment(invoice.Id.ToString()));
        Assert.False(missing.GetProperty("ok").GetBoolean());
        Assert.Contains("没有发票原件附件", missing.GetProperty("error").GetString());

        // 无附件时删除 dryRun 幂等提示
        var delAgain = await ParseAsync(Tools.DeleteInvoiceAttachment(invoice.Id.ToString()));
        Assert.True(delAgain.GetProperty("ok").GetBoolean());
        Assert.True(delAgain.GetProperty("dryRun").GetBoolean());
        Assert.False(delAgain.GetProperty("hasAttachment").GetBoolean());
    }

    [Fact]
    public async Task Attachment_Fetch_WithManyInvoices_IssuesOnlyTwoQueries()
    {
        var invoice = await Svc.CreateInvoiceAsync(InvoiceReq("MCP-ATT-PERF-1"));
        await Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
        {
            ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng()),
            FileName = "perf.png"
        });

        await using (var db = _host.CreateDb())
        {
            var bookId = (await db.CompanyBooks.Select(b => b.Id).FirstAsync());
            var now = DateTime.UtcNow;
            for (var i = 0; i < 1000; i++)
            {
                db.CompanyInvoices.Add(new Baihua.Data.Entities.CompanyInvoice
                {
                    BookId = bookId,
                    Direction = CompanyInvoiceDirections.Output,
                    Kind = CompanyInvoiceKinds.General,
                    Number = $"MCP-PERF-{i:0000}",
                    IssueDate = new DateTime(2026, 4, 5),
                    CounterpartyName = "批量客户",
                    AmountExclTax = 100m,
                    TaxRate = 0.13m,
                    TaxAmount = 13m,
                    TotalAmount = 113m,
                    Status = CompanyInvoiceStatuses.Valid,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            await db.SaveChangesAsync();
        }

        _host.ResetCommandCount();
        var root = await ParseAsync(Tools.InvoiceAttachment(invoice.Id.ToString()));
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("perf.png", root.GetProperty("attachment").GetProperty("fileName").GetString());
        Assert.Equal(2, _host.CommandCount);
    }

    [Fact]
    public async Task Attachment_ValidatesArgumentsFormatsAndSavePath()
    {
        var invoice = await Svc.CreateInvoiceAsync(InvoiceReq("MCP-ATT-2"));
        var pngBase64 = Convert.ToBase64String(StudioHost.TinyPng());

        var both = await ParseAsync(Tools.UploadInvoiceAttachment(
            invoice.Id.ToString(), file_path: "/tmp/a.png", content_base64: pngBase64));
        Assert.False(both.GetProperty("ok").GetBoolean());
        Assert.Contains("二选一", both.GetProperty("error").GetString());

        var neither = await ParseAsync(Tools.UploadInvoiceAttachment(invoice.Id.ToString()));
        Assert.False(neither.GetProperty("ok").GetBoolean());
        Assert.Contains("file_path", neither.GetProperty("error").GetString());

        var relativeFile = await ParseAsync(Tools.UploadInvoiceAttachment(
            invoice.Id.ToString(), file_path: "relative.png"));
        Assert.False(relativeFile.GetProperty("ok").GetBoolean());
        Assert.Contains("绝对路径", relativeFile.GetProperty("error").GetString());

        var missingFile = await ParseAsync(Tools.UploadInvoiceAttachment(
            invoice.Id.ToString(), file_path: Path.Combine(_tempDir, "missing.png")));
        Assert.False(missingFile.GetProperty("ok").GetBoolean());
        Assert.Contains("文件不存在", missingFile.GetProperty("error").GetString());

        var unsupported = await ParseAsync(Tools.UploadInvoiceAttachment(
            invoice.Id.ToString(), content_base64: Convert.ToBase64String("plain text"u8.ToArray()),
            file_name: "note.txt"));
        Assert.False(unsupported.GetProperty("ok").GetBoolean());
        Assert.Contains("仅支持发票原件格式", unsupported.GetProperty("error").GetString());

        var badBase64 = await ParseAsync(Tools.UploadInvoiceAttachment(
            invoice.Id.ToString(), content_base64: "not-base64!!!"));
        Assert.False(badBase64.GetProperty("ok").GetBoolean());
        Assert.Contains("Base64", badBase64.GetProperty("error").GetString());

        var badId = await ParseAsync(Tools.UploadInvoiceAttachment("not-a-guid", content_base64: pngBase64));
        Assert.False(badId.GetProperty("ok").GetBoolean());
        Assert.Contains("invoice_id", badId.GetProperty("error").GetString());

        var unknownInvoice = await ParseAsync(Tools.UploadInvoiceAttachment(
            Guid.NewGuid().ToString(), content_base64: pngBase64, file_name: "a.png"));
        Assert.False(unknownInvoice.GetProperty("ok").GetBoolean());
        Assert.Contains("发票不存在", unknownInvoice.GetProperty("error").GetString());

        await Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
        {
            FileName = "a.png",
            ContentBase64 = pngBase64
        });
        var relativeSave = await ParseAsync(Tools.InvoiceAttachment(
            invoice.Id.ToString(), save_path: "relative.png"));
        Assert.False(relativeSave.GetProperty("ok").GetBoolean());
        Assert.Contains("save_path", relativeSave.GetProperty("error").GetString());
        Assert.Contains("绝对路径", relativeSave.GetProperty("error").GetString());

        var dirSave = await ParseAsync(Tools.InvoiceAttachment(
            invoice.Id.ToString(), save_path: _tempDir + Path.DirectorySeparatorChar));
        Assert.False(dirSave.GetProperty("ok").GetBoolean());
        Assert.Contains("不能是目录", dirSave.GetProperty("error").GetString());

        var outsidePath = Path.Combine(
            Path.GetDirectoryName(_tempDir)!, "escape-" + Guid.NewGuid().ToString("N") + ".png");
        var outsideSave = await ParseAsync(Tools.InvoiceAttachment(
            invoice.Id.ToString(), save_path: outsidePath));
        Assert.False(outsideSave.GetProperty("ok").GetBoolean());
        Assert.Contains("百花数据目录", outsideSave.GetProperty("error").GetString());
        Assert.False(File.Exists(outsidePath));

        // 同前缀但不在 home 子树内（如 home 为 /tmp/a，/tmp/a-evil/x.png）也必须拒绝
        var siblingPath = _tempDir + "-evil" + Path.DirectorySeparatorChar + "saved.png";
        var siblingSave = await ParseAsync(Tools.InvoiceAttachment(
            invoice.Id.ToString(), save_path: siblingPath));
        Assert.False(siblingSave.GetProperty("ok").GetBoolean());
        Assert.Contains("百花数据目录", siblingSave.GetProperty("error").GetString());
        Assert.False(File.Exists(siblingPath));
    }

    [Fact]
    public async Task Conversion_SuggestionsAndConfirmFlow()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest
        {
            Name = "对公账户", Kind = CompanyAccountKinds.Bank
        });

        var suggestionInvoice = await Svc.CreateInvoiceAsync(
            InvoiceReq("MCP-CONV-1", total: 113m, date: new DateTime(2026, 4, 5)));
        var exactTx = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 113m, Date = new DateTime(2026, 4, 5),
            Category = "主营业务收入", Counterparty = "客户甲", Note = "发票 MCP-CONV-1"
        });

        var sugRoot = await ParseAsync(Tools.InvoiceTransactionSuggestions(suggestionInvoice.Id.ToString()));
        Assert.True(sugRoot.GetProperty("ok").GetBoolean());
        Assert.Equal(1, sugRoot.GetProperty("count").GetInt32());
        var sug = sugRoot.GetProperty("suggestions")[0];
        Assert.Equal(exactTx.Id, sug.GetProperty("transaction").GetProperty("id").GetGuid());
        Assert.True(sug.GetProperty("score").GetInt32() > 100);
        Assert.Contains("金额一致", sug.GetProperty("matchReason").GetString());

        var invoice = await Svc.CreateInvoiceAsync(
            InvoiceReq("MCP-CONV-2", CompanyInvoiceDirections.Input, 106m, "供应商乙"));

        // 默认 dryRun：返回将生成的流水预览，不写库
        var previewRoot = await ParseAsync(Tools.ConvertInvoiceToTransaction(
            invoice.Id.ToString(), account: "对公账户"));
        Assert.True(previewRoot.GetProperty("ok").GetBoolean());
        Assert.True(previewRoot.GetProperty("dryRun").GetBoolean());
        var preview = previewRoot.GetProperty("preview");
        Assert.Equal("expense", preview.GetProperty("type").GetString());
        Assert.Equal(106m, preview.GetProperty("amount").GetDecimal());
        Assert.StartsWith("2026-04-05", preview.GetProperty("date").GetString());
        Assert.Equal("其他支出", preview.GetProperty("category").GetString());
        Assert.Equal("供应商乙", preview.GetProperty("counterparty").GetString());
        Assert.Equal(bank.Id, preview.GetProperty("accountId").GetGuid());
        Assert.Equal("对公账户", preview.GetProperty("accountName").GetString());
        Assert.Equal("发票 MCP-CONV-2", preview.GetProperty("note").GetString());
        Assert.True(preview.GetProperty("requiresInvoice").GetBoolean());
        Assert.Single(await Svc.GetTransactionsAsync());
        Assert.Null((await Svc.GetInvoicesAsync()).Single(i => i.Id == invoice.Id).TransactionId);

        // confirm=true：真正创建流水并关联
        var convertRoot = await ParseAsync(Tools.ConvertInvoiceToTransaction(
            invoice.Id.ToString(), date: "2026-04-10", category: "云服务与软件",
            account: "对公账户", note: "自定义备注", confirm: true));
        Assert.True(convertRoot.GetProperty("ok").GetBoolean());
        var tx = convertRoot.GetProperty("transaction");
        Assert.Equal("expense", tx.GetProperty("type").GetString());
        Assert.Equal(106m, tx.GetProperty("amount").GetDecimal());
        Assert.StartsWith("2026-04-10", tx.GetProperty("date").GetString());
        Assert.Equal("云服务与软件", tx.GetProperty("category").GetString());
        Assert.Equal(bank.Id, tx.GetProperty("accountId").GetGuid());
        Assert.Equal("自定义备注", tx.GetProperty("note").GetString());
        Assert.True(tx.GetProperty("hasLinkedInvoice").GetBoolean());
        Assert.Equal(tx.GetProperty("id").GetGuid(),
            convertRoot.GetProperty("invoice").GetProperty("transactionId").GetGuid());

        var txCountBeforeDup = (await Svc.GetTransactionsAsync()).Count;
        var dup = await ParseAsync(Tools.ConvertInvoiceToTransaction(invoice.Id.ToString(), confirm: true));
        Assert.True(dup.GetProperty("ok").GetBoolean());
        Assert.True(dup.GetProperty("alreadyLinked").GetBoolean());
        Assert.Equal(tx.GetProperty("id").GetGuid(),
            dup.GetProperty("invoice").GetProperty("transactionId").GetGuid());
        Assert.Equal(txCountBeforeDup, (await Svc.GetTransactionsAsync()).Count);

        var linkedSuggestions = await ParseAsync(Tools.InvoiceTransactionSuggestions(invoice.Id.ToString()));
        Assert.True(linkedSuggestions.GetProperty("ok").GetBoolean());
        Assert.Equal(0, linkedSuggestions.GetProperty("count").GetInt32());

        // 参数与状态校验
        var another = await Svc.CreateInvoiceAsync(InvoiceReq("MCP-CONV-3", total: 50m, counterparty: "客户丙"));
        var badAccount = await ParseAsync(Tools.ConvertInvoiceToTransaction(
            another.Id.ToString(), account: "不存在"));
        Assert.False(badAccount.GetProperty("ok").GetBoolean());
        Assert.Contains("账户不存在", badAccount.GetProperty("error").GetString());
        Assert.Contains("对公账户", badAccount.GetProperty("error").GetString());

        var badDate = await ParseAsync(Tools.ConvertInvoiceToTransaction(
            another.Id.ToString(), date: "not-a-date"));
        Assert.False(badDate.GetProperty("ok").GetBoolean());
        Assert.Contains("date", badDate.GetProperty("error").GetString());

        var voidInvoice = await Svc.CreateInvoiceAsync(InvoiceReq("MCP-CONV-4"));
        var voidUpdate = InvoiceReq("MCP-CONV-4");
        voidUpdate.Status = CompanyInvoiceStatuses.Void;
        await Svc.UpdateInvoiceAsync(voidInvoice.Id, voidUpdate);
        var voidRoot = await ParseAsync(Tools.ConvertInvoiceToTransaction(
            voidInvoice.Id.ToString(), confirm: true));
        Assert.False(voidRoot.GetProperty("ok").GetBoolean());
        Assert.Contains("作废发票", voidRoot.GetProperty("error").GetString());

        var redInvoice = await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            Kind = CompanyInvoiceKinds.General,
            Number = "MCP-CONV-RED",
            IssueDate = new DateTime(2026, 4, 6),
            CounterpartyName = "客户甲",
            AmountExclTax = -100m,
            TaxRate = 0.13m
        });
        var redRoot = await ParseAsync(Tools.ConvertInvoiceToTransaction(
            redInvoice.Id.ToString(), confirm: true));
        Assert.False(redRoot.GetProperty("ok").GetBoolean());
        Assert.Contains("红冲或负数发票", redRoot.GetProperty("error").GetString());

        var unknownId = await ParseAsync(Tools.ConvertInvoiceToTransaction(Guid.NewGuid().ToString()));
        Assert.False(unknownId.GetProperty("ok").GetBoolean());
        Assert.Contains("发票不存在", unknownId.GetProperty("error").GetString());

        var badSuggestionsId = await ParseAsync(Tools.InvoiceTransactionSuggestions("bad"));
        Assert.False(badSuggestionsId.GetProperty("ok").GetBoolean());
        Assert.Contains("invoice_id", badSuggestionsId.GetProperty("error").GetString());
    }

    [Fact]
    public async Task RecognizeInvoice_ParsesXmlFromBase64AndFilePath_AndRejectsPdf()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <EInvoice>
              <EInvoiceData>
                <SellerInformation>
                  <SellerName>销售方公司</SellerName>
                  <SellerIdNum>91330100SELLER001X</SellerIdNum>
                </SellerInformation>
                <BuyerInformation>
                  <BuyerName>购买方公司</BuyerName>
                  <BuyerIdNum>91310000BUYER0001X</BuyerIdNum>
                </BuyerInformation>
                <BasicInformation>
                  <InvoiceType>增值税普通发票</InvoiceType>
                  <InvoiceNumber>MCP-OCR-001</InvoiceNumber>
                  <IssueDate>2026-04-05</IssueDate>
                </BasicInformation>
                <IssuItemInformation>
                  <ItemName>咨询服务</ItemName>
                  <TotalAmWithoutTax>100.00</TotalAmWithoutTax>
                  <TaxRate>6%</TaxRate>
                  <TotalTaxAm>6.00</TotalTaxAm>
                  <TotalTax-includedAmount>106.00</TotalTax-includedAmount>
                </IssuItemInformation>
              </EInvoiceData>
            </EInvoice>
            """;

        var base64Root = await ParseAsync(Tools.RecognizeInvoice(
            content_base64: Convert.ToBase64String(Encoding.UTF8.GetBytes(xml)),
            file_name: "电子发票.xml"));
        Assert.True(base64Root.GetProperty("ok").GetBoolean());
        var result = base64Root.GetProperty("result");
        Assert.Equal("MCP-OCR-001", result.GetProperty("number").GetString());
        Assert.Equal("购买方公司", result.GetProperty("counterpartyName").GetString());
        Assert.Equal(106m, result.GetProperty("totalAmount").GetDecimal());

        var xmlPath = Path.Combine(_tempDir, "input-invoice.xml");
        await File.WriteAllTextAsync(xmlPath, xml);
        var fileRoot = await ParseAsync(Tools.RecognizeInvoice(file_path: xmlPath, direction: "input"));
        Assert.True(fileRoot.GetProperty("ok").GetBoolean());
        Assert.Equal("销售方公司", fileRoot.GetProperty("result").GetProperty("counterpartyName").GetString());

        var upperInput = await ParseAsync(Tools.RecognizeInvoice(file_path: xmlPath, direction: " Input "));
        Assert.True(upperInput.GetProperty("ok").GetBoolean());
        Assert.Equal("销售方公司", upperInput.GetProperty("result").GetProperty("counterpartyName").GetString());

        var badDirection = await ParseAsync(Tools.RecognizeInvoice(file_path: xmlPath, direction: "进项"));
        Assert.False(badDirection.GetProperty("ok").GetBoolean());
        Assert.Contains("direction", badDirection.GetProperty("error").GetString());

        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4\nfake invoice\n").Concat(new byte[32]).ToArray();
        var pdfRoot = await ParseAsync(Tools.RecognizeInvoice(
            content_base64: Convert.ToBase64String(pdf), file_name: "invoice.pdf"));
        Assert.False(pdfRoot.GetProperty("ok").GetBoolean());
        Assert.Contains("PDF", pdfRoot.GetProperty("error").GetString());

        var both = await ParseAsync(Tools.RecognizeInvoice(file_path: xmlPath, content_base64: "QQ=="));
        Assert.False(both.GetProperty("ok").GetBoolean());
        Assert.Contains("二选一", both.GetProperty("error").GetString());

        var none = await ParseAsync(Tools.RecognizeInvoice());
        Assert.False(none.GetProperty("ok").GetBoolean());
        Assert.Contains("file_path", none.GetProperty("error").GetString());
    }
}
