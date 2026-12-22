using Microsoft.Extensions.Options;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Mail.Internal;
using NetIndex.Ingestion.Mail.Options;

namespace NetIndex.Ingestion.Mail.Loaders;

/// <summary>
/// Loads Outlook message files (<c>.msg</c>) as <see cref="Documents.MailDocument"/>.
/// </summary>
/// <remarks>
/// Nothing is fetched, decrypted, verified or written to disk. A file that cannot be read fails with
/// <see cref="NetIndexDocumentLoadException"/> and no other type; cancellation and I/O errors pass through. A calendar
/// item, contact or task is <see cref="DocumentLoadFailureReason.UnsupportedContent"/>.
/// </remarks>
public sealed class MsgDocumentLoader : IDocumentLoader<MsgFormat>
{
    private readonly MailFileLoader _loader;

    /// <summary>
    /// Initializes a new instance of the <see cref="MsgDocumentLoader"/> class.
    /// </summary>
    /// <param name="options">Limits and choices.</param>
    /// <exception cref="NetIndexConfigurationException">Thrown when an option is out of range.</exception>
    public MsgDocumentLoader(IOptions<MailLoaderOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _loader = new MailFileLoader(MailFileKind.Msg, options.Value);
    }

    /// <summary>
    /// Loads one message from a stream.
    /// </summary>
    /// <param name="stream">The file's bytes. Read to its end, not disposed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="Documents.MailDocument"/> without a <see cref="IDocument.SourceUri"/>.</returns>
    /// <exception cref="NetIndexDocumentLoadException">Thrown when the file cannot be read.</exception>
    public Task<IDocument> LoadAsync(Stream stream, CancellationToken cancellationToken = default)
        => _loader.LoadAsync(stream, cancellationToken);

    /// <summary>
    /// Loads one message from a file. Sets <see cref="IDocument.SourceUri"/> and adds <c>file_name</c> to the metadata.
    /// </summary>
    /// <param name="filePath">Path to the <c>.msg</c> file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="Documents.MailDocument"/>.</returns>
    /// <exception cref="NetIndexDocumentLoadException">Thrown when the file cannot be read.</exception>
    public Task<IDocument> LoadAsync(string filePath, CancellationToken cancellationToken = default)
        => _loader.LoadAsync(filePath, cancellationToken);

    /// <summary>
    /// Loads every <c>.msg</c> file under a directory. A file that cannot be read is reported to
    /// <see cref="MailLoaderOptions.OnDirectoryFileFailed"/> and does not end the load.
    /// </summary>
    /// <param name="directoryPath">Directory to scan.</param>
    /// <param name="recursive">When <see langword="true"/>, descends into subdirectories.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>One <see cref="Documents.MailDocument"/> per readable file.</returns>
    public IAsyncEnumerable<IDocument> LoadDirectoryAsync(string directoryPath, bool recursive = true, CancellationToken cancellationToken = default)
        => _loader.LoadDirectoryAsync(directoryPath, recursive, cancellationToken);
}
