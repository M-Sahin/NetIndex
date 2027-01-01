using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Counts the characters in a character map (CMap) of a font, in which one line can stand for a whole range.</summary>
internal static class CharacterMapCheck
{
    private const int CharacterCost = 64;
    private const int IncludedMapCost = 4 * 1024 * 1024;

    private static readonly Dictionary<NameToken, IReadOnlyList<NameToken>> RequiredKeys = new()
    {
        [NameToken.CidSystemInfo] = [NameToken.Registry, NameToken.Ordering, NameToken.Supplement],
    };

    public static void Run(ReadOnlyMemory<byte> data, FontCost cost)
    {
        using var input = new CountingInput(new MemoryInputBytes(data), cost.BytesLeft, cost.Budget.TooManyObjects);
        var scanner = new CoreTokenScanner(
            input,
            usePdfDocEncoding: false,
            new StackDepthGuard(PdfObjectCheck.MaxNesting),
            ScannerScope.None,
            RequiredKeys);
        IToken? previous = null;
        while (scanner.MoveNext())
        {
            var token = scanner.CurrentToken;
            switch ((token as OperatorToken)?.Data)
            {
                case "usecmap":
                    // One of the library's own maps, which it reads again each time.
                    cost.Take(IncludedMapCost);
                    break;
                case "begincodespacerange" when previous is NumericToken count:
                    cost.Budget.CheckDeclared(count.Int);
                    cost.Take(Math.Max(0, count.Int) * (long)CharacterCost);
                    break;
                case "beginbfrange":
                    CountRanges(scanner, cost);
                    break;
            }

            if (token is HexToken)
            {
                cost.Take(CharacterCost);
            }

            previous = token;
        }
    }

    private static void CountRanges(CoreTokenScanner scanner, FontCost cost)
    {
        while (scanner.MoveNext() && scanner.CurrentToken is HexToken low
            && scanner.MoveNext() && scanner.CurrentToken is HexToken high
            && scanner.MoveNext())
        {
            var inRange = CountRange(low.Bytes, high.Bytes);
            if (scanner.CurrentToken is ArrayToken characters)
            {
                cost.Take((long)Math.Min(inRange, characters.Length) * CharacterCost);
                continue;
            }

            cost.Budget.CheckDeclared(inRange);
            cost.Take((long)inRange * (CharacterCost + ((scanner.CurrentToken as HexToken)?.Bytes.Length ?? 0)));
        }
    }

    /// <summary>Counts the codes as the library does, which looks at as many bytes as the first code has.</summary>
    private static double CountRange(ReadOnlySpan<byte> low, ReadOnlySpan<byte> high)
    {
        var count = 0d;
        for (var i = 0; i < low.Length && i < high.Length; i++)
        {
            count = (count * 256) + high[i] - low[i];
        }

        // A range that ends before it starts still gives its first character.
        return Math.Max(0, count) + 1;
    }
}
