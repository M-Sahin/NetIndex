using System.Buffers;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Appends a decoded body to a message, plain or reduced from HTML.</summary>
internal static class BodyReader
{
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
