namespace NetIndex.Ingestion.Mail;

/// <summary>
/// The fields of a message. The same values are in <see cref="Core.Abstractions.IDocument.Metadata"/>, as text, under
/// the keys of <see cref="MailMetadataKeys"/>.
/// </summary>
/// <remarks>
/// Blind-copy recipients are never read: a reader of the message never saw them. A value that is missing from the
/// message, or that cannot be read, is <see langword="null"/>. Nothing here is verified; a sender can write any value.
/// </remarks>
public sealed record MailMetadata
{
    /// <summary>Gets the subject, on one line.</summary>
    public string? Subject { get; init; }

    /// <summary>Gets the author of the message (<c>From</c>, or <c>Sender</c> when there is no <c>From</c>).</summary>
    public MailParticipant? Sender { get; init; }

    /// <summary>Gets the recipients in <c>To</c>.</summary>
    public IReadOnlyList<MailParticipant> To { get; init; } = [];

    /// <summary>Gets the recipients in <c>Cc</c>.</summary>
    public IReadOnlyList<MailParticipant> Cc { get; init; } = [];

    /// <summary>Gets when the message was sent.</summary>
    public DateTimeOffset? SentAt { get; init; }

    /// <summary>Gets the message id, without angle brackets.</summary>
    public string? MessageId { get; init; }

    /// <summary>Gets the id of the message this one answers, without angle brackets.</summary>
    public string? InReplyTo { get; init; }

    /// <summary>Gets what to know about completeness and protection.</summary>
    public MailFlags Flags { get; init; }
}
