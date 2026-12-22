using NetIndex.Core.Abstractions;

namespace NetIndex.Ingestion.Mail.Documents;

/// <summary>
/// An attachment that a registered loader turned into a document, with where it came from.
/// </summary>
/// <remarks>
/// <see cref="Id"/>, <see cref="Content"/> and the metadata are those of <see cref="Inner"/>. Added to the metadata are
/// <c>file_name</c> and the parent keys of <see cref="MailMetadataKeys"/>.
/// </remarks>
public sealed class MailAttachmentDocument : IDocument
{
    internal MailAttachmentDocument(IDocument inner, MailAttachment attachment, MailDocument parent)
    {
        Inner = inner;
        Attachment = attachment;
        ParentDocumentId = parent.Id;
        ParentMessageId = parent.TypedMetadata.MessageId;
        SourceUri = parent.SourceUri;

        var metadata = inner.Metadata is null ? [] : new Dictionary<string, string>(inner.Metadata);
        metadata["file_name"] = attachment.Name;
        metadata[MailMetadataKeys.ParentDocumentId] = ParentDocumentId;
        metadata[MailMetadataKeys.Place] = attachment.Place;
        if (ParentMessageId is not null)
        {
            metadata[MailMetadataKeys.ParentMessageId] = ParentMessageId;
        }
        else
        {
            metadata.Remove(MailMetadataKeys.ParentMessageId);
        }

        Metadata = metadata;
    }

    /// <summary>Gets the document as the format's own loader returned it.</summary>
    public IDocument Inner { get; }

    /// <summary>Gets the attachment this document was loaded from.</summary>
    public MailAttachment Attachment { get; }

    /// <summary>Gets the id of the message the attachment is in.</summary>
    public string ParentDocumentId { get; }

    /// <summary>Gets the message id of the message the attachment is in, when it has one.</summary>
    public string? ParentMessageId { get; }

    /// <inheritdoc />
    public string Id => Inner.Id;

    /// <inheritdoc />
    public string Content => Inner.Content;

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string>? Metadata { get; }

    /// <summary>Gets the URI of the mail file; <see langword="null"/> when that was loaded from a bare stream.</summary>
    public Uri? SourceUri { get; }
}
