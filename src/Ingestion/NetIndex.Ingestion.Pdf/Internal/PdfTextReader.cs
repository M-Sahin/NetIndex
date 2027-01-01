using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Reads the text and the properties of a PDF file within the limits of the options.</summary>
internal static class PdfTextReader
{
    /// <summary>The library goes up to 256 levels deep and needs some kilobytes for each, more than a thread may have left.</summary>
    private const int StackBytes = 16 * 1024 * 1024;

    /// <summary>Reads a file on a thread of its own, which has room for everything the limits allow.</summary>
    public static Task<PdfText> ReadAsync(ReadOnlyMemory<byte> file, PdfReadBudget budget)
    {
        var completion = new TaskCompletionSource<PdfText>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(
            () =>
            {
                try
                {
                    completion.SetResult(Read(file, budget));
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            },
            StackBytes)
        {
            IsBackground = true,
            Name = nameof(PdfTextReader),
        };
        thread.Start();
        return completion.Task;
    }

    private static PdfText Read(ReadOnlyMemory<byte> file, PdfReadBudget budget)
    {
        try
        {
            var graph = new PdfObjectGraph(budget);
            new PdfObjectCheck(file, budget, graph).Run();
            var log = new PageReadLog(budget);
            using var stream = new GuardedFileStream(file, budget, graph);
            using var document = PdfDocument.Open(
                stream,
                new ParsingOptions
                {
                    UseLenientParsing = true,
                    ClipPaths = false,
                    SkipMissingFonts = false,
                    MaxStackDepth = PdfObjectCheck.MaxNesting,
                    FilterProvider = new BoundedFilters(budget, StreamUse.Other, graph),
                    Logger = log,
                });
            budget.ThrowIfRefused();
            var information = document.Information;
            document.AddPageFactory<PageText, PageTextFactory>();
            for (var page = 1; page <= document.NumberOfPages; page++)
            {
                document.GetPage<PageText>(page);
                budget.ThrowIfRefused();
            }

            return new PdfText(log.Text.ToString(), document.NumberOfPages, information);
        }
        catch (Exception exception)
        {
            // A limit counts for more than what the library made of it.
            budget.ThrowIfRefused();
            if (IsTooDeep(exception))
            {
                throw budget.TooDeep(PdfObjectCheck.MaxNesting);
            }

            throw;
        }
    }

    internal static bool IsTooDeep(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is PdfDocumentFormatException
                && exception.Message.StartsWith("Exceeded maximum nesting depth", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>What was read from a PDF file.</summary>
internal sealed record PdfText(string Content, int PageCount, DocumentInformation Information);
