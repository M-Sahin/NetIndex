using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.Options;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Docx.Documents;
using NetIndex.Ingestion.Docx.Internal;
using NetIndex.Ingestion.Docx.Options;
using OpenXmlWordDoc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument;

namespace NetIndex.Ingestion.Docx.Loaders;

/// <summary>
/// Loads DOCX documents from streams, file paths, or directories,
/// extracting text from body paragraphs, tables, headers, and footers.
/// What a file may unpack to is bounded by <see cref="WordDocumentLoaderOptions"/>.
/// </summary>
public sealed class WordDocumentLoader : IDocumentLoader<DocxFormat>
{
    private const string CorePropertiesContentType = "application/vnd.openxmlformats-package.core-properties+xml";

    private readonly WordDocumentLoaderOptions _options;

    /// <summary>
    /// Initializes a new instance of <see cref="WordDocumentLoader"/>.
    /// </summary>
    /// <param name="options">Loader configuration options.</param>
    /// <exception cref="NetIndexConfigurationException">Thrown when a limit in the options is out of its range.</exception>
    public WordDocumentLoader(IOptions<WordDocumentLoaderOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _options.Validate();
    }

    /// <summary>
    /// Loads a document from the given DOCX stream.
    /// <see cref="IDocument.SourceUri"/> is <see langword="null"/> when loading from a bare stream.
    /// </summary>
    /// <param name="stream">The DOCX stream to load.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A populated <see cref="IDocument"/> with extracted text and metadata.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="stream"/> is null.</exception>
    /// <exception cref="NetIndexDocumentLoadException">
    /// Thrown with <see cref="DocumentLoadFailureReason.TooLarge"/> when the file exceeds a limit of the options.
    /// </exception>
    public Task<IDocument> LoadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return LoadCoreAsync(stream, sourceUri: null, extraMetadata: null, cancellationToken);
    }

    /// <summary>
    /// Loads a document from the given DOCX file path.
    /// Sets <see cref="IDocument.SourceUri"/> to the absolute file URI and adds <c>file_name</c> to metadata.
    /// </summary>
    /// <param name="filePath">Path to the DOCX file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A populated <see cref="IDocument"/> with extracted text, metadata, and file URI.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="filePath"/> is null, empty, or whitespace.</exception>
    /// <exception cref="NetIndexDocumentLoadException">
    /// Thrown with <see cref="DocumentLoadFailureReason.TooLarge"/> when the file exceeds a limit of the options.
    /// </exception>
    public async Task<IDocument> LoadAsync(string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var extraMetadata = new Dictionary<string, string>
        {
            ["file_name"] = Path.GetFileName(filePath)
        };
        await using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, useAsync: true);
        return await LoadCoreAsync(fileStream, DocxFileUri.Create(filePath), extraMetadata, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Enumerates all <c>.docx</c> files under <paramref name="directoryPath"/> and yields a loaded document per file.
    /// </summary>
    /// <param name="directoryPath">Directory to scan.</param>
    /// <param name="recursive">When <see langword="true"/>, descends into subdirectories.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async stream of <see cref="IDocument"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="directoryPath"/> is null, empty, or whitespace.</exception>
    public IAsyncEnumerable<IDocument> LoadDirectoryAsync(string directoryPath, bool recursive = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        return LoadDirectoryInternalAsync(directoryPath, recursive, cancellationToken);
    }

    private async IAsyncEnumerable<IDocument> LoadDirectoryInternalAsync(string directoryPath, bool recursive, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        foreach (var filePath in Directory.EnumerateFiles(directoryPath, "*", searchOption))
        {
            if (!filePath.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            yield return await LoadAsync(filePath, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IDocument> LoadCoreAsync(Stream stream, Uri? sourceUri, Dictionary<string, string>? extraMetadata, CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        await CopyWithSizeLimitAsync(stream, ms, _options.MaxInputSizeBytes, cancellationToken).ConfigureAwait(false);

        var budget = new WordReadBudget(_options, cancellationToken);
        PackageChecker.Check(ms, budget);

        using var wordDoc = OpenXmlWordDoc.Open(ms, isEditable: false);
        var mainPart = wordDoc.MainDocumentPart;
        var paragraphs = new ParagraphCollector(budget);

        // Body (including paragraphs nested in tables, SDT, etc.)
        if (mainPart is null || !WordPartReader.ReadBody(mainPart, paragraphs, budget))
        {
            return new WordDocument(Guid.NewGuid().ToString("N"), string.Empty, null, sourceUri);
        }

        foreach (var headerPart in mainPart.HeaderParts)
        {
            WordPartReader.ReadAll(headerPart, typeof(Header), paragraphs, budget);
        }

        foreach (var footerPart in mainPart.FooterParts)
        {
            WordPartReader.ReadAll(footerPart, typeof(Footer), paragraphs, budget);
        }

        var content = paragraphs.ToString();
        CheckProperties(wordDoc, budget);
        var props = wordDoc.PackageProperties;
        var dict = new Dictionary<string, string>
        {
            ["paragraph_count"] = paragraphs.Count.ToString(CultureInfo.InvariantCulture)
        };

        AddIfPresent(dict, "title", props.Title);
        AddIfPresent(dict, "author", props.Creator);
        AddIfPresent(dict, "subject", props.Subject);
        AddIfPresent(dict, "description", props.Description);

        if (extraMetadata is not null)
        {
            foreach (var (key, value) in extraMetadata)
            {
                dict[key] = value;
            }
        }

        return new WordDocument(Guid.NewGuid().ToString("N"), content, dict, sourceUri);
    }

    private static async Task CopyWithSizeLimitAsync(Stream source, MemoryStream destination, long maxBytes, CancellationToken cancellationToken)
    {
        // For seekable streams a quick length check avoids reading at all.
        if (source.CanSeek && source.Length > maxBytes)
        {
            throw InputTooLarge(maxBytes);
        }

        var buffer = new byte[81920];
        long totalRead = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw InputTooLarge(maxBytes);
            }
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private static NetIndexDocumentLoadException InputTooLarge(long maxBytes) =>
        WordReadBudget.TooLarge("has more bytes", maxBytes, nameof(WordDocumentLoaderOptions.MaxInputSizeBytes));

    /// <summary>Title, author and the like are read into memory at once, so their part is checked before the first is asked for.</summary>
    private static void CheckProperties(OpenXmlWordDoc wordDoc, WordReadBudget budget)
    {
        foreach (var part in wordDoc.Parts.Select(pair => pair.OpenXmlPart))
        {
            if (string.Equals(part.ContentType, CorePropertiesContentType, StringComparison.OrdinalIgnoreCase))
            {
                using var properties = part.GetStream(FileMode.Open, FileAccess.Read);
                PartChecker.CheckPart(properties, budget);
            }
        }
    }

    private static void AddIfPresent(Dictionary<string, string> dict, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            dict[key] = value;
        }
    }
}

/// <summary>
/// Builds file URIs that tolerate path characters reserved by the URI grammar (e.g. <c>#</c>, <c>%</c>).
/// </summary>
internal static class DocxFileUri
{
    public static Uri Create(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        var escaped = fullPath
            .Replace("%", "%25", StringComparison.Ordinal)
            .Replace("#", "%23", StringComparison.Ordinal);
        return new Uri(new Uri("file:///"), escaped.Replace('\\', '/'));
    }
}
