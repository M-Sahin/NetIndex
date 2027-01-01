using System.Security.Cryptography;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Parser.Parts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Finds out what the fonts of a page take in memory, before the library loads them.</summary>
/// <remarks>
/// A few bytes in a font can stand for a range of any size, and the shapes of its characters can use each other, or
/// themselves. The library works all of that out, so it is counted here first, as if it were unpacked bytes.
/// </remarks>
internal sealed class FontCheck(IPdfTokenScanner scanner, PdfReadBudget budget)
{
    private const int WidthCost = 32;
    private const long StepsPerValue = 10;

    private static readonly NameToken[] FontFiles = [NameToken.FontFile, NameToken.FontFile2, NameToken.FontFile3];

    private readonly HashSet<IndirectReference> _checked = [];
    private readonly Dictionary<IndirectReference, (long Bytes, long Work)> _costs = [];
    private readonly HashSet<string> _characterMaps = [];
    private long _work;

    /// <summary>Checks the fonts in the resources of a page or form that the library doesn't have yet.</summary>
    public void CheckAll(DictionaryToken resources)
    {
        if (!resources.TryGet(NameToken.Font, scanner, out DictionaryToken? fonts))
        {
            return;
        }

        foreach (var font in fonts.Data.Values)
        {
            // The library keeps a font that has a number of its own, and reads any other each time.
            if (font is not IndirectReferenceToken reference || _checked.Add(reference.Data))
            {
                Check(font);
            }
        }
    }

    /// <summary>Checks a font that the library is about to load.</summary>
    public void Check(IToken font)
    {
        if (!DirectObjectFinder.TryGet(font, scanner, out DictionaryToken? dictionary))
        {
            return;
        }

        CheckStream(dictionary, NameToken.ToUnicode, CheckCharacterMap);
        CheckStream(dictionary, NameToken.Encoding, CheckCharacterMap);
        CheckFontFile(dictionary);
        if (dictionary.TryGet(NameToken.Widths, scanner, out ArrayToken? widths))
        {
            budget.TakeSteps(StepsPerValue * widths.Length);
        }

        if (dictionary.TryGet(NameToken.DescendantFonts, out var descendants))
        {
            // The library takes only the first one, and also one that isn't in a list.
            var first = descendants is ArrayToken { Length: > 0 } list ? list.Data[0] : descendants;
            if (DirectObjectFinder.TryGet(first, scanner, out DictionaryToken? descendant)
                || (DirectObjectFinder.TryGet(first, scanner, out ArrayToken? inner) && inner.Length == 1
                    && DirectObjectFinder.TryGet(inner.Data[0], scanner, out descendant)))
            {
                CheckWidths(descendant, NameToken.W, valuesInRange: 1);
                CheckWidths(descendant, NameToken.W2, valuesInRange: 3);
                CheckFontFile(descendant);
                CheckStream(descendant, NameToken.CidToGidMap, CheckGlyphMap);
            }
        }
    }

    private void CheckFontFile(DictionaryToken font)
    {
        if (!font.TryGet(NameToken.FontDescriptor, scanner, out DictionaryToken? descriptor))
        {
            return;
        }

        foreach (var name in FontFiles)
        {
            CheckStream(descriptor, name, CheckProgram);
        }
    }

    private void CheckStream(DictionaryToken owner, NameToken name, Func<StreamToken, FontCost, bool> check)
    {
        if (!owner.TryGet(name, out var token) || token is not IndirectReferenceToken reference)
        {
            return;
        }

        if (!_costs.TryGetValue(reference.Data, out var nextCost))
        {
            var cost = new FontCost(budget, _work);
            var isKept = false;
            try
            {
                if (DirectObjectFinder.TryGet(reference, scanner, out StreamToken? stream))
                {
                    isKept = check(stream, cost);
                }
            }
            catch (Exception exception) when (ObjectStreams.IsDamage(exception) && !PdfTextReader.IsTooDeep(exception))
            {
                // The library can't read the rest of this part either.
            }

            _costs[reference.Data] = isKept ? default : (cost.Bytes, cost.Work - _work);
            _work = cost.Work;
            budget.TakeObjectMemory(cost.Bytes);
            return;
        }

        _work += nextCost.Work;
        FontCost.CheckWork(_work, budget);
        budget.TakeObjectMemory(nextCost.Bytes);
    }

