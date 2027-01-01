using System.Buffers.Binary;

namespace NetIndex.Ingestion.Pdf.Tests.Support;

/// <summary>Builds the smallest font programs that the library accepts.</summary>
internal static class FontProgram
{
    private const short None = 0;
    private const int Version = 0x10000;

    /// <summary>Makes a TrueType font in which every glyph is as long as the others.</summary>
    public static byte[] TrueType(params byte[][] glyphs)
    {
        var length = glyphs.Max(glyph => glyph.Length);
        var shapes = Join([.. glyphs.Select(glyph => (object)glyph.Concat(new byte[length - glyph.Length]).ToArray())]);
        var places = Join([.. Enumerable.Range(0, glyphs.Length + 1).Select(i => (object)(i * length))]);
        var codes = Enumerable.Range(0, 256).Select(i => (byte)(i % glyphs.Length)).ToArray();
        (string Name, byte[] Data)[] tables =
        [
            ("cmap", Join(None, (short)1, (short)1, None, 12, None, (short)262, None, codes)),
            ("glyf", shapes),
            ("head", Join(Version, Version, 0, 0x5F0F3CF5, None, (short)1000, new byte[16], new byte[8], new byte[6], (short)1, None)),
            ("hhea", Join(Version, (short)9, new byte[28], (short)1)),
            ("hmtx", Join((short)500, new byte[2 * glyphs.Length])),
            ("loca", places),
            ("maxp", Join(Version, (short)glyphs.Length, new byte[26])),
        ];
        var header = new List<object> { Version, (short)tables.Length, None, None, None };
        var offset = 12 + (16 * tables.Length);
        foreach (var (name, data) in tables)
        {
            header.AddRange([PdfFile.Bytes(name), 0, offset, data.Length]);
            offset += data.Length;
        }

        return Join([.. header, .. tables.Select(table => table.Data)]);
    }

    /// <summary>A glyph that is composed of other glyphs.</summary>
    public static byte[] Composed(params int[] parts) => Join(
        [
            (short)-1, new byte[8],
            .. parts.SelectMany((part, i) => new object[] { (short)(i < parts.Length - 1 ? 0x22 : 2), (short)part, None }),
        ]);

    /// <summary>A glyph of one line with many points, all at the same place and written down as one point that repeats.</summary>
    public static byte[] Points(int count)
    {
        const byte samePlaceRepeated = 0x38;
        var flags = Enumerable.Repeat(new byte[] { samePlaceRepeated, 255 }, (count / 256) + 1).SelectMany(flag => flag).ToArray();
        return Join((short)1, new byte[8], (short)(count - 1), None, flags);
    }

    /// <summary>Makes a compact font with one glyph, used twice, and subroutines that all glyphs share.</summary>
    public static byte[] Compact(byte[] glyph, params byte[][] subroutines)
    {
        static byte[] Top(int offset) => List(Join((byte)29, offset, (byte)17));
        var start = Join((byte)1, (byte)0, (byte)4, (byte)2, List(PdfFile.Bytes("X")));
        var end = Join(None, List(subroutines));
        return Join(start, Top(start.Length + Top(0).Length + end.Length), end, List(glyph, glyph));
    }

    private static byte[] List(params byte[][] items)
    {
        if (items.Length == 0)
        {
            return Join(None);
        }

        var places = new List<object> { (short)items.Length, (byte)2, (short)1 };
        var end = 1;
        foreach (var item in items)
        {
            end += item.Length;
            places.Add((short)end);
        }

        return Join([.. places, .. items]);
    }

    private static byte[] Join(params object[] values)
    {
        using var joined = new MemoryStream();
        Span<byte> number = stackalloc byte[4];
        foreach (var value in values)
        {
            switch (value)
            {
                case byte one:
                    joined.WriteByte(one);
                    break;
                case short two:
                    BinaryPrimitives.WriteInt16BigEndian(number, two);
                    joined.Write(number[..2]);
                    break;
                case int four:
                    BinaryPrimitives.WriteInt32BigEndian(number, four);
                    joined.Write(number);
                    break;
                case byte[] many:
                    joined.Write(many);
                    break;
            }
        }

        return joined.ToArray();
    }
}
