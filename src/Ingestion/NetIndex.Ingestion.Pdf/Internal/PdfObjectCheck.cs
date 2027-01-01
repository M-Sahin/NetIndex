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
/// there is one, because a file can send the library to any place in it.
/// </remarks>
internal sealed class PdfObjectCheck(ReadOnlyMemory<byte> file, PdfReadBudget budget, PdfObjectGraph graph)
{
    /// <summary>How deep the library nests values.</summary>
    public const int MaxNesting = 256;

    private const long MaxObjectMemory = 128 * 1024 * 1024;

    private readonly MemoryInputBytes _bytes = new(file);
    private readonly List<(DictionaryToken Dictionary, int Start)> _objectStreams = [];
    private bool _isEncrypted;
    private long _work;
    private long _rows;

    public void Run()
    {
        FindAll("obj"u8, static (check, index) =>
        {
            if (!check.EndsAt("end"u8, index))
            {
                check.Read(index + "obj"u8.Length, check.ReadNumber(index));
            }
        });

        // An object normally ends after its stream; if it goes on, that is what counts.
        FindAll("endstream"u8, static (check, index) =>
        {
            var next = index + "endstream"u8.Length;
            if (!check.Skip(next).StartsWith("endobj"u8))
            {
                check.Read(next, number: null);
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
            }

            start++;
        }
    }

    private bool EndsAt(ReadOnlySpan<byte> word, int index) => file.Span[..index].EndsWith(word);

    private ReadOnlySpan<byte> Skip(int start)
    {
        while (start < file.Length && IsSpace(file.Span[start]))
        {
            start++;
        }

        return file.Span[start..];
    }

    /// <summary>Reads the number and the generation in front of an object, or nothing if they are written in an unusual way.</summary>
    private IndirectReference? ReadNumber(int end)
    {
        var generation = ReadDigits(ref end, needsSpace: false);
        var number = ReadDigits(ref end, needsSpace: true);
        var isPlain = end < 0 || file.Span[end] is not ((byte)'.' or (byte)'+' or (byte)'-');
        return isPlain && number is >= 0 and <= int.MaxValue && generation is >= 0 and <= ushort.MaxValue
            ? new IndirectReference(number, (int)generation)
            : null;
    }

    private long ReadDigits(ref int end, bool needsSpace)
    {
        // The end is where the next word starts at first, and the last byte that wasn't used afterwards.
        var last = needsSpace ? end : end - 1;
        var hasSpace = false;
        while (last >= 0 && IsSpace(file.Span[last]))
        {
            last--;
            hasSpace = true;
        }

        var first = last;
        while (first >= 0 && file.Span[first] is >= (byte)'0' and <= (byte)'9')
        {
            first--;
        }

        end = first;
        return (hasSpace || !needsSpace) && Utf8Parser.TryParse(file.Span[(first + 1)..(last + 1)], out long value, out _) ? value : -1;
    }

    /// <summary>Reads the values of an object until its end or its stream.</summary>
    private void Read(int start, IndirectReference? number)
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
                    graph.Add(number, new IndirectReferenceToken(new IndirectReference(of.Long, generation.Int)));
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
                    graph.Add(number, found);
                    dictionary = found;
                    break;
                case ArrayToken:
                    graph.Add(number, token);
                    break;
            }

            beforeLast = last;
            last = token;
        }
    }

    private IEnumerable<IToken> Tokens(int start)
    {
        var input = new CountingInput(
            _bytes, MaxObjectMemory, () => budget.Fixed("has an object that takes more bytes of memory", MaxObjectMemory));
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
            }

            budget.ThrowIfCancelled();
            if (_work > GuardedFileStream.MaxWork(file.Length))
            {
                throw budget.TooMuchWork();
            }

            yield return scanner.CurrentToken;
        }
    }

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
