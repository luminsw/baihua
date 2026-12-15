using System.IO.Compression;
using System.Text;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Core.Services;
using Baihua.Family.Tests.Services.Studio;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I13：XML / OFD 电子发票结构化解析（不调用视觉模型），以及 PDF 拒绝识别提示。</summary>
public class CompanyAccountingInvoiceStructuredOcrTests
{
    private const string SampleInvoiceXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <EInvoice>
          <EInvoiceData>
            <SellerInformation>
              <SellerName>杭州销售方科技有限公司</SellerName>
              <SellerIdNum>91330100SELLER001X</SellerIdNum>
            </SellerInformation>
            <BuyerInformation>
              <BuyerName>上海购买方有限公司</BuyerName>
              <BuyerIdNum>91310000BUYER0001X</BuyerIdNum>
            </BuyerInformation>
            <BasicInformation>
              <InvoiceType>增值税专用发票</InvoiceType>
              <InvoiceNumber>26330000000012345678</InvoiceNumber>
              <InvoiceCode>033002600111</InvoiceCode>
              <IssueDate>2026-04-05</IssueDate>
            </BasicInformation>
            <IssuItemInformation>
              <ItemName>技术服务费</ItemName>
              <TotalAmWithoutTax>1000.00</TotalAmWithoutTax>
              <TaxRate>6%</TaxRate>
              <TotalTaxAm>60.00</TotalTaxAm>
              <TotalTax-includedAmount>1060.00</TotalTax-includedAmount>
            </IssuItemInformation>
          </EInvoiceData>
        </EInvoice>
        """;

    private static (CompanyInvoiceOcrService Service, StubHttpHandler Handler) CreateService()
    {
        var options = new ComfyStudioOptions { MlxVisionUrl = "" };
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

    [Fact]
    public async Task Recognize_Xml_ParsesStructuredFieldsByDirection()
    {
        var (svc, handler) = CreateService();
        var xml = Encoding.UTF8.GetBytes(SampleInvoiceXml);

        var output = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            FileName = "电子发票.xml",
            ContentBase64 = Convert.ToBase64String(xml)
        });

        Assert.Equal(CompanyInvoiceDirections.Output, output.Direction);
        Assert.Equal(CompanyInvoiceKinds.Special, output.Kind);
        Assert.True(output.KindRecognized);
        Assert.Equal("26330000000012345678", output.Number);
        Assert.Equal("033002600111", output.InvoiceCode);
        Assert.Equal(new DateTime(2026, 4, 5), output.IssueDate);
        Assert.Equal("杭州销售方科技有限公司", output.SellerName);
        Assert.Equal("91330100SELLER001X", output.SellerTaxNo);
        Assert.Equal("上海购买方有限公司", output.BuyerName);
        Assert.Equal("91310000BUYER0001X", output.BuyerTaxNo);
        Assert.Equal("上海购买方有限公司", output.CounterpartyName);
        Assert.Equal("91310000BUYER0001X", output.CounterpartyTaxNo);
        Assert.Equal("技术服务费", output.ItemName);
        Assert.Equal(1000.00m, output.AmountExclTax);
        Assert.Equal(0.06m, output.TaxRate);
        Assert.Equal(60.00m, output.TaxAmount);
        Assert.Equal(1060.00m, output.TotalAmount);
        Assert.Contains("增值税专用发票", output.RawText);

        // 进项票：对方为销售方
        var input = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            Direction = CompanyInvoiceDirections.Input,
            FileName = "input.bin", // 无 .xml 扩展名，凭文件内容识别
            ContentBase64 = Convert.ToBase64String(xml)
        });
        Assert.Equal(CompanyInvoiceDirections.Input, input.Direction);
        Assert.Equal("杭州销售方科技有限公司", input.CounterpartyName);
        Assert.Equal("91330100SELLER001X", input.CounterpartyTaxNo);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Recognize_Ofd_ZipWithInvoiceXml_ParsesFields()
    {
        var (svc, handler) = CreateService();
        var ofd = BuildZip(("OFD.xml", "<OFD><DocRoot>Doc_0</DocRoot></OFD>"),
            ("Doc_0/Attach/Invoice.xml", SampleInvoiceXml));

        var result = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            FileName = "invoice.ofd",
            ContentBase64 = Convert.ToBase64String(ofd)
        });

        Assert.Equal("26330000000012345678", result.Number);
        Assert.Equal("上海购买方有限公司", result.CounterpartyName);
        Assert.Equal(1060.00m, result.TotalAmount);
        Assert.Equal(CompanyInvoiceKinds.Special, result.Kind);
        Assert.Equal(new DateTime(2026, 4, 5), result.IssueDate);

        // 没有 .ofd 扩展名但压缩包内含 OFD.xml，同样按 OFD 识别
        var detectedByContent = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            FileName = "renamed.dat",
            ContentBase64 = Convert.ToBase64String(ofd)
        });
        Assert.Equal("26330000000012345678", detectedByContent.Number);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Recognize_Pdf_RejectsWithGuidanceWithoutCallingVision()
    {
        var (svc, handler) = CreateService();
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4\nfake invoice\n").Concat(new byte[16]).ToArray();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                FileName = "invoice.pdf",
                ContentBase64 = Convert.ToBase64String(pdf)
            }));

        Assert.Contains("PDF 不支持自动识别", ex.Message);
        Assert.Contains("可保存为发票原件", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Recognize_InvalidXmlAndOfd_ReportReadableErrors()
    {
        var (svc, handler) = CreateService();

        var badXml = await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                FileName = "broken.xml",
                ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("<EInvoice><unclosed>"))
            }));
        Assert.Contains("无法解析", badXml.Message);

        var badZip = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                FileName = "broken.ofd",
                ContentBase64 = Convert.ToBase64String("PK\u0003\u0004garbage"u8.ToArray())
            }));
        Assert.Contains("OFD", badZip.Message);

        var emptyOfd = BuildZip(("OFD.xml", "<OFD/>"));
        var noFields = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                FileName = "empty.ofd",
                ContentBase64 = Convert.ToBase64String(emptyOfd)
            }));
        Assert.Contains("未能从 OFD 文件中解析出发票字段", noFields.Message);

        Assert.Empty(handler.Requests);
    }


    [Fact]
    public async Task Recognize_Accepts10MbXmlAndOfd()
    {
        var (svc, handler) = CreateService();
        var padding = new string(' ', 10 * 1024 * 1024);

        var paddedXml = SampleInvoiceXml.Replace("</EInvoice>", padding + "</EInvoice>");
        var xmlBytes = Encoding.UTF8.GetBytes(paddedXml);
        Assert.True(xmlBytes.Length > CompanyInvoiceOcrService.MaxImageBytes);
        var xmlResult = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            FileName = "large.xml",
            ContentBase64 = Convert.ToBase64String(xmlBytes)
        });
        Assert.Equal("26330000000012345678", xmlResult.Number);
        Assert.Equal(1060.00m, xmlResult.TotalAmount);

        var ofd = BuildZip(CompressionLevel.Optimal,
            ("OFD.xml", "<OFD><DocRoot>Doc_0</DocRoot></OFD>"),
            ("Doc_0/Attach/Invoice.xml", paddedXml));
        var ofdResult = await svc.RecognizeAsync(new CompanyInvoiceOcrRequest
        {
            Direction = CompanyInvoiceDirections.Input,
            FileName = "large.ofd",
            ContentBase64 = Convert.ToBase64String(ofd)
        });
        Assert.Equal("26330000000012345678", ofdResult.Number);
        Assert.Equal("杭州销售方科技有限公司", ofdResult.CounterpartyName);
        Assert.Equal(1060.00m, ofdResult.TotalAmount);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Recognize_Ofd_ForgedZipLengthCannotBypassDecompressionCap()
    {
        var (svc, handler) = CreateService();
        var bomb = new string(' ', 25 * 1024 * 1024);
        var ofd = BuildZip(CompressionLevel.Optimal,
            ("OFD.xml", "<OFD><DocRoot>Doc_0</DocRoot></OFD>"),
            ("Doc_0/Attach/Invoice.xml", bomb));
        var forged = ForgeZipEntryUncompressedSize(ofd, "Doc_0/Attach/Invoice.xml", 100);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                Direction = CompanyInvoiceDirections.Output,
                FileName = "forged.ofd",
                ContentBase64 = Convert.ToBase64String(forged)
            }));
        Assert.Contains("未能从 OFD 文件中解析出发票字段", ex.Message);
        Assert.Empty(handler.Requests);
    }

    private static byte[] BuildZip(params (string Name, string Content)[] entries)
        => BuildZip(CompressionLevel.Optimal, entries);

    private static byte[] BuildZip(CompressionLevel level, params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name, level);
                using var stream = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes);
            }
        }
        return ms.ToArray();
    }

    private static byte[] ForgeZipEntryUncompressedSize(byte[] zip, string entryName, uint fakeSize)
    {
        var patched = (byte[])zip.Clone();
        var fake = BitConverter.GetBytes(fakeSize);

        // 本地文件头：PK\x03\x04，未压缩大小在偏移 22
        for (var i = 0; i <= patched.Length - 30; i++)
        {
            if (patched[i] != 0x50 || patched[i + 1] != 0x4B || patched[i + 2] != 0x03 || patched[i + 3] != 0x04)
                continue;
            var nameLen = BitConverter.ToUInt16(patched, i + 26);
            if (i + 30 + nameLen > patched.Length) continue;
            var name = Encoding.UTF8.GetString(patched, i + 30, nameLen);
            if (name == entryName) fake.CopyTo(patched, i + 22);
        }

        // 中央目录项：PK\x01\x02，未压缩大小在偏移 24
        for (var i = 0; i <= patched.Length - 46; i++)
        {
            if (patched[i] != 0x50 || patched[i + 1] != 0x4B || patched[i + 2] != 0x01 || patched[i + 3] != 0x02)
                continue;
            var nameLen = BitConverter.ToUInt16(patched, i + 28);
            var extraLen = BitConverter.ToUInt16(patched, i + 30);
            var commentLen = BitConverter.ToUInt16(patched, i + 32);
            if (i + 46 + nameLen > patched.Length) continue;
            var name = Encoding.UTF8.GetString(patched, i + 46, nameLen);
            if (name == entryName) fake.CopyTo(patched, i + 24);
            i += 45 + nameLen + extraLen + commentLen;
        }
        return patched;
    }
}
