using NetIndex.Core.Abstractions;

namespace NetIndex.Ingestion.Pdf.Options;

/// <summary>
/// Configuration options for <see cref="Loaders.PdfDocumentLoader"/>.
/// </summary>
/// <remarks>
/// Every <c>Max…</c> option is a bound on what one file can cost: a small <c>.pdf</c> can unpack to many gigabytes. A file
/// over a limit fails with <see cref="NetIndexDocumentLoadException"/> and the reason
/// <see cref="DocumentLoadFailureReason.TooLarge"/>; it is never cut short. A value out of its range fails when the loader
/// is constructed, with <see cref="NetIndexConfigurationException"/>. Pictures and colours are not read and don't count.
/// Apart from <see cref="MaxInputSizeBytes"/>, the limits don't apply to an <see cref="IVisionExtractor"/>, which reads the
/// file by itself.
/// </remarks>
public sealed class PdfDocumentLoaderOptions
{
    /// <summary>
    /// Minimum average number of characters per page required to consider a PDF as text-based.
    /// PDFs falling below this threshold are treated as scanned images and will cause
    /// <see cref="NetIndex.Core.Abstractions.NetIndexOcrNotInstalledException"/> to be thrown.
    /// </summary>
    public int MinimumTextPerPageThreshold { get; set; } = 10;

    /// <summary>
    /// Maximum input size, in bytes, that the loader will buffer for parsing. Default is 100 MiB, minimum 1.
    /// </summary>
    public long MaxInputSizeBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>
    /// Maximum size of one unpacked stream, in bytes, also when it is an intermediate result of several filters.
    /// Default is 64 MiB, minimum 1.
    /// </summary>
    public long MaxStreamBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>
    /// Maximum size of all unpacked streams together, in bytes. A stream that is used again counts again, and every stream
    /// counts as at least 1 KiB. What the objects and fonts of the file take in memory counts here too, as an estimate, and
    /// can be many times their size. The content of all pages and forms is held to the same limit, packed or not.
    /// Default is 256 MiB, minimum 1.
    /// </summary>
    public long MaxTotalStreamBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>
    /// Maximum size of the drawing instructions of one page, or of one form that a page draws, in bytes.
    /// Default is 2 MiB, minimum 1.
    /// </summary>
    /// <remarks>
    /// This limit is much lower than <see cref="MaxStreamBytes"/> because instructions take up to eighty times their size in
    /// memory while a page is read. A page full of text needs 5 to 50 KB. A large technical drawing or map can need more.
    /// </remarks>
    public long MaxPageContentBytes { get; set; } = 2L * 1024 * 1024;

    /// <summary>
    /// Maximum length of the extracted text, in characters, line ends included. Default is 20,000,000, minimum 1.
    /// </summary>
    public int MaxTextCharacters { get; set; } = 20_000_000;

    /// <summary>
    /// How many saved graphics states a page may have open at the same time. Default is 10,000, minimum 1.
    /// </summary>
    public int MaxSavedGraphicsStates { get; set; } = 10_000;

    /// <summary>
    /// Maximum for a number, size or range that a file only declares, such as the range of characters that a font maps.
    /// It is checked before anything of that size is made. Default is 1,000,000, minimum 1.
    /// </summary>
    public int MaxDeclaredCount { get; set; } = 1_000_000;

    internal void Validate()
    {
        Require(MaxInputSizeBytes, nameof(MaxInputSizeBytes));
        Require(MaxStreamBytes, nameof(MaxStreamBytes));
        Require(MaxTotalStreamBytes, nameof(MaxTotalStreamBytes));
        Require(MaxPageContentBytes, nameof(MaxPageContentBytes));
        Require(MaxTextCharacters, nameof(MaxTextCharacters));
        Require(MaxSavedGraphicsStates, nameof(MaxSavedGraphicsStates));
        Require(MaxDeclaredCount, nameof(MaxDeclaredCount));
    }

    private static void Require(long value, string name)
    {
        if (value < 1)
        {
            throw new NetIndexConfigurationException($"{nameof(PdfDocumentLoaderOptions)}.{name} must be 1 or more.");
        }
    }
}
