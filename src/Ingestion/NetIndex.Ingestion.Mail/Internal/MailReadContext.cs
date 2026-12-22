using MimeKit;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Mail.Options;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>
/// What is shared by all messages of one file: the limits, and how much of each is used up. One hostile file gets one
/// budget, however it is nested.
/// </summary>
internal sealed class MailReadContext(MailLoaderOptions options, Uri? sourceUri, string? fileName, CancellationToken cancellationToken)
{
    /// <summary>Parts, attachments and recipients that one file may hold; each costs memory before it can be looked at.</summary>
    public const int MaxEntities = 50_000;

    /// <summary>Header lines that one file may hold.</summary>
    public const int MaxHeaders = 250_000;

    /// <summary>
    /// Bytes of headers that one file may hold.
    /// </summary>
    public const int MaxHeaderBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Bytes of headers with addresses that one file may hold. A list of short addresses takes a hundred times its size
    /// once it is parsed.
    /// </summary>
    public const int MaxAddressBytes = 4 * 1024 * 1024;

    private int _entities;
    private int _headers;
    private long _headerBytes;
    private long _addressBytes;
    private int _attachments;
    private long _attachedFileBytes;
    private long _bodyCharacters;
    private long _unpackedBytes;

    public MailLoaderOptions Options { get; } = options;

    public Uri? SourceUri { get; } = sourceUri;

    public string? FileName { get; } = fileName;

    public CancellationToken CancellationToken { get; } = cancellationToken;

    /// <summary>Guards the bytes of an <c>.eml</c>: its attachments are read through one stream.</summary>
    public object Gate { get; } = new();

    /// <summary>
    /// Gets how long the next message's body may be. All bodies of one file together are no longer than the file may be:
    /// a compressed body can be many times larger than what it takes in the file.
    /// </summary>
    public int BodyLimit => (int)Math.Clamp(Math.Max(Options.MaxFileSizeBytes, Options.MaxBodyCharacters) - _bodyCharacters, 0, Options.MaxBodyCharacters);

    /// <summary>Gets how many bytes the next compressed body may unpack to; the same rule.</summary>
    public int UnpackedLimit
    {
        get
        {
            var one = Math.Min(HtmlReducer.InputLimit(Options.MaxBodyCharacters), int.MaxValue / 4);
            return (int)Math.Clamp(Math.Max(Options.MaxFileSizeBytes, one) - _unpackedBytes, 0, one);
        }
    }

    public void CountBody(int characters) => _bodyCharacters += characters;

    public void CountUnpacked(int bytes) => _unpackedBytes += bytes;

    public void CountEntity()
    {
        CancellationToken.ThrowIfCancellationRequested();
        if (++_entities > MaxEntities)
        {
            throw MailFailure.TooLarge($"The mail file has more than {MaxEntities} parts.");
        }
    }

    public void CountHeader(Header header)
    {
        var bytes = header.RawField.Length + header.RawValue.Length;
        _headerBytes += bytes;
        if (++_headers > MaxHeaders || _headerBytes > MaxHeaderBytes)
        {
            throw MailFailure.TooLarge($"The mail file has more than {MaxHeaders} header lines, or {MaxHeaderBytes} bytes of them.");
        }

        if (header.Id is HeaderId.From or HeaderId.Sender or HeaderId.ReplyTo or HeaderId.To or HeaderId.Cc or HeaderId.Bcc
            or HeaderId.ResentFrom or HeaderId.ResentSender or HeaderId.ResentReplyTo or HeaderId.ResentTo or HeaderId.ResentCc or HeaderId.ResentBcc)
        {
            CountAddresses(bytes);
        }
    }

    public void CountAddresses(int bytes)
    {
        _addressBytes += bytes;
        if (_addressBytes > MaxAddressBytes)
        {
            throw MailFailure.TooLarge($"The mail file has more than {MaxAddressBytes} bytes of senders and recipients.");
        }
    }

    /// <summary>Takes one of the places for attachments and attached messages; <see langword="false"/> when all are taken.</summary>
    public bool TryTakeAttachment()
    {
        if (_attachments >= Options.MaxAttachments)
        {
            return false;
        }

        _attachments++;
        return true;
    }

    /// <summary>Accounts for an attached mail file that has to be unpacked into memory to be read.</summary>
    public void CountAttachedFile(long bytes)
    {
        _attachedFileBytes += bytes;
        if (_attachedFileBytes > Options.MaxFileSizeBytes)
        {
            throw MailFailure.TooLarge("The attached mail files unpack to more than the file size limit.");
        }
    }
}

/// <summary>Creates the one exception type that a load fails with.</summary>
internal static class MailFailure
{
    public static NetIndexDocumentLoadException Malformed(string message, Exception? inner = null)
        => Create(message, DocumentLoadFailureReason.Malformed, inner);

    public static NetIndexDocumentLoadException TooLarge(string message, Exception? inner = null)
        => Create(message, DocumentLoadFailureReason.TooLarge, inner);

    public static NetIndexDocumentLoadException UnsupportedCharset(string message)
        => Create(message, DocumentLoadFailureReason.UnsupportedCharset, null);

    public static NetIndexDocumentLoadException UnsupportedContent(string message)
        => Create(message, DocumentLoadFailureReason.UnsupportedContent, null);

    private static NetIndexDocumentLoadException Create(string message, DocumentLoadFailureReason reason, Exception? inner)
        => inner is null ? new(message, reason) : new(message, reason, inner);
}
