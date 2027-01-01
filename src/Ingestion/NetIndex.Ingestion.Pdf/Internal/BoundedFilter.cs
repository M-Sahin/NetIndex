using System.IO.Compression;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Util;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>A filter of the library that is only used after counting, without keeping it, what the stream unpacks to.</summary>
/// <param name="inner">The library's filter, or <see langword="null"/> for a stream that isn't packed.</param>
/// <param name="budget">Where the unpacked bytes are counted.</param>
/// <param name="use">What the stream is for.</param>
/// <param name="graph">Where the objects in the stream are noted, when this is the last filter of an object stream.</param>
internal sealed class BoundedFilter(
    IFilter? inner,
    PdfReadBudget budget,
    StreamUse use,
    PdfObjectGraph? graph = null) : IFilter
{
    /// <summary>A stream up to this size is kept while it is counted, so that it is unpacked only once.</summary>
    private const int KeepUpTo = 1024 * 1024;

    /// <summary>The longest list of codes that the LZW filter may make without starting a new one; the format needs 4,096.</summary>
    private const int MaxLzwCodes = 1_000_000;

    public bool IsSupported => inner?.IsSupported ?? true;

    public BoundedFilter ForContent() => new(inner, budget, StreamUse.Content, graph);

    public Memory<byte> Decode(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
    {
        var output = Unpack(input, streamDictionary, filterProvider, filterIndex);
        if (use == StreamUse.Content)
        {
            budget.TakeContent(output.Length);
        }

        if (graph is not null)
        {
            ObjectStreams.Read(streamDictionary, output, budget, graph);
        }

        return output;
    }

    private Memory<byte> Unpack(Memory<byte> input, DictionaryToken streamDictionary, IFilterProvider filterProvider, int filterIndex)
    {
        if (inner is null)
        {
            return input;
        }

        var parameters = DecodeParameterResolver.GetFilterParameters(streamDictionary, filterIndex);
        var meter = budget.StartStream(use);
        switch (inner)
        {
            case FlateFilter:
                var hasPredictor = CheckPredictor(parameters);
                if (!TryMeasureFlate(input, meter, out var length, out var kept))
                {
                    // What the library does with damaged data.
                    return input;
                }

                if (!hasPredictor)
                {
                    return kept ?? Inflate(input, length);
                }

                break;
            case LzwFilter:
                CheckPredictor(parameters);
                MeasureLzw(input.Span, parameters.GetIntOrDefault(NameToken.EarlyChange, 1) == 1, meter);
                break;
            case RunLengthFilter:
                MeasureRunLength(input.Span, meter);
                break;
            case Ascii85Filter:
                MeasureAscii85(input.Span, meter);
                break;
            case AsciiHexDecodeFilter:
                meter.Take(input.Length / 2);
                break;
            case CcittFaxDecodeFilter:
                var columns = parameters.GetIntOrDefault(NameToken.Columns, 1728);
                var rows = Math.Max(
                    parameters.GetIntOrDefault(NameToken.Rows),
                    streamDictionary.GetIntOrDefault(NameToken.Height, NameToken.H));
                budget.CheckDeclared(columns);
                meter.Take(Math.Max(0, (columns + 7L) / 8 * rows));
                break;
        }

        return inner.Decode(input, streamDictionary, filterProvider, filterIndex);
    }

    private static Stream OpenFlate(Memory<byte> input)
    {
        ReadOnlyMemory<byte> data = input[Math.Min(2, input.Length)..];
        return new DeflateStream(data.AsReadOnlyMemoryStream(), CompressionMode.Decompress);
    }

    private static bool TryMeasureFlate(
        Memory<byte> input, PdfReadBudget.StreamMeter meter, out int length, out byte[]? kept)
    {
        length = 0;
        kept = null;
        using var flate = OpenFlate(input);
        using var copy = new MemoryStream();
        var buffer = new byte[16 * 1024];
        try
        {
            int count;
            while ((count = flate.Read(buffer, 0, buffer.Length)) > 0)
            {
                meter.Take(count);
                length = checked(length + count);
                if (length <= KeepUpTo)
                {
                    copy.Write(buffer, 0, count);
                }
            }
        }
        catch (InvalidDataException)
        {
            return false;
        }

        if (copy.Length == length)
        {
            kept = copy.ToArray();
        }

        return true;
    }

    private static byte[] Inflate(Memory<byte> input, int length)
    {
        var output = new byte[length];
        using var flate = OpenFlate(input);
        flate.ReadExactly(output);
        return output;
    }

    /// <summary>Follows the library's LZW filter, but only keeps the length of each code.</summary>
    private void MeasureLzw(ReadOnlySpan<byte> input, bool isEarlyChange, PdfReadBudget.StreamMeter meter)
    {
        const int clear = 256;
        const int end = 257;
        var lengths = new List<int>();
        var extra = isEarlyChange ? 0 : 1;
        long position = 0;
        int previous, width;
        Clear();
        while (position + width <= input.Length * 8L)
        {
            var code = 0;
            for (var bit = 0; bit < width; bit++, position++)
            {
                code = (code << 1) | ((input[(int)(position >> 3)] >> (7 - (int)(position & 7))) & 1);
            }

            if (code == clear)
            {
                Clear();
                continue;
            }

            if (code == end || (code >= lengths.Count && previous < 0))
            {
                return;
            }

            var isKnown = code < lengths.Count;
            var added = previous < 0 ? 0 : lengths[previous] + 1;
            meter.Take(isKnown ? lengths[code] : added);
            if (previous >= 0)
            {
                lengths.Add(added);
                if (lengths.Count > MaxLzwCodes)
                {
                    throw budget.Fixed("packs a stream with a longer list of codes", MaxLzwCodes);
                }
            }

            previous = code;
            var count = lengths.Count - extra;
            width = count < 511 ? 9 : count < 1023 ? 10 : count < 2047 ? 11 : 12;
        }

        void Clear()
        {
            lengths.Clear();
            lengths.AddRange(Enumerable.Repeat(1, end + 1));
            previous = -1;
            width = 9;
        }
    }

    private static void MeasureRunLength(ReadOnlySpan<byte> input, PdfReadBudget.StreamMeter meter)
    {
        const byte endOfData = 128;
        for (var i = 0; i < input.Length && input[i] != endOfData;)
        {
            var isCopy = input[i] < endOfData;
            meter.Take(isCopy ? input[i] + 1 : 257 - input[i]);
            i += isCopy ? input[i] + 2 : 2;
        }
    }

    private static void MeasureAscii85(ReadOnlySpan<byte> input, PdfReadBudget.StreamMeter meter)
    {
        var fourZeros = input.Count((byte)'z');
        meter.Take((4L * fourZeros) + input.Length - fourZeros);
    }

    /// <summary>Checks the rows that the library makes room for, before it does.</summary>
    /// <returns>Whether the unpacked bytes still have to be worked out from the rows.</returns>
    private bool CheckPredictor(DictionaryToken parameters)
    {
        var predictor = parameters.GetIntOrDefault(NameToken.Predictor, -1);
        if (predictor <= 1)
        {
            return false;
        }

        var colours = Math.Min(parameters.GetIntOrDefault(NameToken.Colors, 1), 32);
        var bits = parameters.GetIntOrDefault(NameToken.BitsPerComponent, 8);
        var columns = parameters.GetIntOrDefault(NameToken.Columns, 1);
        budget.CheckDeclared(Math.Abs((double)colours * bits * columns / 8));

        // The library rounds like this. From ten on, a byte in front of each row keeps it going.
        const int firstWithRowByte = 10;
        if (((columns * colours * bits) + 7) / 8 == 0 && predictor < firstWithRowByte)
        {
            throw budget.Refuse("The PDF file has a stream with rows of no length, so reading it would never end.");
        }

        return true;
    }
}
