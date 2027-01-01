namespace NetIndex.Ingestion.Mail;

/// <summary>
/// Why a part of a message was not turned into a document. <see cref="MailSkippedPart.ReasonCode"/> has the same as text.
/// </summary>
public enum MailSkipReason
{
    /// <summary><c>unsupported</c>: no loader exists for this kind of part.</summary>
    Unsupported = 0,

    /// <summary><c>too-deep</c>: a message nested deeper than the limit.</summary>
    TooDeep = 1,

    /// <summary><c>limit</c>: the file holds more attachments than the limit.</summary>
    Limit = 2,

    /// <summary><c>too-large</c>: the attachment is larger than the limit, or its loader refused it because it unpacks to too much.</summary>
    TooLarge = 3,

    /// <summary><c>external</c>: the content is not in the message, only a reference to it. The reference was not followed.</summary>
    External = 4,

    /// <summary><c>encrypted</c>: the part holds encrypted content.</summary>
    Encrypted = 5,

    /// <summary><c>malformed</c>: an attached message, or an attachment, that cannot be read.</summary>
    Malformed = 6,

    /// <summary><c>unsupported-charset</c>: an attached message in a character set that .NET does not know.</summary>
    UnsupportedCharset = 7,

    /// <summary><c>no-loader</c>: the format is known, but no loader for it is registered.</summary>
    NoLoader = 8,

    /// <summary><c>load-failed</c>: the registered loader failed on the attachment.</summary>
    LoadFailed = 9,
}
