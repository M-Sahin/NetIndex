using System.Buffers.Text;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Looks at the objects of a file before the library opens it.</summary>
/// <remarks>
/// Opening a file already follows its trees of pages and names, and unpacks its lists of objects with the library's own
/// filters. What those would cost is found out here. An object is looked for everywhere, also where the file doesn't say that
/// there is one, because a file can send the library to any place in it. So what is found may be the middle of a picture or
/// another file, and it only counts once the library reads that place (<see cref="PdfObjectGraph.OnRead"/>).
/// </remarks>
internal sealed class PdfObjectCheck(ReadOnlyMemory<byte> file, PdfReadBudget budget, PdfObjectGraph graph)
{
    /// <summary>How deep the library nests values.</summary>
    public const int MaxNesting = 256;

    private const int MaxObjectMemory = 32 * 1024 * 1024;

    /// <summary>A file whose parts are read once needs no more than its length; only parts inside each other need more.</summary>
    private const long SpareWork = 64 * 1024 * 1024;

    private readonly MemoryInputBytes _bytes = new(file);
    private readonly List<(DictionaryToken Dictionary, int Start)> _objectStreams = [];
    private bool _isEncrypted;
    private long _work;
    private long _rows;
    private int _cost;
    private bool _isTooCostly;

    public void Run()
    {
        FindAll("obj"u8, static (check, index) =>
        {
            if (!check.IsInsideWord(index))
            {
                check.Read(index + "obj"u8.Length, check.ReadNumber(index), readAt: index + "ob"u8.Length);
            }
        });

        // An object normally ends after its stream; if it goes on, that is what counts.
        FindAll("endstream"u8, static (check, index) =>
        {
            var next = index + "endstream"u8.Length;
            if (!check.Skip(next).StartsWith("endobj"u8))
            {
                check.Read(next, number: null, readAt: null);
            }
        });

        FindTrailers();
        foreach (var (dictionary, start) in _objectStreams)
        {
            if (_isEncrypted)
            {
                throw budget.Refuse(
                    "The PDF file is encrypted and has objects in a stream that isn't compressed, so they can't be checked.");
            }

            ObjectStreams.Read(dictionary, file[start..], budget, graph);
        }

        graph.Check();
    }

    private static bool IsSpace(byte value) => value is 0 or 9 or 10 or 12 or 13 or 32;

    private void FindAll(ReadOnlySpan<byte> word, Action<PdfObjectCheck, int> use)
    {
        for (var start = 0; ;)
        {
            var found = file.Span[start..].IndexOf(word);
            if (found < 0)
            {
                return;
            }

            use(this, start + found);
            start += found + word.Length;
        }
    }

    private void FindTrailers()
    {
        const string word = "trailer";
        for (var start = 0; ;)
        {
            var found = file.Span[start..].IndexOfAny((byte)'t', (byte)'T');
            if (found < 0)
            {
                return;
            }

            start += found;
            if (file.Length - start >= word.Length && Ascii.EqualsIgnoreCase(file.Span.Slice(start, word.Length), word))
            {
                foreach (var token in Tokens(start + word.Length))
                {
                    if (token is not CommentToken)
                    {
                        NoteEncryption(token);
                        break;
                    }
                }

                if (_isTooCostly)
                {
                    throw TooCostly();
                }
            }

            start++;
        }
    }

    /// <summary>Whether a letter comes right before, unless that is the exponent of a number.</summary>
    private bool IsInsideWord(int index) =>
        index > 0 && char.IsAsciiLetter((char)file.Span[index - 1]) && file.Span[index - 1] is not ((byte)'e' or (byte)'E');

    private bool IsAfterNumberOrSpace(int index) =>
        index > 0 && (IsSpace(file.Span[index - 1]) || file.Span[index - 1] is >= (byte)'0' and <= (byte)'9');

    private ReadOnlySpan<byte> Skip(int start)
    {
        while (start < file.Length && IsSpace(file.Span[start]))
        {
            start++;
        }

        return file.Span[start..];
    }

    /// <summary>Reads the number and the generation in front of an object, or nothing if they are written in an unusual way.</summary>
    private IndirectReference? ReadNumber(int end) =>
        ReadNumberBefore(ref end) is { } generation and <= ushort.MaxValue && end > 0 && IsSpace(file.Span[end - 1])
            && ReadNumberBefore(ref end) is { } number
            ? new IndirectReference(number, (int)generation)
            : null;

