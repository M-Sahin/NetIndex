namespace NetIndex.Ingestion.Mail;

/// <summary>
/// A part of a message that was not turned into a document, and why.
/// </summary>
/// <param name="Place">Where the part is in the message, for example <c>"2"</c> or <c>"3/1"</c>.</param>
/// <param name="Name">The part's cleaned file name, or <c>"unnamed"</c>. Data from the sender, never a path to use.</param>
/// <param name="ContentType">The type the sender declared, when there is one. It may be wrong.</param>
/// <param name="Reason">Why the part was skipped.</param>
/// <param name="Detail">More about the reason, when there is more to say; <see langword="null"/> otherwise.</param>
public sealed record MailSkippedPart(
    string Place,
    string Name,
    string? ContentType,
    MailSkipReason Reason,
    string? Detail = null)
{
    /// <summary>Gets the reason as stable text, for example <c>too-deep</c>.</summary>
    public string ReasonCode => Reason switch
    {
        MailSkipReason.TooDeep => "too-deep",
        MailSkipReason.Limit => "limit",
        MailSkipReason.TooLarge => "too-large",
        MailSkipReason.External => "external",
        MailSkipReason.Encrypted => "encrypted",
        MailSkipReason.Malformed => "malformed",
        MailSkipReason.UnsupportedCharset => "unsupported-charset",
        MailSkipReason.NoLoader => "no-loader",
        MailSkipReason.LoadFailed => "load-failed",
        _ => "unsupported",
    };
}
