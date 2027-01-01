using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace NetIndex.Ingestion.Pdf.Tests.Support;

/// <summary>Builds small PDF files in memory, object by object. A file made with <see cref="WithPage"/> uses numbers 1 to 5.</summary>
internal sealed class PdfFile
{
    public const string Flate = "/Filter/FlateDecode";
    public const string Helvetica = "<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>";
    public const string Hello = "hello world hello";
    public const string HelloContent = "BT /F1 9 Tf (" + Hello + ")Tj ET ";

    private readonly MemoryStream _file = new();
    private readonly SortedDictionary<int, long> _offsets = [];

    public PdfFile() => Write("%PDF-1.7\n");

    /// <summary>Starts a file with one page, whose content is object 5 and whose font is object 3.</summary>
    /// <param name="content">The drawing instructions, or null when the test adds object 5 itself.</param>
    /// <param name="resources">More resources for the page, after its font.</param>
    /// <param name="font">The font, as a dictionary.</param>
    /// <param name="catalog">More entries for the catalog.</param>
    public static PdfFile WithPage(
        string? content = HelloContent, string resources = "", string font = Helvetica, string catalog = "")
    {
        var file = new PdfFile()
            .Add(1, $"<</Type/Catalog/Pages 2 0 R{catalog}>>")
            .Add(2, "<</Type/Pages/Kids[4 0 R]/Count 1>>")
            .Add(3, font)
            .Add(4, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents 5 0 R"
                + $"/Resources<</Font<</F1 3 0 R>>{resources}>>>>");
        return content is null ? file : file.AddStream(5, content);
    }

    /// <summary>Starts a file with a page whose font has a program of its own, object 7.</summary>
    public static PdfFile WithFontProgram(string key, byte[] program, string subtype = "TrueType", string entries = "")
    {
        const string descriptor = "<</Type/FontDescriptor/FontName/AAAAAA+X/Flags 32/FontBBox[0 0 9 9]/ItalicAngle 0"
            + "/Ascent 9/Descent 0/CapHeight 9/StemV 9/";
        return WithPage(font: $"<</Type/Font/Subtype/{subtype}/BaseFont/AAAAAA+X/FirstChar 32/LastChar 32/Widths[500]"
                + "/FontDescriptor 6 0 R/Encoding/WinAnsiEncoding>>")
            .Add(6, descriptor + $"{key} 7 0 R>>")
            .AddStream(7, Pack(program), Flate + entries);
    }

    /// <summary>Starts a file with a page whose font has character codes of two bytes.</summary>
    /// <param name="characterMap">What goes between the start and the end of its character map.</param>
    /// <param name="widths">The list of widths.</param>
    public static PdfFile WithWideFont(string characterMap, string widths = "0 200 500") =>
        WithPage(
            "BT /F1 9 Tf <00480065006C006C006F> Tj ET",
            font: "<</Type/Font/Subtype/Type0/BaseFont/X/Encoding/Identity-H/DescendantFonts[6 0 R]/ToUnicode 8 0 R>>")
            .Add(6, "<</Type/Font/Subtype/CIDFontType2/BaseFont/X/FontDescriptor 7 0 R"
                + $"/CIDSystemInfo<</Registry(Adobe)/Ordering(Identity)/Supplement 0>>/W[{widths}]>>")
            .Add(7, "<</Type/FontDescriptor/FontName/X/Flags 4/FontBBox[0 0 9 9]/ItalicAngle 0/Ascent 9/Descent 0/CapHeight 9/StemV 9>>")
            .AddStream(8, $"begincmap {characterMap} endcmap");

    /// <summary>Makes a file with many pages that share one piece of content.</summary>
    public static PdfFile WithPages(int count, string content)
    {
        var pages = Enumerable.Range(10, count).ToList();
        var file = new PdfFile()
            .Add(1, "<</Type/Catalog/Pages 2 0 R>>")
            .Add(2, $"<</Type/Pages/Count {count}/MediaBox[0 0 612 792]/Resources<</Font<</F1 3 0 R>>>>"
                + $"/Kids[{string.Join(' ', pages.Select(page => $"{page} 0 R"))}]>>")
            .Add(3, Helvetica)
            .AddStream(5, content);
        foreach (var page in pages)
        {
            file.Add(page, "<</Type/Page/Parent 2 0 R/Contents 5 0 R>>");
        }

        return file;
    }

    public static byte[] Bytes(string text) => Encoding.Latin1.GetBytes(text);

    public static byte[] Pack(byte[] data)
    {
        using var packed = new MemoryStream();
        using (var zip = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zip.Write(data);
        }

        return packed.ToArray();
    }

    public PdfFile Add(int number, string body)
    {
        _offsets[number] = _file.Position;
        Write($"{number} 0 obj\n{body}\nendobj\n");
        return this;
    }

    /// <summary>Adds an object as it is, with its own start and end.</summary>
    public PdfFile AddRaw(int number, string text)
    {
        _offsets[number] = _file.Position;
        Write(text);
        return this;
    }

    public PdfFile AddStream(int number, string data, string entries = "") => AddStream(number, Bytes(data), entries);

    public PdfFile AddStream(int number, byte[] data, string entries = "")
    {
        _offsets[number] = _file.Position;
        Write($"{number} 0 obj\n<<{entries}/Length {data.Length}>>\nstream\n");
        _file.Write(data);
        Write("\nendstream\nendobj\n");
        return this;
    }

    /// <summary>Ends the file with a plain list of where its objects are.</summary>
    public byte[] ToBytes(string trailer = "")
    {
        var start = _file.Position;
        var count = _offsets.Keys.Max() + 1;
        Write($"xref\n0 {count}\n0000000000 65535 f \n");
        for (var i = 1; i < count; i++)
        {
            Write(_offsets.TryGetValue(i, out var offset)
                ? string.Create(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n")
                : "0000000000 00000 f \n");
        }

        Write($"trailer\n<</Size {count}/Root 1 0 R{trailer}>>\nstartxref\n{start}\n%%EOF");
        return _file.ToArray();
    }

    /// <summary>Ends the file with that list in a stream.</summary>
    /// <param name="packed">The objects that are in object stream 6, in order.</param>
    /// <param name="size">The number of objects to declare, or null for the real number.</param>
    /// <param name="entries">More entries for the stream.</param>
    /// <param name="padding">Bytes of zero after the list.</param>
    public byte[] ToBytesWithListInStream(int[]? packed = null, string? size = null, string entries = "", int padding = 0)
    {
        var start = _file.Position;
        var number = _offsets.Keys.Max() + 1;
        _offsets[number] = start;
        using var rows = new MemoryStream();
        for (var i = 0; i <= number; i++)
        {
            var place = Array.IndexOf(packed ?? [], i);
            var (kind, value, index) = _offsets.TryGetValue(i, out var offset) ? (1, offset, 0) : place >= 0 ? (2, 6, place) : (0, 0, 0);
            rows.Write([(byte)kind, (byte)(value >> 16), (byte)(value >> 8), (byte)value, (byte)index]);
        }

        rows.Write(new byte[padding]);
        AddStream(
            number,
            Pack(rows.ToArray()),
            $"/Type/XRef/W[1 3 1]/Root 1 0 R/Size {size ?? (number + 1).ToString(CultureInfo.InvariantCulture)}{entries}{Flate}");
        Write($"startxref\n{start}\n%%EOF");
        return _file.ToArray();
    }

    private void Write(string text) => _file.Write(Bytes(text));
}
