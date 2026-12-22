namespace NetIndex.Core.Abstractions;

/// <summary>
/// Why a document loader could not read a file. Carried by <see cref="NetIndexDocumentLoadException"/>.
/// </summary>
/// <remarks>
/// Every value is permanent for the file as it is: loading the same bytes again with the same options fails the same way.
/// </remarks>
public enum DocumentLoadFailureReason
{
    /// <summary>The bytes are not a readable file of the loader's format, or are damaged beyond reading.</summary>
    Malformed = 0,

    /// <summary>The file, or the structure inside it, exceeds a limit of the loader.</summary>
    TooLarge = 1,

    /// <summary>The text uses a character set that .NET does not know.</summary>
    UnsupportedCharset = 2,

    /// <summary>The file is readable, but holds something the loader does not handle (for example a calendar item in a <c>.msg</c>).</summary>
    UnsupportedContent = 3,
}
