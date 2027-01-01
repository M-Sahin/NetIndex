using System.Globalization;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Docx.Options;

namespace NetIndex.Ingestion.Docx.Internal;

/// <summary>Counts what one file costs against the limits of the options, and refuses it as soon as one is passed.</summary>
internal sealed class WordReadBudget(WordDocumentLoaderOptions options, CancellationToken cancellationToken)
{
    /// <summary>No writer comes near these; they bound what the XML reader and the SDK have to keep in memory.</summary>
    public const int MaxDifferentNames = 100_000;
    public const int MaxAttributesPerElement = 1_000;
    public const int MaxMarkupInEmptyElement = 100_000;

    private long _totalPartCharacters;
    private long _textCharacters;
    private long _listBytes;

    public int MaxNestingDepth => options.MaxNestingDepth;

    /// <summary>Gets how long one attribute, comment or piece of text may be.</summary>
    public long MaxSinglePieceCharacters => Math.Max(options.MaxTextCharacters, 65_536);

    public CancellationToken CancellationToken => cancellationToken;

    /// <summary>Counts unpacked characters of a part that is read.</summary>
    /// <param name="characters">How many more.</param>
    /// <param name="partCharacters">What this part has used so far, which is updated.</param>
    public void TakePart(long characters, ref long partCharacters)
    {
        cancellationToken.ThrowIfCancellationRequested();
        partCharacters += characters;
        _totalPartCharacters += characters;
        if (partCharacters > options.MaxPartCharacters)
        {
            throw TooLarge("unpacks a part to more characters", options.MaxPartCharacters, nameof(options.MaxPartCharacters));
        }

        if (_totalPartCharacters > options.MaxTotalPartCharacters)
        {
            throw TooLarge("unpacks its parts to more characters", options.MaxTotalPartCharacters, nameof(options.MaxTotalPartCharacters));
        }
    }

    /// <summary>Counts unpacked bytes of the lists that describe the package.</summary>
    public void TakeList(long bytes)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _listBytes += bytes;
        if (_listBytes > options.MaxPackageListBytes)
        {
            throw TooLarge("unpacks its package lists to more bytes", options.MaxPackageListBytes, nameof(options.MaxPackageListBytes));
        }
    }

    /// <summary>Counts extracted text, before it is added to the result.</summary>
    public void TakeText(long characters)
    {
        _textCharacters += characters;
        CheckText(_textCharacters);
    }

    /// <summary>Checks a length of text that isn't part of the result yet.</summary>
    public void CheckText(long characters)
    {
        if (characters > options.MaxTextCharacters)
        {
            throw TooLongText();
        }
    }

    public NetIndexDocumentLoadException TooLongText() =>
        TooLarge("holds more characters of text", options.MaxTextCharacters, nameof(options.MaxTextCharacters));

    public NetIndexDocumentLoadException TooDeep() =>
        TooLarge("nests its elements in more levels", options.MaxNestingDepth, nameof(options.MaxNestingDepth));

    public static NetIndexDocumentLoadException TooManyNames() => Fixed("a part with more different names", MaxDifferentNames);

    public static NetIndexDocumentLoadException TooManyAttributes() =>
        Fixed("an element with more attributes", MaxAttributesPerElement);

    public static NetIndexDocumentLoadException TooMuchInEmptyElement() =>
        Fixed("an element that should be empty with more elements and attributes in it", MaxMarkupInEmptyElement);

    public static NetIndexDocumentLoadException TooLarge(string what, long limit, string option) =>
        new(string.Create(
                CultureInfo.InvariantCulture,
                $"The Word file {what} than the limit of {limit:N0} ({nameof(WordDocumentLoaderOptions)}.{option})."),
            DocumentLoadFailureReason.TooLarge);

    private static NetIndexDocumentLoadException Fixed(string what, long limit) =>
        new(string.Create(CultureInfo.InvariantCulture, $"The Word file has {what} than the loader's fixed limit of {limit:N0}."),
            DocumentLoadFailureReason.TooLarge);
}
