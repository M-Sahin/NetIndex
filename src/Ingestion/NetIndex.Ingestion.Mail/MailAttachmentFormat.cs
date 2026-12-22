namespace NetIndex.Ingestion.Mail;

/// <summary>
/// The attachment formats that NetIndex has a loader for.
/// </summary>
public enum MailAttachmentFormat
{
    /// <summary>PDF, loaded by <c>IDocumentLoader&lt;PdfFormat&gt;</c>.</summary>
    Pdf = 0,

    /// <summary>Word (<c>.docx</c>), loaded by <c>IDocumentLoader&lt;DocxFormat&gt;</c>.</summary>
    Docx = 1,

    /// <summary>Markdown, loaded by <c>IDocumentLoader&lt;MarkdownFormat&gt;</c>.</summary>
    Markdown = 2,
}
