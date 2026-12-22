using NetIndex.Core.Abstractions;

namespace NetIndex.Ingestion.Mail.Documents;

/// <summary>
/// One message: its text, its fields, and what is attached to it.
/// </summary>
/// <remarks>
/// <see cref="Content"/> is the subject line, an empty line, and the body text. It holds no names or addresses of its own;
/// those are in the metadata. It can be empty, for example for an encrypted message without a subject, and the
/// pipeline rejects an empty document.
/// </remarks>
public sealed class MailDocument : IDocument<MailMetadata>
{
    internal MailDocument(
        string id,
        string content,
        MailMetadata typedMetadata,
        IReadOnlyDictionary<string, string> metadata,
        Uri? sourceUri,
        string? place,
        string? parentDocumentId,
        IReadOnlyList<MailAttachment> attachments,
        IReadOnlyList<MailDocument> attachedMessages,
        IReadOnlyList<MailSkippedPart> skipped,
        int inlineImageCount)
    {
        Id = id;
        Content = content;
        TypedMetadata = typedMetadata;
        Metadata = metadata;
        SourceUri = sourceUri;
        Place = place;
        ParentDocumentId = parentDocumentId;
        Attachments = attachments;
        AttachedMessages = attachedMessages;
        Skipped = skipped;
        InlineImageCount = inlineImageCount;
    }

    /// <inheritdoc />
    public string Id { get; }

    /// <inheritdoc />
    public string Content { get; }

    /// <summary>Gets the message's fields. Never <see langword="null"/>.</summary>
    public MailMetadata TypedMetadata { get; }

    /// <summary>Gets the fields as text, under the keys of <see cref="MailMetadataKeys"/>, and <c>file_name</c>.</summary>
    /// <remarks>It holds names and mail addresses. Whatever copies it, copies those.</remarks>
    public IReadOnlyDictionary<string, string> Metadata { get; }

    /// <inheritdoc />
    public Uri? SourceUri { get; }

    /// <summary>
    /// Gets the name of the file, or the name under which this message is attached: the last segment, cleaned.
    /// <see langword="null"/> when there is none.
    /// </summary>
    public string? Name { get; internal init; }

    /// <summary>Gets the media type that the sender declared for an attached message; <see langword="null"/> for the file itself.</summary>
    public string? ContentType { get; internal init; }

    /// <summary>Gets where this message is attached, for example <c>"3"</c>; <see langword="null"/> for the file itself.</summary>
    public string? Place { get; }

    /// <summary>Gets the id of the message this one is attached to; <see langword="null"/> for the file itself.</summary>
    public string? ParentDocumentId { get; }

    /// <summary>Gets this message's own attachments that NetIndex has a loader for, in order. They have not been loaded.</summary>
    public IReadOnlyList<MailAttachment> Attachments { get; }

    /// <summary>Gets the messages attached to this one, already read, in order.</summary>
    public IReadOnlyList<MailDocument> AttachedMessages { get; }

    /// <summary>Gets this message's own parts that were skipped, in order. An attached message has its own list.</summary>
    public IReadOnlyList<MailSkippedPart> Skipped { get; }

    /// <summary>Gets how many pictures are part of the body. They are counted here and listed nowhere.</summary>
    public int InlineImageCount { get; }

    MailMetadata? IDocument<MailMetadata>.TypedMetadata => TypedMetadata;

    IReadOnlyDictionary<string, string>? IDocument.Metadata => Metadata;
}
