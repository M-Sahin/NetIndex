using System.Text;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Finds the encoding of a body, and says so when .NET has none for it.</summary>
internal static class MailCharsets
{
    public static Encoding Windows1252 { get; } = RegisterCodePages();

    public static Encoding StrictUtf8 { get; } = new UTF8Encoding(false, throwOnInvalidBytes: true);

    /// <summary>Makes .NET's code pages available to the libraries as well. They fail on the first old mail without them.</summary>
    public static void Register() => _ = Windows1252;

    /// <summary>
    /// The encoding a sender named; <see langword="null"/> when the name says nothing (absent, ASCII, or a word for
    /// "unknown"), so that the caller has to find out.
    /// </summary>
    /// <exception cref="Core.Abstractions.NetIndexDocumentLoadException">The name means a character set .NET does not know.</exception>
    public static Encoding? Find(string? name)
    {
        // Some programs put the rest of the header into the name: "utf-8; format=flowed".
        var charset = name?.Trim('"', '\'', ' ', '\t').Split(';')[0].Trim('"', '\'', ' ', '\t').ToLowerInvariant();
        return charset switch
        {
            null or "" or "us-ascii" or "ascii" or "ansi_x3.4-1968" or "unknown-8bit" or "x-unknown" or "unknown" or "8bit" or "binary" or "default" or "ansi" => null,
            "utf8" or "utf8mb4" => Encoding.UTF8,
            "latin-1" or "iso8859-1" => Windows1252,
            "x-mac-roman" => Encoding.GetEncoding(10000),
            _ => AsWritten(Resolve(charset) ?? Resolve(charset.Replace('_', '-'))) ?? throw MailFailure.UnsupportedCharset($"The message body is in the character set '{Shorten(charset)}', which is not supported."),
        };
    }

    /// <summary>As <see cref="Find(string)"/>, for what a page says about itself: an unknown name counts as none.</summary>
    public static Encoding? FindOrNull(string? name)
    {
        try
        {
            return Find(name);
        }
        catch (Core.Abstractions.NetIndexDocumentLoadException)
        {
            return null;
        }
    }

    /// <exception cref="Core.Abstractions.NetIndexDocumentLoadException">.NET does not know the code page.</exception>
    public static Encoding? Find(int codePage)
        => codePage switch
        {
            0 or 20127 => null,
            _ => AsWritten(Resolve(codePage)) ?? throw MailFailure.UnsupportedCharset($"The message body is in code page {codePage}, which is not supported."),
        };

    // What is labelled Latin-1 or Latin-5 is the Windows code page in practice, which only adds characters where the
    // standard has controls.
    private static Encoding? AsWritten(Encoding? encoding)
        => encoding?.CodePage switch { 28591 => Windows1252, 28599 => Encoding.GetEncoding(1254), _ => encoding };

    private static Encoding RegisterCodePages()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252);
    }

    private static Encoding? Resolve(string charset)
    {
        try
        {
            return Encoding.GetEncoding(charset);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            // Code pages by number under other names: cp1252, x-cp1252, windows1252, ms936, ibm850.
            var digits = charset.AsSpan(charset.AsSpan().LastIndexOfAnyExceptInRange('0', '9') + 1);
            var prefix = charset[..^digits.Length].TrimEnd('-', '_');
            return prefix is "cp" or "x-cp" or "windows" or "win" or "ms" or "x-ms" or "ibm" && int.TryParse(digits, out var codePage)
                ? Resolve(codePage)
                : null;
        }
    }

    private static Encoding? Resolve(int codePage)
    {
        try
        {
            return Encoding.GetEncoding(codePage);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? Shorten(string charset)
    {
        var name = FieldText.Clean(charset);
        return name?.Length > 40 ? name[..40] : name;
    }
}
