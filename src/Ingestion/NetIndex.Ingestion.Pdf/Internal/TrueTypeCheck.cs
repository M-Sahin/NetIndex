using System.Buffers.Binary;
using System.Text;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.TrueType;
using UglyToad.PdfPig.Fonts.TrueType.Parser;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Counts the points of the glyphs in a TrueType font, where a glyph can be composed of other glyphs.</summary>
/// <remarks>The library reads zeros where a font ends too early, so that is done here as well.</remarks>
internal sealed class TrueTypeCheck(ReadOnlyMemory<byte> font, FontCost cost)
{
    /// <summary>How deep glyphs may be composed of other composed glyphs; fonts have a few levels at most.</summary>
    private const int MaxDepth = 1_000;

    private const int ItemCost = 100;
    private const int PointCost = 8;
    private const int GlyphHeaderBytes = 10;
    private const long Unknown = -1;
    private const long InProgress = -2;

    private readonly Dictionary<string, (long Offset, long Length)> _tables = new(StringComparer.OrdinalIgnoreCase);
    private ReadOnlyMemory<byte> _glyphData;
    private long[] _points = [];
    private long[] _contours = [];
    private long[] _composites = [];

    public void Run()
    {
        var count = Short(font, 4);
        for (var i = 0; i < count; i++)
        {
            var entry = 12 + (16 * i);
            var tag = Encoding.UTF8.GetString(font.Span.Slice(entry, 4));
            var length = Long(font, entry + 12);
            if (length > 0 || tag.Equals("glyf", StringComparison.OrdinalIgnoreCase))
            {
                _tables[tag] = (Long(font, entry + 8), length);
            }
        }

        var isCompact = _tables.ContainsKey("cff ");
        if (isCompact)
        {
            CheckCompactFont(Copy("cff "));
        }

        CheckNames();
        CheckCodes();
        if (!isCompact && _tables.ContainsKey("head") && _tables.ContainsKey("maxp") && _tables.ContainsKey("loca")
            && _tables.ContainsKey("glyf"))
        {
            // The glyphs are read later. In a font with a damaged table it never gets that far, because this fails.
            TrueTypeFontParser.Parse(new TrueTypeDataBytes(new MemoryInputBytes(font)));
            CheckGlyphs();
        }
    }

    private static int Short(ReadOnlyMemory<byte> data, long offset) =>
        offset + 2 <= data.Length ? BinaryPrimitives.ReadUInt16BigEndian(data.Span[(int)offset..]) : 0;

    private static long Long(ReadOnlyMemory<byte> data, long offset) =>
        offset + 4 <= data.Length ? BinaryPrimitives.ReadUInt32BigEndian(data.Span[(int)offset..]) : 0;

    private void CheckCompactFont(ReadOnlyMemory<byte> data)
    {
        try
        {
            CompactFontCheck.Run(data, cost);
        }
        catch (Exception exception) when (ObjectStreams.IsDamage(exception))
        {
            // The library goes on with the other tables too.
        }
    }

    /// <summary>Gets a whole table, with zeros at the end if the font has less than the table's length.</summary>
    private ReadOnlyMemory<byte> Copy(string tag)
    {
        var (offset, length) = _tables[tag];
        var available = font[(int)Math.Min(offset, font.Length)..];
        if (length <= available.Length)
        {
            return available[..(int)length];
        }

        cost.Budget.CheckDeclared(length - available.Length);
        var copy = new byte[length];
        available.CopyTo(copy);
        return copy;
    }

    /// <summary>Counts the texts in the font, which can all be the same bytes.</summary>
    private void CheckNames()
    {
        if (!_tables.TryGetValue("name", out var table))
        {
            return;
        }

        var count = Short(font, table.Offset + 2);
        var texts = table.Offset + Short(font, table.Offset + 4);
        for (var i = 0; i < count; i++)
        {
            var record = table.Offset + 6 + (12L * i);
            var length = Short(font, record + 8);
            cost.TakeWork(length);
            if (texts + Short(font, record + 10) + length <= font.Length)
            {
                cost.Take(ItemCost + (2L * length));
            }
        }
    }

