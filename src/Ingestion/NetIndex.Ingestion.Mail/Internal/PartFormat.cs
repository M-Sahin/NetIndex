namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>What an attachment is, from its declared type or else its name.</summary>
internal static class PartFormat
{
    private const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    public static MailAttachmentFormat? Find(string? contentType, string name)
        => contentType?.ToLowerInvariant() switch
        {
            "application/pdf" or "application/x-pdf" => MailAttachmentFormat.Pdf,
            Docx => MailAttachmentFormat.Docx,
            "text/markdown" or "text/x-markdown" => MailAttachmentFormat.Markdown,

            // The other half of a file from a Mac: what the Finder keeps about it, under the same name.
            "application/applefile" => null,
            _ when HasExtension(name, ".pdf") => MailAttachmentFormat.Pdf,
            _ when HasExtension(name, ".docx") => MailAttachmentFormat.Docx,
            _ when HasExtension(name, ".md") || HasExtension(name, ".markdown") => MailAttachmentFormat.Markdown,
            _ => null,
        };

    public static bool IsMailFile(string? contentType, string name)
        => contentType?.ToLowerInvariant() is "message/rfc822" or "message/global" or "application/vnd.ms-outlook"
            || HasExtension(name, ".eml") || HasExtension(name, ".msg");

    /// <summary>Which reader a mail file needs, from its first bytes.</summary>
    public static MailFileKind KindOf(ReadOnlySpan<byte> file)
        => file.StartsWith(CompoundFileGuard.Signature) ? MailFileKind.Msg : MailFileKind.Eml;

    private static bool HasExtension(string name, string extension) => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
}
