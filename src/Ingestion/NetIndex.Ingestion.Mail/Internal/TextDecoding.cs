using System.Text;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Opens a body's bytes as characters, finding the encoding when the sender did not name one.</summary>
internal static class TextDecoding
{
    private const int MetaSearchLength = 4096;

    /// <param name="open">Opens the bytes from the start; called once more when they have to be looked at first.</param>
    /// <param name="declared">The encoding the sender named, if any.</param>
    /// <param name="html">Whether the bytes may name their encoding themselves.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static TextReader Open(Func<Stream> open, Encoding? declared, bool html, CancellationToken cancellationToken)
    {
        var encoding = declared
            ?? (html ? FromMeta(open) : null)
            ?? (IsUtf8(open, cancellationToken) ? Encoding.UTF8 : MailCharsets.Windows1252);
        return new StreamReader(open(), encoding, detectEncodingFromByteOrderMarks: true);
    }

    private static bool IsUtf8(Func<Stream> open, CancellationToken cancellationToken)
    {
        using var stream = open();
        var decoder = MailCharsets.StrictUtf8.GetDecoder();
        var bytes = new byte[81920];
        var chars = new char[bytes.Length + 1];
        try
        {
            int read;
            while ((read = stream.Read(bytes)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Never flushed: a file that was cut inside a character is still UTF-8.
                decoder.GetChars(bytes.AsSpan(0, read), chars, flush: false);
            }

            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static Encoding? FromMeta(Func<Stream> open)
    {
        using var stream = open();
        var bytes = new byte[MetaSearchLength];
        var head = Encoding.Latin1.GetString(bytes, 0, stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false));
        for (var tag = head.IndexOf("<meta", StringComparison.OrdinalIgnoreCase); tag >= 0; tag = head.IndexOf("<meta", tag + 5, StringComparison.OrdinalIgnoreCase))
        {
            var end = head.IndexOf('>', tag);
            var text = head.AsSpan(tag, (end < 0 ? head.Length : end) - tag);
            var at = text.IndexOf("charset", StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                continue;
            }

            var value = text[(at + "charset".Length)..].TrimStart();
            if (!value.StartsWith("="))
            {
                continue;
            }

            value = value[1..].TrimStart(" \t\r\n\"'");
            var length = value.IndexOfAny(" \t\r\n\"';/");
            var name = (length < 0 ? value : value[..length]).ToString();

            // Whoever could be read this far is not UTF-16 or UTF-32, whatever the page says. Word writes "unicode".
            return MailCharsets.FindOrNull(name) is { } encoding && encoding.CodePage is not (1200 or 1201 or 12000 or 12001) ? encoding : null;
        }

        return null;
    }
}