    /// <summary>Counts the lists that map characters to glyphs, which can also be at the same place.</summary>
    private void CheckCodes()
    {
        if (!_tables.TryGetValue("cmap", out var table))
        {
            return;
        }

        var count = Short(font, table.Offset + 2);
        for (var i = 0; i < count; i++)
        {
            var part = table.Offset + Long(font, table.Offset + 4 + (8 * i) + 4);
            if (part > font.Length)
            {
                throw new InvalidDataException();
            }

            cost.Take(ItemCost);
            switch (Short(font, part))
            {
                case 0:
                    cost.Take(Short(font, part + 2));
                    break;
                case 2:
                    CheckCodesOfTwoBytes(part + 6);
                    break;
                case 4:
                    var ranges = Short(font, part + 6) / 2;
                    var others = Short(font, part + 2) - (16 + (8L * ranges));
                    cost.Take(others >= 0 ? others + (16L * ranges) : throw new InvalidDataException());
                    break;
                case 6:
                    cost.Take(2L * Short(font, part + 8));
                    break;
            }
        }
    }

    private void CheckCodesOfTwoBytes(long offset)
    {
        const int highBytes = 256;
        var ranges = 1;
        for (var i = 0; i < highBytes; i++)
        {
            ranges = Math.Max(ranges, (Short(font, offset + (2 * i)) / 8) + 1);
        }

        for (var i = 0; i < ranges; i++)
        {
            cost.TakeWork(10L * Short(font, offset + (2 * highBytes) + (8 * i) + 2));
        }
    }

    private void CheckGlyphs()
    {
        var isLong = Short(font, _tables["head"].Offset + 50) != 0;
        var count = Short(font, _tables["maxp"].Offset + 4);
        var places = _tables["loca"].Offset;
        _glyphData = Copy("glyf");
        _points = new long[count];
        _contours = new long[count];
        _composites = new long[count];
        long Place(int index) => isLong ? Long(font, places + (4L * index)) : 2L * Short(font, places + (2L * index));
        for (var i = 0; i < count; i++)
        {
            var place = Place(i);
            if (Place(i + 1) <= place || place >= _glyphData.Length)
            {
                continue;
            }

            var contours = (short)Short(_glyphData, place);
            if (contours < 0)
            {
                _points[i] = Unknown;
                _composites[i] = place + GlyphHeaderBytes;
            }
            else if (contours > 0)
            {
                var end = place + GlyphHeaderBytes + (2L * contours);
                _points[i] = Short(_glyphData, end - 2) + 1;
                _contours[i] = contours;
                cost.Take(ItemCost + (2L * contours) + Short(_glyphData, end) + (_points[i] * PointCost));
            }
        }

        for (var i = 0; i < count; i++)
        {
            CountPoints(i, depth: 0);
        }
    }

    private long CountPoints(int glyph, int depth)
    {
        if (_points[glyph] >= 0)
        {
            return _points[glyph];
        }

        if (_points[glyph] == InProgress)
        {
            throw cost.Budget.Endless("a glyph in a font");
        }

        if (depth == MaxDepth)
        {
            throw cost.Budget.TooDeep(MaxDepth);
        }

        _points[glyph] = InProgress;
        var points = 0L;
        var contours = 0L;
        var at = _composites[glyph];
        int flags;
        do
        {
            flags = Short(_glyphData, at);
            var part = Short(_glyphData, at + 2);
            at += 4;
            if (part >= _points.Length)
            {
                // The library doesn't skip the position of such a part.
                continue;
            }

            var partPoints = CountPoints(part, depth + 1);
            at += (flags & 1) != 0 ? 4 : 2;
            at += (flags & 8) != 0 ? 2 : (flags & 0x40) != 0 ? 4 : (flags & 0x80) != 0 ? 8 : 0;
            if ((flags & 2) != 0)
            {
                // Every part is merged into a copy of all the parts before it.
                points += partPoints;
                contours += _contours[part];
                cost.TakeWork(points + contours + 1);
                cost.Take(0);
            }
        }
        while ((flags & 0x20) != 0);

        cost.Take(ItemCost + (points * PointCost));
        _contours[glyph] = contours;
        return _points[glyph] = points;
    }
}