    private bool CheckCharacterMap(StreamToken stream, FontCost cost)
    {
        var data = Unpack(stream);

        // The library keeps a map that has a name, and uses it for every stream with the same content.
        var name = data.Span.IndexOf("/CMapName "u8);
        var isKept = name >= 0 && data.Span[name..].IndexOf("def"u8) >= 0;
        if (!isKept || _characterMaps.Add(Convert.ToHexString(SHA256.HashData(data.Span))))
        {
            CharacterMapCheck.Run(data, cost);
        }

        return isKept;
    }

    private bool CheckProgram(StreamToken stream, FontCost cost)
    {
        var data = Unpack(stream);
        var isCompact = stream.StreamDictionary.TryGet(NameToken.Subtype, scanner, out NameToken? kind)
            && (kind == NameToken.Type1C || kind == NameToken.CidFontType0C);
        if (isCompact || CompactFontCheck.HasSignature(data.Span))
        {
            CompactFontCheck.Run(data, cost);
        }
        else
        {
            new TrueTypeCheck(data, cost).Run();
        }

        return false;
    }

    /// <summary>Counts the map from characters to glyphs, of which the library makes a list of whole numbers.</summary>
    private bool CheckGlyphMap(StreamToken stream, FontCost cost)
    {
        cost.Take(2L * Unpack(stream).Length);
        return false;
    }

    private ReadOnlyMemory<byte> Unpack(StreamToken stream)
    {
        var dictionary = stream.StreamDictionary;
        if (!dictionary.TryGet(NameToken.Filter, out var filter) && !dictionary.TryGet(NameToken.F, out filter))
        {
            return stream.Data;
        }

        NameToken[] names = DirectObjectFinder.TryGet(filter, scanner, out NameToken? name)
            ? [name]
            : [.. DirectObjectFinder.Get<ArrayToken>(filter, scanner).Data.Cast<NameToken>()];
        var provider = new BoundedFilters(budget, StreamUse.Check);
        var filters = provider.GetNamedFilters(names);
        var data = stream.Data;
        for (var i = 0; i < filters.Count; i++)
        {
            data = filters[i].Decode(data, dictionary, provider, i);
        }

        return data;
    }

    /// <summary>Counts the widths of characters, which are given one by one in a list, or for a whole range at once.</summary>
    private void CheckWidths(DictionaryToken font, NameToken name, int valuesInRange)
    {
        if (!font.TryGet(name, scanner, out ArrayToken? widths))
        {
            return;
        }

        var count = 0L;
        for (var i = 0; i + 1 < widths.Length;)
        {
            if (DirectObjectFinder.TryGet(widths.Data[i + 1], scanner, out ArrayToken? list))
            {
                count += list.Length;
                i += 2;
                continue;
            }

            if (!DirectObjectFinder.TryGet(widths.Data[i], scanner, out NumericToken? first)
                || !DirectObjectFinder.TryGet(widths.Data[i + 1], scanner, out NumericToken? last))
            {
                break;
            }

            var inRange = Math.Max(0, (long)last.Int - first.Int + 1);
            budget.CheckDeclared(inRange);
            count += inRange;
            i += 2 + valuesInRange;
        }

        budget.TakeSteps(StepsPerValue * count * valuesInRange);
        budget.TakeObjectMemory(count * valuesInRange * WidthCost);
    }
}

/// <summary>Adds up what one part of a font takes.</summary>
internal sealed class FontCost(PdfReadBudget budget, long work)
{
    private const long MaxWork = 2_000_000_000;

    /// <summary>Gets the memory so far, in bytes.</summary>
    public long Bytes { get; private set; }

    /// <summary>Gets the number of small steps so far, over all fonts of the file.</summary>
    public long Work { get; private set; } = work;

    public long BytesLeft => budget.ObjectMemoryLeft - Bytes;

    public PdfReadBudget Budget => budget;

    public void Take(long bytes)
    {
        budget.ThrowIfCancelled();
        Bytes += bytes;
        if (Bytes > budget.ObjectMemoryLeft)
        {
            throw budget.TooManyObjects();
        }
    }

    public void TakeWork(long steps)
    {
        Work += steps;
        CheckWork(Work, budget);
    }

    public static void CheckWork(long work, PdfReadBudget budget)
    {
        budget.ThrowIfCancelled();
        if (work > MaxWork)
        {
            throw budget.TooMuchWork();
        }
    }
}
