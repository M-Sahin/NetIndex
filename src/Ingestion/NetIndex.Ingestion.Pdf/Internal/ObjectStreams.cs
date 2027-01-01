using NetIndex.Core.Abstractions;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Reads the objects in an unpacked object stream as the library is about to, to check them first.</summary>
internal static class ObjectStreams
{
    public static bool IsObjectStream(DictionaryToken dictionary) =>
        dictionary.TryGet(NameToken.N, out NumericToken? _) && dictionary.TryGet(NameToken.First, out NumericToken? _);

    /// <summary>Whether an exception comes from a part that can't be read, and not from a limit or a cancellation.</summary>
    public static bool IsDamage(Exception exception) =>
        exception is not (NetIndexDocumentLoadException or OperationCanceledException or OutOfMemoryException);

    public static void Read(DictionaryToken dictionary, ReadOnlyMemory<byte> data, PdfReadBudget budget, PdfObjectGraph graph)
    {
        if (!dictionary.TryGet(NameToken.N, out NumericToken? count) || count is null
            || !dictionary.TryGet(NameToken.First, out NumericToken? first) || first is null)
        {
            return;
        }

        budget.CheckDeclared(count.Int);
        using var input = new CountingInput(new MemoryInputBytes(data), budget.ObjectMemoryLeft, budget.TooManyObjects);
        try
        {
            var scanner = new CoreTokenScanner(
                input, usePdfDocEncoding: true, new StackDepthGuard(PdfObjectCheck.MaxNesting), useLenientParsing: true, isStream: true);
            var places = new List<(long Number, long Offset)>();
            for (var i = 0; i < count.Int; i++)
            {
                places.Add((ReadNumber(scanner), first.Long + ReadNumber(scanner)));
            }

            foreach (var (number, offset) in places)
            {
                budget.ThrowIfCancelled();
                if (Math.Abs(offset - scanner.CurrentPosition) > 1)
                {
                    scanner.Seek(offset);
                }

                scanner.MoveNext();
                if (scanner.CurrentToken.Equals(OperatorToken.EndObject))
                {
                    scanner.MoveNext();
                }

                graph.Add(new IndirectReference(number, 0), scanner.CurrentToken);
            }
        }
        catch (Exception exception) when (IsDamage(exception))
        {
            // The library can't read this stream either.
        }

        budget.TakeObjectMemory(input.Cost);
        graph.Check();
    }

    private static long ReadNumber(CoreTokenScanner scanner)
    {
        scanner.MoveNext();
        return ((NumericToken)scanner.CurrentToken).Long;
    }
}
