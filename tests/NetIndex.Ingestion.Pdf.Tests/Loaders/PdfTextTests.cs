using System.Text;
using FluentAssertions;
using NetIndex.Ingestion.Pdf.Loaders;
using NetIndex.Ingestion.Pdf.Options;
using NetIndex.Ingestion.Pdf.Tests.Support;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace NetIndex.Ingestion.Pdf.Tests.Loaders;

/// <summary>
/// The loader reads pages with less of the library than the library's own page does. The text has to be the same.
/// </summary>
public sealed class PdfTextTests
{
    /// <summary>The text is what the library's own text extractor makes of its own pages.</summary>
    /// <param name="kind">What the file shows.</param>
    [Theory]
    [InlineData("fixture")]
    [InlineData("encrypted")]
    [InlineData("rotated text")]
    [InlineData("rotated pages")]
    [InlineData("columns")]
    [InlineData("forms")]
    [InlineData("spacing")]
    [InlineData("fonts")]
    [InlineData("accents")]
    [InlineData("content in pieces")]
    [InlineData("font from a graphics state")]
    public async Task LoadAsync_ReadsTheSameTextAsTheLibraryAsync(string kind)
    {
        var file = kind switch
        {
            "fixture" => Fixture(),
            "encrypted" => EncryptedFile.Readable,
            _ => Make(kind).ToBytes(),
        };

        await using var stream = new MemoryStream(file);
        var loader = new PdfDocumentLoader(MsOptions.Create(new PdfDocumentLoaderOptions { MinimumTextPerPageThreshold = 0 }));
        var content = (await loader.LoadAsync(stream)).Content;

        content.Trim().Should().NotBeEmpty();
        content.Should().Be(TextOfTheLibrary(file));
    }

    private static string TextOfTheLibrary(byte[] file)
    {
        using var document = PdfDocument.Open(file);
        var text = new StringBuilder();
        foreach (var page in document.GetPages())
        {
            text.AppendLine(ContentOrderTextExtractor.GetText(page));
        }

        return text.ToString();
    }

    private static byte[] Fixture()
    {
        var assembly = typeof(PdfTextTests).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith("sample-two-page.pdf", StringComparison.Ordinal));
        using var resource = assembly.GetManifestResourceStream(name)!;
        using var copy = new MemoryStream();
        resource.CopyTo(copy);
        return copy.ToArray();
    }

    private static PdfFile Make(string kind) => kind switch
    {
        "rotated text" => PdfFile.WithPage(
            "BT /F1 12 Tf 50 700 Td (flat)Tj 0 1 -1 0 300 300 Tm (up)Tj (wards)Tj 0.7 0.7 -0.7 0.7 100 100 Tm (slanted text)Tj "
            + "0 -14 Td (next line)Tj -1 0 0 -1 400 400 Tm (upside down)Tj ET"),
        "rotated pages" => PdfFile.WithPage()
            .Add(4, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/CropBox[20 20 500 700]/Rotate 90/UserUnit 2"
                + "/Resources<</Font<</F1 3 0 R>>>>/Contents 5 0 R>>"),
        "columns" => PdfFile.WithPage(
            "BT /F1 10 Tf 12 TL 50 700 Td (left one)Tj T* (left two)Tj ET BT /F1 10 Tf 12 TL 300 700 Td (right one)Tj T* (right two)Tj ET "
            + "BT /F1 10 Tf 50 650 Td (cell)Tj 100 0 Td (cell)Tj 2 0 Td (near)Tj 0 -40 Td (far below)Tj ET"),
        "forms" => PdfFile.WithPage(
            "BT /F1 9 Tf 50 700 Td (before)Tj ET q 2 0 0 2 10 10 cm /X1 Do Q BT /F1 9 Tf 50 600 Td (after)Tj ET",
            "/XObject<</X1 6 0 R>>")
            .AddStream(
                6,
                "BT /F1 9 Tf 10 50 Td (in the form)Tj ET /X2 Do",
                "/Type/XObject/Subtype/Form/BBox[0 0 200 200]/Matrix[1 0 0 1 5 5]/Resources<</Font<</F1 3 0 R>>/XObject<</X2 7 0 R>>>>")
            .AddStream(7, "BT /F1 9 Tf 10 20 Td (inside that)Tj ET", "/Type/XObject/Subtype/Form/BBox[0 0 200 200]"),
        "spacing" => PdfFile.WithPage(
            "BT /F1 10 Tf 50 700 Td [(ker)-20(ned)-400(words)300(back)]TJ 3 Tc (wide)Tj 0 Tc 10 Tw (a b)Tj 50 Tz (narrow)Tj 100 Tz 5 Ts (up)Tj "
            + "0 Ts 14 TL (quoted)' 2 1 (twice)\" ( )Tj (  )Tj (end )Tj 3 Tr (hidden)Tj ET"),
        "fonts" => PdfFile.WithPage(
            "BT /F1 9 Tf 50 700 Td (one)Tj /F2 14 Tf (two)Tj 0 -3 Td /F3 9 Tf <004800650078>Tj ET")
            .Add(4, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents 5 0 R/Resources<</Font<</F1 3 0 R/F3 10 0 R"
                + "/F2<</Type/Font/Subtype/Type1/BaseFont/Times-Bold>>>>>>>>")
            .Add(6, "<</Type/Font/Subtype/CIDFontType2/BaseFont/X/FontDescriptor 7 0 R/DW 700"
                + "/CIDSystemInfo<</Registry(Adobe)/Ordering(Identity)/Supplement 0>>/W[0 200 500]>>")
            .Add(7, "<</Type/FontDescriptor/FontName/X/Flags 4/FontBBox[0 0 9 9]/ItalicAngle 0/Ascent 9/Descent 0/CapHeight 9/StemV 9>>")
            .AddStream(8, "begincmap 1 begincodespacerange <0000> <FFFF> endcodespacerange 1 beginbfrange <0000> <00FF> <0000> endbfrange endcmap")
            .Add(10, "<</Type/Font/Subtype/Type0/BaseFont/X/Encoding/Identity-H/DescendantFonts[6 0 R]/ToUnicode 8 0 R>>"),
        "accents" => PdfFile.WithPage(
            "BT /F1 12 Tf 50 700 Td (caf)Tj (e)Tj (')Tj 20 0 Td (xyz' e' )Tj ET",
            font: PdfFile.Helvetica.Replace(">>", "/ToUnicode 6 0 R>>", StringComparison.Ordinal))
            .AddStream(6, "begincmap 1 begincodespacerange <00> <FF> endcodespacerange 2 beginbfchar <27> <0301> <78> <00660069> endbfchar endcmap"),
        "content in pieces" => PdfFile.WithPage(content: null)
            .Add(4, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents[5 0 R 6 0 R 7 0 R]/Resources<</Font<</F1 3 0 R>>>>>>")
            .AddStream(5, "BT /F1 9 Tf 50 700 Td (first)Tj")
            .AddStream(6, PdfFile.Pack(PdfFile.Bytes("0 -12 Td (second)Tj")), PdfFile.Flate)
            .AddStream(7, "0 -12 Td (third)Tj ET"),
        _ => PdfFile.WithPage("/G1 gs BT 50 700 Td (with a font from elsewhere)Tj ET", "/ExtGState<</G1<</Font[3 0 R 12]>>>>"),
    };
}
