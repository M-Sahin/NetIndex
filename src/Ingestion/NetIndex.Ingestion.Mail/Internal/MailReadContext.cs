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

    private int _entities;
    private int _headers;
    private int _attachments;
    private long _attachedFileBytes;

    public MailLoaderOptions Options { get; } = options;

    public Uri? SourceUri { get; } = sourceUri;

    public string? FileName { get; } = fileName;

    public CancellationToken CancellationToken { get; } = cancellationToken;

    /// <summary>Guards the file's bytes: attachments of one file read through the same stream.</summary>
    public object Gate { get; } = new();

    public void CountEntity()
    {
        CancellationToken.ThrowIfCancellationRequested();
        if (++_entities > MaxEntities)
        {
            throw MailFailure.TooLarge($"The mail file has more than {MaxEntities} parts.");
        }
    }

    public void CountHeader()
    {
        if (++_headers > MaxHeaders)
        {
            throw MailFailure.TooLarge($"The mail file has more than {MaxHeaders} header lines.");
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
