namespace Baihua.Contracts.CompanyAccounting;

/// <summary>公司记账附件的磁盘布局（服务读写与全量备份/恢复共用）。</summary>
public static class CompanyAccountingStorage
{
    public static string AttachmentsRelativePath => Path.Combine("company-accounting", "attachments");

    public static string AttachmentsRoot => Path.Combine(BaihuaPaths.Home, "company-accounting", "attachments");

    public static string GetBookDirectory(string attachmentRoot, Guid bookId)
        => Path.Combine(attachmentRoot, bookId.ToString("N"));

    public static bool IsValidStoredName(string? storedName)
    {
        if (string.IsNullOrWhiteSpace(storedName) || storedName.Contains('/') || storedName.Contains('\\')
            || storedName.Contains("..") || storedName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        return true;
    }

    public static string? ResolveAttachmentPath(string attachmentRoot, Guid bookId, string? storedName)
    {
        if (!IsValidStoredName(storedName)) return null;
        var dir = Path.GetFullPath(GetBookDirectory(attachmentRoot, bookId));
        var full = Path.GetFullPath(Path.Combine(dir, storedName!));
        return full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }
}
