namespace NetIndex.Ingestion.Mail;

/// <summary>
/// An attachment whose format NetIndex has a loader for (PDF, DOCX or Markdown), as raw bytes.
/// </summary>
/// <remarks>
/// The bytes are decoded when they are asked for. Until the attachment is collected it keeps the message's data in memory;
/// nothing is written to disk and nothing has to be disposed. Safe for concurrent use.
/// </remarks>
public sealed class MailAttachment
{
    private readonly Func<byte[]> _read;

    internal MailAttachment(string place, string name, string? contentType, MailAttachmentFormat format, long size, Func<byte[]> read)
    {
        Place = place;
        Name = name;
        ContentType = contentType;
        Format = format;
        Size = size;
        _read = read;
    }

    /// <summary>
    /// Gets where the attachment is: <c>"2"</c> is the second attachment of the file, <c>"3/1"</c> the first attachment of
    /// the message that is attached third. The same file always gives the same places. Skipped parts count too.
    /// </summary>
    public string Place { get; }

    /// <summary>
    /// Gets the cleaned file name, or <c>"unnamed"</c>: its last path segment, without control and text-direction
    /// characters, at most 255 characters. It is data from the sender: do not use it as a path.
    /// </summary>
    public string Name { get; }

    /// <summary>Gets the type the sender declared, when there is one. It may be wrong.</summary>
    public string? ContentType { get; }

    /// <summary>Gets the format, from the declared type or else the name. The bytes were not looked at.</summary>
    public MailAttachmentFormat Format { get; }

    /// <summary>Gets the size in decoded bytes.</summary>
    public long Size { get; }

    /// <summary>
    /// Returns the attachment's bytes as a new, seekable, read-only stream.
    /// </summary>
    /// <returns>A stream at position 0, independent of any other.</returns>
    public Stream OpenRead() => new MemoryStream(_read(), writable: false);
}
