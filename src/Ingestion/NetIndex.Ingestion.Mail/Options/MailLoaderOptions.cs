using NetIndex.Core.Abstractions;

namespace NetIndex.Ingestion.Mail.Options;

/// <summary>
/// Limits and choices for <see cref="Loaders.EmlDocumentLoader"/> and <see cref="Loaders.MsgDocumentLoader"/>.
/// </summary>
/// <remarks>
/// Every limit is a bound on what one hostile file can cost. A value outside its range fails when the loader is
/// constructed, with <see cref="NetIndexConfigurationException"/>.
/// </remarks>
public sealed class MailLoaderOptions
{
    /// <summary>
    /// Maximum size of one mail file, in bytes. A larger file fails with
    /// <see cref="DocumentLoadFailureReason.TooLarge"/>. Default is 100 MiB.
    /// </summary>
    public long MaxFileSizeBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>
    /// How many levels of messages are read, the file itself included. A deeper message is skipped with
    /// <see cref="MailSkipReason.TooDeep"/>. Default is 5, range 1 to 20.
    /// </summary>
    public int MaxMessageDepth { get; set; } = 5;

    /// <summary>
    /// How deep multipart containers may nest, counted from the file down through attached messages. A deeper file fails
    /// with <see cref="DocumentLoadFailureReason.Malformed"/>; an attached mail file that goes deeper is skipped. Default is 32, range 1 to 200.
    /// </summary>
    public int MaxMimeDepth { get; set; } = 32;

    /// <summary>
    /// How many attachments and attached messages are read from one file, over all levels. The rest are skipped with
    /// <see cref="MailSkipReason.Limit"/>. Default is 500.
    /// </summary>
    public int MaxAttachments { get; set; } = 500;

    /// <summary>
    /// Maximum size of one attachment, in decoded bytes. A larger one is skipped with
    /// <see cref="MailSkipReason.TooLarge"/>. Default is 100 MiB. A message that is attached as it is, not as an encoded
    /// file, has no size of its own: the limit holds for what is attached to it.
    /// </summary>
    public long MaxAttachmentSizeBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>
    /// Maximum length of one message's body text, in characters. A longer body is cut there and flagged
    /// <see cref="MailFlags.Truncated"/>. Default is 2,000,000.
    /// </summary>
    public int MaxBodyCharacters { get; set; } = 2_000_000;

    /// <summary>
    /// Whether the content starts with the subject line. Default is <see langword="true"/>.
    /// The subject is in the metadata either way.
    /// </summary>
    public bool IncludeSubjectInContent { get; set; } = true;

    /// <summary>
    /// Called for each file or sub-folder that <see cref="IDocumentLoader{TFormat}.LoadDirectoryAsync"/> could not read,
    /// with its path and the error. The directory load then goes on with the next one. Without a callback it is left out
    /// silently, so set one when the caller has to know.
    /// </summary>
    public Action<string, Exception>? OnDirectoryFileFailed { get; set; }

    internal void Validate()
    {
        Require(MaxFileSizeBytes is >= 1 and <= 2_000_000_000, nameof(MaxFileSizeBytes), "between 1 and 2,000,000,000");
        Require(MaxMessageDepth is >= 1 and <= 20, nameof(MaxMessageDepth), "between 1 and 20");
        Require(MaxMimeDepth is >= 1 and <= 200, nameof(MaxMimeDepth), "between 1 and 200");
        Require(MaxAttachments >= 0, nameof(MaxAttachments), "0 or more");
        Require(MaxAttachmentSizeBytes is >= 0 and <= 2_000_000_000, nameof(MaxAttachmentSizeBytes), "between 0 and 2,000,000,000");
        Require(MaxBodyCharacters is >= 0 and <= 100_000_000, nameof(MaxBodyCharacters), "between 0 and 100,000,000");
    }

    private static void Require(bool valid, string name, string range)
    {
        if (!valid)
        {
            throw new NetIndexConfigurationException($"{nameof(MailLoaderOptions)}.{name} must be {range}.");
        }
    }
}
