namespace NetIndex.Ingestion.Mail;

/// <summary>
/// The keys of a mail document's flat metadata. A key is absent when there is no value.
/// </summary>
public static class MailMetadataKeys
{
    /// <summary>The subject.</summary>
    public const string Subject = "mail_subject";

    /// <summary>The author, as <c>Name &lt;address&gt;</c>.</summary>
    public const string Sender = "mail_from";

    /// <summary>The <c>To</c> recipients, joined by <c>"; "</c>.</summary>
    public const string To = "mail_to";

    /// <summary>The <c>Cc</c> recipients, joined by <c>"; "</c>.</summary>
    public const string Cc = "mail_cc";

    /// <summary>When the message was sent, in UTC, as <c>yyyy-MM-ddTHH:mm:ssZ</c>.</summary>
    public const string SentAt = "mail_sent_at";

    /// <summary>The message id, without angle brackets.</summary>
    public const string MessageId = "mail_message_id";

    /// <summary>The id of the message this one answers, without angle brackets.</summary>
    public const string InReplyTo = "mail_in_reply_to";

    /// <summary>The set <see cref="MailFlags"/> as lower-case names joined by commas, for example <c>signed,truncated</c>.</summary>
    public const string Flags = "mail_flags";

    /// <summary>On an attachment or attached message: the document id of the message it is in.</summary>
    public const string ParentDocumentId = "mail_parent_document_id";

    /// <summary>On an attachment or attached message: the message id of the message it is in, when that has one.</summary>
    public const string ParentMessageId = "mail_parent_message_id";

    /// <summary>On an attachment or attached message: its place in the file, for example <c>3/1</c>.</summary>
    public const string Place = "mail_place";
}
