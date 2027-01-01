using NetIndex.Core.Abstractions;

namespace NetIndex.Ingestion.Docx.Options;

/// <summary>
/// Configuration options for <see cref="Loaders.WordDocumentLoader"/>.
/// </summary>
/// <remarks>
/// Every limit is a bound on what one file can cost: a small <c>.docx</c> can unpack to many gigabytes. A file over a
/// limit fails with <see cref="NetIndexDocumentLoadException"/> and the reason
/// <see cref="DocumentLoadFailureReason.TooLarge"/>; it is never cut short. A value out of its range fails when the loader
/// is constructed, with <see cref="NetIndexConfigurationException"/>. Parts that the loader doesn't read, such as pictures
/// and styles, are not unpacked and don't count.
/// </remarks>
public sealed class WordDocumentLoaderOptions
{
    /// <summary>
    /// Maximum input size, in bytes, that the loader will buffer for parsing. Default is 100 MiB, minimum 1.
    /// </summary>
    public long MaxInputSizeBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>
    /// Maximum size of one unpacked part that is read (the document itself, a header, a footer or the properties), in
    /// characters, mark-up included. Every element counts as three characters more. In another encoding than UTF-8, every
    /// byte counts as a character. Default is 100,000,000, minimum 1.
    /// </summary>
    public long MaxPartCharacters { get; set; } = 100_000_000;

    /// <summary>
    /// Maximum size of all unpacked parts that are read together, counted as for <see cref="MaxPartCharacters"/>.
    /// Default is 100,000,000, minimum 1.
    /// </summary>
    public long MaxTotalPartCharacters { get; set; } = 100_000_000;

    /// <summary>
    /// Maximum length of the extracted text, in characters, line ends included. A single attribute, comment or piece of text
    /// longer than this, and than 65,536 characters, is refused as well. Default is 20,000,000, minimum 1.
    /// </summary>
    public int MaxTextCharacters { get; set; } = 20_000_000;

    /// <summary>
    /// How deep the elements of a part may nest. Default is 1,000, minimum 1.
    /// </summary>
    public int MaxNestingDepth { get; set; } = 1_000;

    /// <summary>
    /// Maximum size of the unpacked lists that describe the package (its content types and all its relationships)
    /// together, in bytes. Every relationship list counts as at least 1,000 bytes, and every file in the package as
    /// 1,000 bytes more. Default is 10,000,000, minimum 1.
    /// </summary>
    public long MaxPackageListBytes { get; set; } = 10_000_000;

    internal void Validate()
    {
        Require(MaxInputSizeBytes, nameof(MaxInputSizeBytes));
        Require(MaxPartCharacters, nameof(MaxPartCharacters));
        Require(MaxTotalPartCharacters, nameof(MaxTotalPartCharacters));
        Require(MaxTextCharacters, nameof(MaxTextCharacters));
        Require(MaxNestingDepth, nameof(MaxNestingDepth));
        Require(MaxPackageListBytes, nameof(MaxPackageListBytes));
    }

    private static void Require(long value, string name)
    {
        if (value < 1)
        {
            throw new NetIndexConfigurationException($"{nameof(WordDocumentLoaderOptions)}.{name} must be 1 or more.");
        }
    }
}
