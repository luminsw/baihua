using Baihua.Contracts.CompanyAccounting;
using Baihua.Family.Tests.Helpers;
using Baihua.Family.Tests.Services.Studio;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I13：发票原件附件上传/读取/替换/删除、类型与大小校验、路径安全与删除清理。</summary>
public class CompanyAccountingInvoiceAttachmentTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    private static CompanyInvoiceRequest Req(string number = "ATT-1") => new()
    {
        Direction = CompanyInvoiceDirections.Output,
        Kind = CompanyInvoiceKinds.General,
        Number = number,
        IssueDate = new DateTime(2026, 4, 5),
        CounterpartyName = "客户甲",
        AmountExclTax = 100m,
        TaxRate = 0.13m
    };

    private string BookDir(CompanyInvoiceDto invoice)
        => Path.Combine(_host.AttachmentRoot, invoice.BookId.ToString("N"));

    [Fact]
    public async Task Upload_Get_Replace_Delete_RoundTripsFileAndMetadata()
    {
        var invoice = await Svc.CreateInvoiceAsync(Req());
        var png = StudioHost.TinyPng();
        var pngHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)).ToLowerInvariant();

        var uploaded = await Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
        {
            FileName = "../evil/发票 原件.png",
            ContentBase64 = Convert.ToBase64String(png)
        });

        Assert.Equal("发票 原件.png", uploaded.AttachmentFileName);
        Assert.Equal("image/png", uploaded.AttachmentContentType);
        Assert.Equal(png.Length, uploaded.AttachmentSizeBytes);
        Assert.Equal(pngHash, uploaded.AttachmentSha256);
        Assert.NotNull(uploaded.AttachmentUploadedAt);
        Assert.True(uploaded.AttachmentUploadedAt!.Value > DateTime.UtcNow.AddMinutes(-5));

        var files = Directory.GetFiles(BookDir(invoice));
        Assert.Single(files);
        Assert.EndsWith(".png", files[0]);

        var content = await Svc.GetInvoiceAttachmentAsync(invoice.Id);
        Assert.Equal(png, content.Content);
        Assert.Equal("发票 原件.png", content.FileName);
        Assert.Equal("image/png", content.ContentType);

        // 替换为 PDF：元信息更新，旧磁盘文件被清理
        var pdf = System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\nreplacement invoice\n").Concat(new byte[32]).ToArray();
        var replaced = await Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
        {
            FileName = "replacement.pdf",
            ContentBase64 = Convert.ToBase64String(pdf)
        });
        Assert.Equal("replacement.pdf", replaced.AttachmentFileName);
        Assert.Equal("application/pdf", replaced.AttachmentContentType);
        Assert.Equal(pdf.Length, replaced.AttachmentSizeBytes);
        Assert.NotEqual(pngHash, replaced.AttachmentSha256);
        var filesAfterReplace = Directory.GetFiles(BookDir(invoice));
        Assert.Single(filesAfterReplace);
        Assert.EndsWith(".pdf", filesAfterReplace[0]);

        var pdfContent = await Svc.GetInvoiceAttachmentAsync(invoice.Id);
        Assert.Equal(pdf, pdfContent.Content);
        Assert.Equal("replacement.pdf", pdfContent.FileName);
        Assert.Equal("application/pdf", pdfContent.ContentType);

        // 删除原件：元信息清空、文件被删，发票记录保留
        var deleted = await Svc.DeleteInvoiceAttachmentAsync(invoice.Id);
        Assert.Null(deleted.AttachmentFileName);
        Assert.Null(deleted.AttachmentContentType);
        Assert.Null(deleted.AttachmentSizeBytes);
        Assert.Null(deleted.AttachmentSha256);
        Assert.Null(deleted.AttachmentUploadedAt);
        Assert.Empty(Directory.GetFiles(BookDir(invoice)));
        Assert.Equal(invoice.Number, deleted.Number);

        var missing = await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.GetInvoiceAttachmentAsync(invoice.Id));
        Assert.Contains("没有发票原件附件", missing.Message);

        // 再次删除无附件发票是幂等的
        var deletedAgain = await Svc.DeleteInvoiceAttachmentAsync(invoice.Id);
        Assert.Null(deletedAgain.AttachmentFileName);
    }

    [Fact]
    public async Task Upload_ValidatesContentFormatSizeAndInvoice()
    {
        var invoice = await Svc.CreateInvoiceAsync(Req("ATT-2"));

        var empty = await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest { ContentBase64 = "  " }));
        Assert.Contains("请先选择", empty.Message);

        var badBase64 = await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
            {
                FileName = "a.png",
                ContentBase64 = "not-base64!!!"
            }));
        Assert.Contains("Base64", badBase64.Message);

        var unsupported = await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
            {
                FileName = "note.txt",
                ContentBase64 = Convert.ToBase64String("plain text"u8.ToArray())
            }));
        Assert.Contains("仅支持发票原件格式", unsupported.Message);

        var tooLarge = await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
            {
                FileName = "huge.png",
                ContentBase64 = new string('A', (CompanyInvoiceFileTypes.MaxAttachmentBytes * 4 / 3) + 256)
            }));
        Assert.Contains("最多 20 MB", tooLarge.Message);

        var missingInvoice = await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            Svc.UploadInvoiceAttachmentAsync(Guid.NewGuid(), new CompanyInvoiceAttachmentRequest
            {
                FileName = "a.png",
                ContentBase64 = Convert.ToBase64String(StudioHost.TinyPng())
            }));
        Assert.Contains("发票不存在", missingInvoice.Message);

        var noAttachment = await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.GetInvoiceAttachmentAsync(invoice.Id));
        Assert.Contains("没有发票原件附件", noAttachment.Message);
    }

    [Fact]
    public async Task Upload_SupportsXmlAndOfdAsInvoiceAttachments()
    {
        var invoice = await Svc.CreateInvoiceAsync(Req("ATT-3"));
        var xml = System.Text.Encoding.UTF8.GetBytes("<EInvoice><InvoiceNumber>X1</InvoiceNumber></EInvoice>");
        var uploaded = await Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
        {
            FileName = "电子发票.xml",
            ContentBase64 = Convert.ToBase64String(xml)
        });
        Assert.Equal("application/xml", uploaded.AttachmentContentType);
        Assert.Equal("电子发票.xml", uploaded.AttachmentFileName);

        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("OFD.xml");
            await using var s = entry.Open();
            s.Write("<OFD/>"u8);
        }
        var ofd = ms.ToArray();
        var replaced = await Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
        {
            FileName = "电子发票.ofd",
            ContentBase64 = Convert.ToBase64String(ofd)
        });
        Assert.Equal("application/ofd", replaced.AttachmentContentType);
        Assert.Equal("电子发票.ofd", replaced.AttachmentFileName);
        var content = await Svc.GetInvoiceAttachmentAsync(invoice.Id);
        Assert.Equal(ofd, content.Content);
        Assert.Equal("application/ofd", content.ContentType);
    }

    [Fact]
    public async Task UpdateInvoice_KeepsAttachment_DeleteInvoice_RemovesFile()
    {
        var invoice = await Svc.CreateInvoiceAsync(Req("ATT-4"));
        var png = StudioHost.TinyPng();
        await Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
        {
            FileName = "orig.png",
            ContentBase64 = Convert.ToBase64String(png)
        });

        var updated = await Svc.UpdateInvoiceAsync(invoice.Id, new CompanyInvoiceRequest
        {
            Direction = invoice.Direction,
            Kind = invoice.Kind,
            Number = invoice.Number,
            IssueDate = invoice.IssueDate,
            CounterpartyName = invoice.CounterpartyName,
            AmountExclTax = invoice.AmountExclTax,
            TaxRate = invoice.TaxRate,
            TotalAmount = invoice.TotalAmount,
            Note = "仅改备注"
        });
        Assert.Equal("orig.png", updated.AttachmentFileName);
        Assert.Equal("image/png", updated.AttachmentContentType);
        Assert.Equal(png.Length, updated.AttachmentSizeBytes);
        Assert.Single(Directory.GetFiles(BookDir(invoice)));

        await Svc.DeleteInvoiceAsync(invoice.Id);
        Assert.Empty(Directory.GetFiles(BookDir(invoice)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.GetInvoiceAttachmentAsync(invoice.Id));
    }

    [Fact]
    public async Task GetAttachment_RejectsPathTraversalAndMissingFile()
    {
        var invoice = await Svc.CreateInvoiceAsync(Req("ATT-5"));
        var png = StudioHost.TinyPng();
        await Svc.UploadInvoiceAttachmentAsync(invoice.Id, new CompanyInvoiceAttachmentRequest
        {
            FileName = "orig.png",
            ContentBase64 = Convert.ToBase64String(png)
        });

        await using (var db = _host.CreateDb())
        {
            var entity = await db.CompanyInvoices.SingleAsync(i => i.Id == invoice.Id);
            entity.AttachmentStoredName = "../escape.png";
            await db.SaveChangesAsync();
        }

        var invalidPath = await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.GetInvoiceAttachmentAsync(invoice.Id));
        Assert.Contains("路径无效", invalidPath.Message);

        await using (var db = _host.CreateDb())
        {
            var entity = await db.CompanyInvoices.SingleAsync(i => i.Id == invoice.Id);
            entity.AttachmentStoredName = "missing-file.png";
            await db.SaveChangesAsync();
        }

        var missingFile = await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.GetInvoiceAttachmentAsync(invoice.Id));
        Assert.Contains("文件不存在", missingFile.Message);
    }
}