    /// <summary>Reads a number that ends before the given place, apart from spaces, and moves the place to its start.</summary>
    private long? ReadNumberBefore(ref int end)
    {
        var last = end;
        while (last > 0 && IsSpace(file.Span[last - 1]))
        {
            last--;
        }

        if (file.Span[last..end].IndexOfAny((byte)'\r', (byte)'\n') >= 0)
        {
            // What looks like a number may be the end of a comment.
            var line = file.Span[..last];
            if (line[(line.LastIndexOfAny((byte)'\r', (byte)'\n') + 1)..].Contains((byte)'%'))
            {
                return null;
            }
        }

        var first = last;
        while (first > 0 && file.Span[first - 1] is (>= (byte)'0' and <= (byte)'9') or (byte)'.' or (byte)'+' or (byte)'-')
        {
            first--;
        }

        var isExponent = first > 1 && file.Span[first - 1] is (byte)'e' or (byte)'E' && file.Span[first - 2] is (>= (byte)'0' and <= (byte)'9') or (byte)'.';
        end = first;
        return !isExponent && Utf8Parser.TryParse(file.Span[first..last], out double value, out var length) && length == last - first
            && value is >= 0 and <= int.MaxValue
            ? (long)value
            : null;
    }

    /// <summary>Reads the values of an object until its end or its stream.</summary>
    /// <param name="start">Where the values start.</param>
    /// <param name="number">The number of the object, if it can be read.</param>
    /// <param name="readAt">The last byte of the word that starts the object, or nothing when it counts in any case.</param>
    private void Read(int start, IndirectReference? number, int? readAt)
    {
        ReadValues(start, number, readAt);
        if (_isTooCostly)
        {
            if (readAt is { } place && number is null && !IsAfterNumberOrSpace(place - "ob"u8.Length))
            {
                // In the data of a picture these letters turn up by chance. The library looks at them, but reads no object there.
                _cost = 0;
            }
            else
            {
                graph.Refuse(readAt, TooCostly);
            }
        }

        if (readAt is { } at)
        {
            graph.AddCost(at, _cost);
        }
    }

    private void ReadValues(int start, IndirectReference? number, int? readAt)
    {
        IToken? beforeLast = null;
        IToken? last = null;
        DictionaryToken? dictionary = null;
        foreach (var token in Tokens(start))
        {
            switch (token)
            {
                case CommentToken:
                    continue;
                case OperatorToken { Data: "R" } when beforeLast is NumericToken of && last is NumericToken generation:
                    graph.Add(number, new IndirectReferenceToken(new IndirectReference(of.Long, generation.Int)), readAt);
                    break;
                case OperatorToken word when word.Data == "obj" || word.Data.EndsWith("endobj", StringComparison.Ordinal)
                    || word.Data.EndsWith("xref", StringComparison.Ordinal):
                    return;
                case OperatorToken word when word.Data.EndsWith("stream", StringComparison.Ordinal) && dictionary is not null:
                    NoteObjectStream(dictionary);
                    return;
                case DictionaryToken found:
                    NoteEncryption(found);
                    CheckList(found);
                    graph.Add(number, found, readAt);
                    dictionary = found;
                    break;
                case ArrayToken:
                    graph.Add(number, token, readAt);
                    break;
            }

            beforeLast = last;
            last = token;
        }
    }

    private IEnumerable<IToken> Tokens(int start)
    {
        _isTooCostly = false;
        _cost = 0;
        var input = new CountingInput(_bytes, MaxObjectMemory, () =>
        {
            _isTooCostly = true;
            return new InvalidDataException();
        });
        var scanner = new CoreTokenScanner(input, usePdfDocEncoding: true, new StackDepthGuard(MaxNesting), useLenientParsing: true);
        scanner.Seek(start);
        while (true)
        {
            var before = input.Work;
            try
            {
                if (!scanner.MoveNext())
                {
                    yield break;
                }
            }
            catch (Exception exception) when (ObjectStreams.IsDamage(exception))
            {
                // The library can't read it either.
                yield break;
            }
            finally
            {
                _work += input.Work - before;
                _cost = (int)Math.Min(input.Cost, MaxObjectMemory);
            }

            budget.ThrowIfCancelled();
            if (_work > SpareWork + (2L * file.Length))
            {
                throw budget.TooMuchWork();
            }

            yield return scanner.CurrentToken;
        }
    }

