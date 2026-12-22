using System.Buffers;
using System.Globalization;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Appends a decoded body to a message, plain or reduced from HTML.</summary>
internal static class BodyReader
{
    /// <summary>Whether a text shows nothing: white space, controls, and characters without a shape.</summary>
    public static bool IsBlank(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (!char.IsWhiteSpace(c) && !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)
            {
                return false;
            }
        }

        return true;
    }

    public static void Read(TextReader text, bool html, MailDraft draft)
    {
        var context = draft.Context;
        if (html)
        {
            HtmlReducer.Reduce(text, draft.Body, context.Options.MaxBodyCharacters, context.CancellationToken);
            return;
        }

        draft.Body.StartParagraph();
        var buffer = ArrayPool<char>.Shared.Rent(16384);
        try
        {
            int read;
            while (!draft.Body.IsFull && (read = text.Read(buffer, 0, buffer.Length)) > 0)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                draft.Body.Append(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
