using System.Text;
using MimeKit.Text;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Turns the RTF body of an Outlook message into HTML, which is the original HTML when the RTF wraps one.</summary>
internal static class RtfReducer
{
    /// <summary>Returns the HTML, and whether something was left out of it.</summary>
    public static string ToHtml(ReadOnlySpan<byte> compressed, MailReadContext context, out bool cut)
    {
        var cancellationToken = context.CancellationToken;
        var limit = context.UnpackedLimit;
        var rtf = RtfDecompressor.Decompress(compressed, limit, out cut);
        context.CountUnpacked(rtf.Length);

        // RTF is ASCII; other characters are escaped, and the converter reads their code page from the RTF itself.
        using var reader = new CappedReader(new StreamReader(new MemoryStream(rtf), Encoding.Latin1), limit, cancellationToken);
        using var writer = new CappedWriter(limit, cancellationToken);
        var converter = new RtfToHtml { ExtractEncapsulatedHtml = true, OutputHtmlFragment = true };
        try
        {
            converter.Convert(reader, writer);
        }
        catch (CappedWriter.FullException)
        {
            cut = true;
        }

        return writer.ToString();
    }

    private sealed class CappedWriter(int limit, CancellationToken cancellationToken) : StringWriter(System.Globalization.CultureInfo.InvariantCulture)
    {
        public override void Write(char value)
        {
            Check(1);
            base.Write(value);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            Check(count);
            base.Write(buffer, index, count);
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override void Write(string? value)
        {
            Check(value?.Length ?? 0);
            base.Write(value);
        }

        private void Check(int more)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GetStringBuilder().Length + more > limit)
            {
                throw new FullException();
            }
        }

#pragma warning disable CA1032, CA1064 // Never leaves this file.
        public sealed class FullException : Exception;
#pragma warning restore CA1032, CA1064
    }
}
