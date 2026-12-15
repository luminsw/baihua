using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>公司记账：发票原件附件存储（磁盘文件 + 数据库元信息）。</summary>
public partial class CompanyAccountingService
{
    public sealed record CompanyInvoiceAttachmentContent(byte[] Content, string FileName, string ContentType);

    public sealed record CompanyInvoiceAttachmentStreamContent(Stream Content, string FileName, string ContentType);

    public async Task<CompanyInvoiceDto> UploadInvoiceAttachmentAsync(
        Guid invoiceId, CompanyInvoiceAttachmentRequest req, CancellationToken ct = default)
    {
        var bytes = DecodeAttachmentContent(req.ContentBase64);
        var fileInfo = CompanyInvoiceFileTypes.DetectAttachment(bytes, req.FileName);
        var displayName = CompanyInvoiceFileTypes.SanitizeFileName(req.FileName, fileInfo.Extension);
        var sha256 = CompanyInvoiceFileTypes.ComputeSha256Hex(bytes);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyInvoices
            .FirstOrDefaultAsync(i => i.Id == invoiceId && i.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("发票不存在");

        var oldStoredName = entity.AttachmentStoredName;
        var dir = GetBookAttachmentDirectory(book.Id);
        Directory.CreateDirectory(dir);
        var storedName = $"{entity.Id:N}-{Guid.NewGuid():N}{fileInfo.Extension}";
        var targetPath = Path.Combine(dir, storedName);
        var tempPath = targetPath + ".tmp";
        await File.WriteAllBytesAsync(tempPath, bytes, ct);
        try
        {
            File.Move(tempPath, targetPath);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }

        var now = DateTime.UtcNow;
        entity.AttachmentFileName = displayName;
        entity.AttachmentContentType = fileInfo.ContentType;
        entity.AttachmentSizeBytes = bytes.Length;
        entity.AttachmentSha256 = sha256;
        entity.AttachmentStoredName = storedName;
        entity.AttachmentUploadedAt = now;
        entity.UpdatedAt = now;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            TryDeleteFile(targetPath);
            throw;
        }

        if (!string.IsNullOrEmpty(oldStoredName) && oldStoredName != storedName)
            DeleteAttachmentFile(book.Id, oldStoredName);

        var dtos = await MapInvoicesAsync(db, book.Id, [entity], ct);
        return dtos[0];
    }

    public async Task<CompanyInvoiceAttachmentContent> GetInvoiceAttachmentAsync(
        Guid invoiceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyInvoices.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == invoiceId && i.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("发票不存在");
        if (string.IsNullOrEmpty(entity.AttachmentStoredName) || string.IsNullOrEmpty(entity.AttachmentFileName))
            throw new KeyNotFoundException("该发票没有发票原件附件");

        var path = ResolveAttachmentPath(book.Id, entity.AttachmentStoredName)
            ?? throw new KeyNotFoundException("发票原件文件路径无效");
        if (!File.Exists(path))
            throw new KeyNotFoundException("发票原件文件不存在（可能已被移动或清理）");

        byte[] content;
        try
        {
            content = await File.ReadAllBytesAsync(path, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new KeyNotFoundException("发票原件文件不存在（可能已被移动或清理）", ex);
        }

        return new CompanyInvoiceAttachmentContent(
            content, entity.AttachmentFileName, entity.AttachmentContentType ?? "application/octet-stream");
    }

    public async Task<CompanyInvoiceAttachmentStreamContent> OpenInvoiceAttachmentStreamAsync(
        Guid invoiceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyInvoices.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == invoiceId && i.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("发票不存在");
        if (string.IsNullOrEmpty(entity.AttachmentStoredName) || string.IsNullOrEmpty(entity.AttachmentFileName))
            throw new KeyNotFoundException("该发票没有发票原件附件");

        var path = ResolveAttachmentPath(book.Id, entity.AttachmentStoredName)
            ?? throw new KeyNotFoundException("发票原件文件路径无效");
        if (!File.Exists(path))
            throw new KeyNotFoundException("发票原件文件不存在（可能已被移动或清理）");

        FileStream stream;
        try
        {
            stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new KeyNotFoundException("发票原件文件不存在（可能已被移动或清理）", ex);
        }

        return new CompanyInvoiceAttachmentStreamContent(
            stream, entity.AttachmentFileName, entity.AttachmentContentType ?? "application/octet-stream");
    }

    public async Task<CompanyInvoiceDto> DeleteInvoiceAttachmentAsync(Guid invoiceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyInvoices
            .FirstOrDefaultAsync(i => i.Id == invoiceId && i.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("发票不存在");

        var oldStoredName = entity.AttachmentStoredName;
        if (oldStoredName != null)
        {
            entity.AttachmentFileName = null;
            entity.AttachmentContentType = null;
            entity.AttachmentSizeBytes = null;
            entity.AttachmentSha256 = null;
            entity.AttachmentStoredName = null;
            entity.AttachmentUploadedAt = null;
            entity.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            DeleteAttachmentFile(book.Id, oldStoredName);
        }

        var dtos = await MapInvoicesAsync(db, book.Id, [entity], ct);
        return dtos[0];
    }

    private static byte[] DecodeAttachmentContent(string? contentBase64)
    {
        if (string.IsNullOrWhiteSpace(contentBase64))
            throw new ArgumentException("请先选择发票原件文件");
        var trimmed = contentBase64.Trim();
        if (trimmed.Length > (CompanyInvoiceFileTypes.MaxAttachmentBytes * 4 / 3) + 128)
            throw new ArgumentException("发票原件过大（最多 20 MB）");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(trimmed);
        }
        catch (FormatException)
        {
            throw new ArgumentException("文件内容不是有效的 Base64 编码");
        }
        if (bytes.Length == 0)
            throw new ArgumentException("发票原件为空");
        if (bytes.Length > CompanyInvoiceFileTypes.MaxAttachmentBytes)
            throw new ArgumentException("发票原件过大（最多 20 MB）");
        return bytes;
    }

    private string GetBookAttachmentDirectory(Guid bookId)
        => CompanyAccountingStorage.GetBookDirectory(_attachmentRoot, bookId);

    private string? ResolveAttachmentPath(Guid bookId, string storedName)
        => CompanyAccountingStorage.ResolveAttachmentPath(_attachmentRoot, bookId, storedName);

    private void DeleteAttachmentFile(Guid bookId, string? storedName)
    {
        var path = ResolveAttachmentPath(bookId, storedName ?? "");
        if (path != null) TryDeleteFile(path);
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除公司记账附件文件失败：{Path}", path);
        }
    }
}