    private Exception TooCostly() => budget.Fixed("has an object that takes more bytes of memory", MaxObjectMemory);

    private void NoteEncryption(IToken token) =>
        _isEncrypted |= token is DictionaryToken dictionary && dictionary.Data.ContainsKey("Encrypt");

    /// <summary>Notes an object stream that isn't packed; the library hands the others to the filters.</summary>
    private void NoteObjectStream(DictionaryToken dictionary)
    {
        if (ObjectStreams.IsObjectStream(dictionary) && !dictionary.Data.ContainsKey("Filter") && !dictionary.Data.ContainsKey("F"))
        {
            // The data starts after the end of the line.
            var start = (int)_bytes.CurrentOffset;
            var lineEnd = file.Span[Math.Max(0, start - 1)..].IndexOfAny((byte)'\r', (byte)'\n');
            if (lineEnd >= 0)
            {
                start += lineEnd;
                start += file.Span[start - 1] == '\r' && start < file.Length && file.Span[start] == '\n' ? 1 : 0;
                _objectStreams.Add((dictionary, start));
            }
        }
    }

    /// <summary>Checks a list of objects, which the library unpacks without asking for a filter.</summary>
    private void CheckList(DictionaryToken dictionary)
    {
        if (!dictionary.TryGet(NameToken.Type, out NameToken? type) || type != NameToken.Xref
            || !dictionary.TryGet(NameToken.W, out ArrayToken? widths) || widths is null)
        {
            return;
        }

        var (from, to) = FindData((int)_bytes.CurrentOffset);
        if (to <= from)
        {
            return;
        }

        try
        {
            long count = 0;
            if (dictionary.TryGet(NameToken.Index, out ArrayToken? index) && index is not null)
            {
                for (var i = 1; i < index.Length; i += 2)
                {
                    count += Math.Max(0, ((NumericToken)index[i]).Int);
                }
            }
            else if (dictionary.TryGet(NameToken.Size, out NumericToken? size) && size is not null)
            {
                count = size.Int;
            }

            budget.CheckDeclared(count);
            double rowLength = 0;
            for (var i = 0; i < Math.Min(3, widths.Length); i++)
            {
                rowLength += Math.Abs((double)((NumericToken)widths[i]).Int);
            }

            budget.CheckDeclared(rowLength);
            var data = new StreamToken(dictionary, file[from..to].ToArray()).Decode(new BoundedFilters(budget, StreamUse.Other));
            _rows += Math.Min(count, rowLength < 1 ? 0 : data.Length / (long)rowLength);
            budget.CheckDeclared(_rows);
        }
        catch (Exception exception) when (ObjectStreams.IsDamage(exception))
        {
            // The library ignores a list that it can't read, and looks for the objects itself.
        }
    }

    /// <summary>Finds the data of a list of objects in the way the library does.</summary>
    private (int From, int To) FindData(int start)
    {
        var bytes = file.Span;
        var at = start - 1;
        while (at >= 0 && at < bytes.Length && bytes[at] == '>')
        {
            at++;
        }

        var from = start;
        var isBeforeData = at >= 0 && at < bytes.Length && IsLineSpace(bytes[at]);
        for (; at >= 0 && at < bytes.Length; at++)
        {
            _work++;
            if (!IsLineSpace(bytes[at]))
            {
                isBeforeData = false;
                continue;
            }

            if (isBeforeData)
            {
                from = at + 1;
            }

            if (EndsAfter("endstream"u8, at, start))
            {
                return (from, at - "endstream"u8.Length);
            }

            if (EndsAfter("stream"u8, at, start))
            {
                from = at + 1;
                isBeforeData = true;
            }
            else if (EndsAfter("endobj"u8, at, start))
            {
                return (from, at - "endobj"u8.Length);
            }
        }

        return (0, 0);

        static bool IsLineSpace(byte value) => value is 32 or 13 or 10;
    }

    private bool EndsAfter(ReadOnlySpan<byte> word, int at, int start) =>
        at - word.Length >= start - 1 && file.Span[..at].EndsWith(word);
}
