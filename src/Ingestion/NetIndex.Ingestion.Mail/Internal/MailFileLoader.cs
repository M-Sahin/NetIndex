using System.Runtime.CompilerServices;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Mail.Documents;
using NetIndex.Ingestion.Mail.Options;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>What both loaders do around their reader: take in the file within the limit, and give every failure its type.</summary>
internal sealed class MailFileLoader
{
    private readonly MailFileKind _kind;
    private readonly MailLoaderOptions _options;

    public MailFileLoader(MailFileKind kind, MailLoaderOptions options)
    {
        options.Validate();
        _kind = kind;
        _options = options;
    }

    public Task<IDocument> LoadAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return LoadCoreAsync(stream, null, null, cancellationToken);
    }

    public async Task<IDocument> LoadAsync(string filePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        return await LoadCoreAsync(stream, FileUri(filePath), Path.GetFileName(filePath), cancellationToken).ConfigureAwait(false);
    }

    public IAsyncEnumerable<IDocument> LoadDirectoryAsync(string directoryPath, bool recursive, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        return LoadDirectoryInternalAsync(directoryPath, recursive, cancellationToken);
    }

    /// <summary>Reads a mail file that is in memory, in whichever format it is.</summary>
    public static void ReadInto(MailDraft draft, byte[] file)
    {
        if (PartFormat.KindOf(file) == MailFileKind.Msg)
        {
            OutlookReader.ReadFile(file, draft);
        }
        else
        {
            EmlReader.ReadFile(file, draft);
        }
    }

    private async IAsyncEnumerable<IDocument> LoadDirectoryInternalAsync(
        string directoryPath,
        bool recursive,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var extension = _kind == MailFileKind.Eml ? ".eml" : ".msg";
        foreach (var path in Files(directoryPath, recursive, cancellationToken))
        {
            if (!path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            IDocument? document = null;
            try
            {
                document = await LoadAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is NetIndexDocumentLoadException or IOException or UnauthorizedAccessException)
            {
                _options.OnDirectoryFileFailed?.Invoke(path, exception);
            }

            if (document is not null)
            {
                yield return document;
            }
        }
    }

    /// <summary>The files of a folder, then those of its sub-folders. A sub-folder that cannot be listed is reported.</summary>
    private IEnumerable<string> Files(string directoryPath, bool recursive, CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(directoryPath))
        {
            yield return file;
        }

        var folders = new Queue<string>(recursive ? Directory.EnumerateDirectories(directoryPath) : []);
        while (folders.TryDequeue(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string[] files = [];
            try
            {
                files = Directory.GetFiles(folder);
                foreach (var inner in Directory.EnumerateDirectories(folder))
                {
                    folders.Enqueue(inner);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _options.OnDirectoryFileFailed?.Invoke(folder, exception);
            }

            foreach (var file in files)
            {
                yield return file;
            }
        }
    }

    private async Task<IDocument> LoadCoreAsync(Stream stream, Uri? sourceUri, string? fileName, CancellationToken cancellationToken)
    {
        // Errors of the caller's stream pass through as they are; from here on, every failure is the file's.
        var file = await ReadWithinLimitAsync(stream, cancellationToken).ConfigureAwait(false);
        return Read(file, new MailReadContext(_options, sourceUri, fileName, cancellationToken));
    }

    private MailDocument Read(byte[] file, MailReadContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            MailCharsets.Register();
            var draft = new MailDraft(context);
            if (_kind == MailFileKind.Eml)
            {
                EmlReader.ReadFile(file, draft);
            }
            else
            {
                OutlookReader.ReadFile(file, draft);
            }

            return draft.Build();
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NetIndexDocumentLoadException)
        {
            throw;
        }
        catch (OutOfMemoryException exception)
        {
            throw MailFailure.TooLarge("The mail file needs more memory than there is.", exception);
        }
#pragma warning disable CA1031 // Whatever a parsing library throws on a hostile file becomes the one typed error.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            throw MailFailure.Malformed("The file could not be read as a mail message.", exception);
        }
    }

    private async Task<byte[]> ReadWithinLimitAsync(Stream stream, CancellationToken cancellationToken)
    {
        var limit = _options.MaxFileSizeBytes;
        if (stream.CanSeek && stream.Length - stream.Position > limit)
        {
            throw TooLarge(limit);
        }

        using var copy = new MemoryStream(stream.CanSeek ? (int)Math.Max(0, stream.Length - stream.Position) : 0);
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (copy.Length + read > limit)
            {
                throw TooLarge(limit);
            }

            await copy.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return copy.Length == copy.Capacity ? copy.GetBuffer() : copy.ToArray();
    }

    private static NetIndexDocumentLoadException TooLarge(long limit)
        => MailFailure.TooLarge($"The mail file is larger than the limit of {limit} bytes ({nameof(MailLoaderOptions)}.{nameof(MailLoaderOptions.MaxFileSizeBytes)}).");

    private static Uri FileUri(string filePath)
    {
        // Uri would read '#', '?' and '%' in a file name as its own syntax.
        var path = Path.GetFullPath(filePath)
            .Replace("%", "%25", StringComparison.Ordinal)
            .Replace("#", "%23", StringComparison.Ordinal)
            .Replace("?", "%3F", StringComparison.Ordinal)
            .Replace('\\', '/');
        return new Uri(path.StartsWith("//", StringComparison.Ordinal) ? $"file:{path}" : $"file:///{path.TrimStart('/')}");
    }
}
