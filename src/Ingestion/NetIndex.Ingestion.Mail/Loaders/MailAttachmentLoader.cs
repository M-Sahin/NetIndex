using System.Runtime.CompilerServices;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Mail.Documents;

namespace NetIndex.Ingestion.Mail.Loaders;

/// <summary>
/// One step of <see cref="MailAttachmentLoader.LoadAsync"/>: a document, or a part that gave none.
/// </summary>
/// <param name="Document">The message or attachment as a document; <see langword="null"/> when the part was skipped.</param>
/// <param name="Skipped">The skipped part; <see langword="null"/> when there is a document.</param>
public sealed record MailLoadResult(IDocument? Document, MailSkippedPart? Skipped);

/// <summary>
/// Turns a loaded message into one document per message and attachment, with the loaders that are registered.
/// </summary>
/// <remarks>
/// It ingests nothing: the caller decides what to do with each document. An attached message comes out as the loader
/// read it and is not loaded again, so the depth limit holds for the whole file.
/// </remarks>
public sealed class MailAttachmentLoader
{
    private readonly IDocumentLoader<PdfFormat>? _pdf;
    private readonly IDocumentLoader<DocxFormat>? _docx;
    private readonly IDocumentLoader<MarkdownFormat>? _markdown;

    /// <summary>
    /// Initializes a new instance of the <see cref="MailAttachmentLoader"/> class.
    /// </summary>
    /// <param name="pdf">The PDF loader; without one, PDF attachments are listed as <see cref="MailSkipReason.NoLoader"/>.</param>
    /// <param name="docx">The Word loader; without one, DOCX attachments are listed as <see cref="MailSkipReason.NoLoader"/>.</param>
    /// <param name="markdown">The Markdown loader; without one, Markdown attachments are listed as <see cref="MailSkipReason.NoLoader"/>.</param>
    public MailAttachmentLoader(
        IDocumentLoader<PdfFormat>? pdf = null,
        IDocumentLoader<DocxFormat>? docx = null,
        IDocumentLoader<MarkdownFormat>? markdown = null)
    {
        _pdf = pdf;
        _docx = docx;
        _markdown = markdown;
    }

    /// <summary>
    /// Yields the message, then each of its attachments as a document, then the same for each attached message. Every
    /// part that gives no document is yielded as <see cref="MailLoadResult.Skipped"/>, those the mail loader skipped included.
    /// </summary>
    /// <param name="mail">A message from <see cref="EmlDocumentLoader"/> or <see cref="MsgDocumentLoader"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The results, one at a time: an attachment is loaded when its result is asked for.</returns>
    public IAsyncEnumerable<MailLoadResult> LoadAsync(MailDocument mail, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mail);
        return LoadInternalAsync(mail, cancellationToken);
    }

    private async IAsyncEnumerable<MailLoadResult> LoadInternalAsync(
        MailDocument root,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var pending = new Stack<MailDocument>();
        pending.Push(root);
        while (pending.TryPop(out var mail))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new MailLoadResult(mail, null);

            foreach (var attachment in mail.Attachments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return await LoadAttachmentAsync(attachment, mail, cancellationToken).ConfigureAwait(false);
            }

            foreach (var skipped in mail.Skipped)
            {
                yield return new MailLoadResult(null, skipped);
            }

            for (var i = mail.AttachedMessages.Count - 1; i >= 0; i--)
            {
                pending.Push(mail.AttachedMessages[i]);
            }
        }
    }

    private async Task<MailLoadResult> LoadAttachmentAsync(MailAttachment attachment, MailDocument parent, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = attachment.OpenRead();
            var loading = attachment.Format switch
            {
                MailAttachmentFormat.Pdf => _pdf?.LoadAsync(stream, cancellationToken),
                MailAttachmentFormat.Docx => _docx?.LoadAsync(stream, cancellationToken),
                _ => _markdown?.LoadAsync(stream, cancellationToken),
            };
            if (loading is null)
            {
                return Skip(attachment, MailSkipReason.NoLoader, null);
            }

            var inner = await loading.ConfigureAwait(false);
            return new MailLoadResult(new MailAttachmentDocument(inner, attachment, parent), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NetIndexDocumentLoadException exception) when (exception.Reason == DocumentLoadFailureReason.TooLarge)
        {
            return Skip(attachment, MailSkipReason.TooLarge, exception.GetType().Name);
        }
#pragma warning disable CA1031 // Whatever a format's loader throws on a hostile attachment must not fail the message.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // The type only: a parser's message can quote the attachment's content.
            return Skip(attachment, MailSkipReason.LoadFailed, exception.GetType().Name);
        }
    }

    private static MailLoadResult Skip(MailAttachment attachment, MailSkipReason reason, string? detail)
        => new(null, new MailSkippedPart(attachment.Place, attachment.Name, attachment.ContentType, reason, detail));
}
