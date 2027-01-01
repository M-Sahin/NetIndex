using FluentAssertions;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Pdf.Loaders;
using NetIndex.Ingestion.Pdf.Options;
using NetIndex.Ingestion.Pdf.Tests.Support;
using NSubstitute;
using Xunit;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace NetIndex.Ingestion.Pdf.Tests.Loaders;

/// <summary>
/// What a PDF file may unpack to. Every file is made in memory, with a small limit and a file just over it.
/// </summary>
public sealed class PdfDocumentLoaderLimitTests
{
    private const string SimpleCodes = "1 begincodespacerange <0000> <FFFF> endcodespacerange ";

    /// <summary>A file over the limit is refused before it is parsed, also when its size isn't known beforehand.</summary>
    [Fact]
    public async Task LoadAsync_InputOverItsLimit_IsTooLargeAsync()
    {
        var file = PdfFile.WithPage().ToBytes();

        await ShouldBeTooLargeAsync(file, o => o.MaxInputSizeBytes = file.Length - 1, nameof(PdfDocumentLoaderOptions.MaxInputSizeBytes));
        (await LoadAsync(file, o => o.MaxInputSizeBytes = file.Length)).Content.Should().Contain(PdfFile.Hello);

        // This isn't a PDF file at all, which nobody finds out because its size comes first.
        await using var stream = new ForwardOnlyStream(new MemoryStream(new byte[200_000]));
        var load = () => Loader(o => o.MaxInputSizeBytes = 100_000).LoadAsync(stream);
        (await load.Should().ThrowAsync<NetIndexDocumentLoadException>()).Which.Reason.Should().Be(DocumentLoadFailureReason.TooLarge);
        stream.BytesRead.Should().BeLessThan(200_000);
    }

    /// <summary>The limit on the input holds for a path as well.</summary>
    [Fact]
    public async Task LoadAsync_PathToInputOverItsLimit_IsTooLargeAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"netindex-test-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(path, PdfFile.WithPage().ToBytes());
        try
        {
            var load = () => Loader(o => o.MaxInputSizeBytes = 100).LoadAsync(path);
            (await load.Should().ThrowAsync<NetIndexDocumentLoadException>()).Which.Reason.Should().Be(DocumentLoadFailureReason.TooLarge);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>The content of a page may be as large as its limit and no larger, packed or not, in one piece or more.</summary>
    /// <param name="isPacked">Whether the content is packed.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadAsync_PageContentOverItsLimit_IsTooLargeAsync(bool isPacked)
    {
        var half = PdfFile.Bytes(PdfFile.HelloContent + new string(' ', 5_000));
        var data = isPacked ? PdfFile.Pack(half) : half;
        var entries = isPacked ? PdfFile.Flate : string.Empty;
        var file = PdfFile.WithPage(content: null)
            .Add(4, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents[5 0 R 6 0 R]/Resources<</Font<</F1 3 0 R>>>>>>")
            .AddStream(5, data, entries).AddStream(6, data, entries).ToBytes();

        await ShouldBeTooLargeAsync(
            file, o => o.MaxPageContentBytes = half.Length + 100, nameof(PdfDocumentLoaderOptions.MaxPageContentBytes));
        (await LoadAsync(file, o => o.MaxPageContentBytes = (2 * half.Length) + 100)).Content.Should().Contain(PdfFile.Hello);
    }

    /// <summary>One stream may unpack to its limit and no more, whatever it is for and however often it is packed.</summary>
    /// <param name="place">What the stream is.</param>
    [Theory]
    [InlineData("content")]
    [InlineData("content packed twice")]
    [InlineData("font")]
    [InlineData("objects")]
    [InlineData("object list")]
    [InlineData("runs of a byte")]
    [InlineData("zeros in text form")]
    [InlineData("growing codes")]
    public async Task LoadAsync_StreamOverItsLimit_IsTooLargeAsync(string place)
    {
        const int size = 300_000;
        var spaces = PdfFile.Bytes(PdfFile.HelloContent + new string(' ', size));
        var file = place switch
        {
            "content" => PdfFile.WithPage(content: null).AddStream(5, PdfFile.Pack(spaces), PdfFile.Flate).ToBytes(),
            "content packed twice" => PdfFile.WithPage(content: null)
                .AddStream(5, PdfFile.Pack(PdfFile.Pack(spaces)), "/Filter[/FlateDecode/FlateDecode]").ToBytes(),
            "font" => PdfFile.WithFontProgram("FontFile2", new byte[size]).ToBytes(),
            "objects" => InObjectStream(new string(' ', size)),
            "runs of a byte" => Content(
                [(byte)(PdfFile.HelloContent.Length - 1), .. PdfFile.Bytes(PdfFile.HelloContent), .. Runs((size / 128) + 1)], "/RunLengthDecode"),
            "zeros in text form" => Content(
                [.. PdfFile.Bytes(Hex(PdfFile.HelloContent) + Repeat("20", size) + ">")], "/ASCIIHexDecode"),
            "growing codes" => Content(GrowingCodes(size), "/LZWDecode"),
            _ => PdfFile.WithPage().ToBytesWithListInStream(padding: size),
        };

        await ShouldBeTooLargeAsync(file, o => o.MaxStreamBytes = size - 1, nameof(PdfDocumentLoaderOptions.MaxStreamBytes));
        if (place == "growing codes")
        {
            // This one is only long, and holds no text.
            return;
        }

        (await LoadAsync(file, o => o.MaxStreamBytes = size + 1_000)).Content.Should().Contain(PdfFile.Hello);
    }

    /// <summary>Streams that each fit are refused when they don't fit together, also when it is one that is used again.</summary>
    [Fact]
    public async Task LoadAsync_StreamsOverTheirTotal_IsTooLargeAsync()
    {
        var file = PdfFile.WithPages(40, PdfFile.HelloContent + new string(' ', 5_000)).ToBytes();

        await ShouldBeTooLargeAsync(
            file, o => o.MaxTotalStreamBytes = 190_000, nameof(PdfDocumentLoaderOptions.MaxTotalStreamBytes));
        (await LoadAsync(file, o => o.MaxTotalStreamBytes = 250_000)).Metadata!["page_count"].Should().Be("40");
    }

    /// <summary>The text may be as long as its limit and no longer, and is never cut.</summary>
    [Fact]
    public async Task LoadAsync_TextOverItsLimit_IsTooLargeAsync()
    {
        var file = PdfFile.WithPages(40, PdfFile.HelloContent).ToBytes();
        var length = 40 * (PdfFile.Hello.Length + Environment.NewLine.Length);

        await ShouldBeTooLargeAsync(file, o => o.MaxTextCharacters = length - 1, nameof(PdfDocumentLoaderOptions.MaxTextCharacters));
        (await LoadAsync(file, o => o.MaxTextCharacters = length)).Content.Should().HaveLength(length);
    }

    /// <summary>States that a page saves and never restores have a limit; saving and restoring in turn doesn't count up.</summary>
    [Fact]
    public async Task LoadAsync_SavedStatesOverTheirLimit_IsTooLargeAsync()
    {
        static byte[] File(string states) => PdfFile.WithPage(states + PdfFile.HelloContent).ToBytes();
        static void Limit(PdfDocumentLoaderOptions options) => options.MaxSavedGraphicsStates = 100;

        await ShouldBeTooLargeAsync(
            File(Repeat("q ", 101)), Limit, nameof(PdfDocumentLoaderOptions.MaxSavedGraphicsStates));
        (await LoadAsync(File(Repeat("q Q ", 500)), Limit)).Content.Should().Contain(PdfFile.Hello);
    }

    /// <summary>A number that a file only declares is checked before anything of that size is made.</summary>
    /// <param name="place">Where the number is.</param>
    [Theory]
    [InlineData("objects")]
    [InlineData("object range")]
    [InlineData("columns of the object list")]
    [InlineData("columns of the content")]
    [InlineData("objects in a stream")]
    [InlineData("widths")]
    [InlineData("characters")]
    [InlineData("codes")]
    public Task LoadAsync_DeclaredNumberOverItsLimit_IsTooLargeAsync(string place)
    {
        const string columns = "/DecodeParms<</Predictor 12/Columns 2000000000>>";
        var file = place switch
        {
            "objects" => PdfFile.WithPage().ToBytesWithListInStream(size: "2147483647"),
            "object range" => PdfFile.WithPage().ToBytesWithListInStream(entries: "/Index[0 2147483647]"),
            "columns of the object list" => PdfFile.WithPage().ToBytesWithListInStream(entries: columns),
            "columns of the content" => PdfFile.WithPage(content: null)
                .AddStream(5, PdfFile.Pack(PdfFile.Bytes(PdfFile.HelloContent)), PdfFile.Flate + columns).ToBytes(),
            "objects in a stream" => InObjectStream(string.Empty, count: 2_000_000_000),
            "widths" => PdfFile.WithWideFont(SimpleCodes, widths: "0 2000000000 500").ToBytes(),
            "characters" => PdfFile.WithWideFont(SimpleCodes + "1 beginbfrange <00000000> <7FFFFFFF> <0041> endbfrange").ToBytes(),
            _ => PdfFile.WithWideFont("2000000000 begincodespacerange <0000> <FFFF> endcodespacerange").ToBytes(),
        };

        return ShouldBeTooLargeAsync(file, _ => { }, nameof(PdfDocumentLoaderOptions.MaxDeclaredCount));
    }

    /// <summary>Ranges that each fit count together as memory.</summary>
    [Fact]
    public Task LoadAsync_ManyRangesInAFont_IsTooLargeAsync()
    {
        var file = PdfFile.WithWideFont(SimpleCodes + Repeat("1 beginbfrange <0000> <FFFF> <0041> endbfrange ", 20)).ToBytes();

        return ShouldBeTooLargeAsync(
            file, o => o.MaxTotalStreamBytes = 50_000_000, nameof(PdfDocumentLoaderOptions.MaxTotalStreamBytes));
    }

    /// <summary>A small file in which objects, forms, values or glyphs contain themselves or nest too deep is refused.</summary>
    /// <param name="place">What contains itself.</param>
    [Theory]
    [InlineData("names")]
    [InlineData("names that share names")]
    [InlineData("a long ring of pages")]
    [InlineData("a long chain of pages")]
    [InlineData("a reference")]
    [InlineData("a filter")]
    [InlineData("forms")]
    [InlineData("values in the content")]
    [InlineData("values in a character map")]
    [InlineData("a glyph")]
    [InlineData("a glyph far away")]
    [InlineData("objects with oddly written numbers")]
    [InlineData("a row without length")]
    public async Task LoadAsync_PartThatContainsItself_IsTooLargeAsync(string place)
    {
        var file = place switch
        {
            "names" => PdfFile.WithPage(catalog: "/Names<</Dests 6 0 R>>").Add(6, "<</Kids[6 0 R]>>"),
            "names that share names" => NamesThatShare(40),
            "a long ring of pages" => PageNodes(1_200, isRing: true),
            "a long chain of pages" => PageNodes(1_200, isRing: false),
            "a reference" => PdfFile.WithPage(resources: "/XObject 6 0 R").Add(6, "7 0 R").Add(7, "6 0 R"),
            "a filter" => PdfFile.WithPage(content: null).AddStream(5, PdfFile.HelloContent, "/Filter 6 0 R").Add(6, "6 0 R"),
            "forms" => PdfFile.WithPage("/X1 Do", resources: "/XObject<</X1 6 0 R>>")
                .AddStream(6, "/X2 Do", "/Type/XObject/Subtype/Form/BBox[0 0 9 9]/Resources<</XObject<</X2 7 0 R>>>>")
                .AddStream(7, "/X1 Do", "/Type/XObject/Subtype/Form/BBox[0 0 9 9]/Resources<</XObject<</X1 6 0 R>>>>"),
            "values in the content" => PdfFile.WithPage(PdfFile.HelloContent + Repeat("<</A ", 20_000)),
            "values in a character map" => PdfFile.WithWideFont(new string('[', 20_000)),
            "objects with oddly written numbers" => OddNumbers(),
            "a row without length" => PdfFile.WithPage(content: null).AddStream(
                5,
                PdfFile.Pack(PdfFile.Bytes(PdfFile.HelloContent)),
                PdfFile.Flate + "/DecodeParms<</Predictor 2/Colors -1/BitsPerComponent 1/Columns 1>>"),
            "a glyph" => PdfFile.WithFontProgram("FontFile2", FontProgram.TrueType(FontProgram.Composed(0), FontProgram.Composed(1))),
            _ => PdfFile.WithFontProgram(
                "FontFile2",
                FontProgram.TrueType([.. Enumerable.Range(1, 2_000).Select(next => FontProgram.Composed(next % 2_000))])),
        };

        var load = () => LoadAsync(file.ToBytes(), _ => { });

        var failure = (await load.Should().ThrowAsync<NetIndexDocumentLoadException>()).Which;
        failure.Reason.Should().Be(DocumentLoadFailureReason.TooLarge);
        failure.Message.Should().StartWith("The PDF file ");
    }

    /// <summary>Lists that are small themselves but are gone through again and again have a limit too.</summary>
    /// <param name="place">What is used again.</param>
    [Theory]
    [InlineData("names of fonts")]
    [InlineData("blend modes")]
    [InlineData("ranges of codes")]
    [InlineData("one long code")]
    public async Task LoadAsync_ListUsedTooOften_IsTooLargeAsync(string place)
    {
        const string form = "/Type/XObject/Subtype/Form/BBox[0 0 9 9]/Resources<</Font 7 0 R>>";
        var file = place switch
        {
            "names of fonts" => PdfFile.WithPage(Repeat("/X1 Do ", 10_000), "/XObject<</X1 6 0 R>>").AddStream(6, string.Empty, form)
                .Add(7, $"<<{string.Concat(Enumerable.Range(0, 5_000).Select(i => $"/F{i} 3 0 R"))}>>"),
            "blend modes" => PdfFile.WithPage(Repeat("/G1 gs ", 10_000), "/ExtGState<</G1 6 0 R>>")
                .Add(6, $"<</BM[{Repeat("/A", 10_000)}]>>"),
            "ranges of codes" => PdfFile.WithWideFont($"2000 begincodespacerange {Repeat("<0000> <0001> ", 2_000)}endcodespacerange"),
            _ => PdfFile.WithWideFont($"1 begincodespacerange <{Repeat("00", 100)}> <{Repeat("FF", 100)}> endcodespacerange"),
        };

        var load = () => LoadAsync(file.ToBytes(), _ => { });

        (await load.Should().ThrowAsync<NetIndexDocumentLoadException>()).Which.Reason.Should().Be(DocumentLoadFailureReason.TooLarge);
    }

    /// <summary>A part that several fonts share counts for each, because the library makes a copy for each.</summary>
    /// <param name="part">What they share.</param>
    [Theory]
    [InlineData("glyph map")]
    [InlineData("character map")]
    public Task LoadAsync_PartSharedByFonts_CountsForEachAsync(string part)
    {
        const int count = 20;
        var content = "BT " + string.Concat(Enumerable.Range(0, count).Select(i => $"/W{i} 9 Tf <0048> Tj ")) + "ET";
        var fonts = string.Concat(Enumerable.Range(0, count).Select(i => $"/W{i} {20 + i} 0 R"));
        var file = PdfFile.WithPage(content).Add(4, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents 5 0 R"
                + $"/Resources<</Font<<{fonts}>>>>>>")
            .Add(7, "<</Type/FontDescriptor/FontName/X/Flags 4/FontBBox[0 0 9 9]/ItalicAngle 0/Ascent 9/Descent 0/CapHeight 9/StemV 9>>")
            .AddStream(8, PdfFile.Pack(new byte[part == "glyph map" ? 200_000 : 2]), PdfFile.Flate)
            .AddStream(9, part == "glyph map"
                ? $"begincmap {SimpleCodes}endcmap"
                : $"begincmap /CMapName {SimpleCodes}1 beginbfrange <0000> <1000> <0041> endbfrange endcmap");
        for (var i = 0; i < count; i++)
        {
            file.Add(20 + i, $"<</Type/Font/Subtype/Type0/BaseFont/X/Encoding/Identity-H/DescendantFonts[{50 + i} 0 R]/ToUnicode 9 0 R>>")
                .Add(50 + i, "<</Type/Font/Subtype/CIDFontType2/BaseFont/X/FontDescriptor 7 0 R/CIDToGIDMap 8 0 R"
                    + "/CIDSystemInfo<</Registry(Adobe)/Ordering(Identity)/Supplement 0>>>>");
        }

        return ShouldBeTooLargeAsync(
            file.ToBytes(), o => o.MaxTotalStreamBytes = 4_500_000, nameof(PdfDocumentLoaderOptions.MaxTotalStreamBytes));
    }

    /// <summary>The shapes in a font count with everything they are made of.</summary>
    /// <param name="shape">What makes them large.</param>
    [Theory]
    [InlineData("a subroutine that calls itself")]
    [InlineData("a subroutine that calls itself twice")]
    [InlineData("glyphs of glyphs")]
    [InlineData("points")]
    public Task LoadAsync_ShapesOverTheTotal_IsTooLargeAsync(string shape)
    {
        // In these programs, 32 is the number of the first subroutine, 29 calls it and 14 ends the glyph.
        byte[] glyph = [32, 29, 14];
        var file = shape switch
        {
            "a subroutine that calls itself" => Compact(glyph, [32, 29]),
            "a subroutine that calls itself twice" => Compact(glyph, [32, 29, 32, 29]),
            "glyphs of glyphs" => PdfFile.WithFontProgram(
                "FontFile2",
                FontProgram.TrueType(
                    [.. Enumerable.Range(1, 29).Select(next => FontProgram.Composed(next, next)), FontProgram.Points(200)])).ToBytes(),
            _ => PdfFile.WithFontProgram(
                "FontFile2", FontProgram.TrueType([.. Enumerable.Repeat(FontProgram.Points(60_000), 40)])).ToBytes(),
        };

        return ShouldBeTooLargeAsync(
            file, o => o.MaxTotalStreamBytes = 16_000_000, nameof(PdfDocumentLoaderOptions.MaxTotalStreamBytes));
    }

    /// <summary>Unusual files that the library reads without trouble are not refused.</summary>
    /// <param name="place">What is unusual.</param>
    [Theory]
    [InlineData("a short ring of pages")]
    [InlineData("a chain of pages")]
    [InlineData("a character map with a range for every code")]
    [InlineData("a font with one composed glyph")]
    [InlineData("a font with a subroutine")]
    [InlineData("states restored too often")]
    [InlineData("a picture with what looks like an object in it")]
    [InlineData("another file in it with the same numbers")]
    [InlineData("names that changed places")]
    public Task LoadAsync_UnusualFile_LoadsAsync(string place)
    {
        var file = place switch
        {
            "a short ring of pages" => PageNodes(500, isRing: true).ToBytes(),
            "a chain of pages" => PageNodes(900, isRing: false).ToBytes(),
            "a character map with a range for every code" =>
                PdfFile.WithWideFont(SimpleCodes + "1 beginbfrange <0000> <FFFF> <0000> endbfrange").ToBytes(),
            "a font with one composed glyph" => PdfFile.WithFontProgram(
                "FontFile2", FontProgram.TrueType(FontProgram.Composed(1), FontProgram.Points(10))).ToBytes(),
            "a font with a subroutine" => Compact([32, 29, 14], [11]),
            "a picture with what looks like an object in it" => PdfFile.WithPage()
                .AddStream(6, " obj " + Repeat("[]", 200_000), "/Type/XObject/Subtype/Image/Width 9/Height 9").ToBytes(),
            "another file in it with the same numbers" => Names(6, 7)
                .AddStream(9, "7 0 obj\n<</Type/Pages/Kids[6 0 R]/Count 1>>\nendobj\n6 0 obj\n<</Type/Page/Parent 7 0 R>>\nendobj\n")
                .ToBytes(),
            "names that changed places" => Names(6, 7).Add(1, "<</Type/Catalog/Pages 2 0 R/Names<</Dests 7 0 R>>>>")
                .Add(7, "<</Kids[6 0 R]>>").Add(6, "<</Names[(a)[4 0 R/Fit]]/Limits[(a)(a)]>>").ToBytes(),
            _ => PdfFile.WithPage("Q Q Q " + PdfFile.HelloContent).ToBytes(),
        };

        var load = () => LoadAsync(file, _ => { });

        return load.Should().NotThrowAsync();

        static PdfFile Names(int from, int to) => PdfFile.WithPage(catalog: $"/Names<</Dests {from} 0 R>>")
            .Add(from, $"<</Kids[{to} 0 R]>>").Add(to, "<</Names[(a)[4 0 R/Fit]]/Limits[(a)(a)]>>");
    }

    /// <summary>Colours and pictures are not read, so what is wrong with them doesn't stop the text.</summary>
    /// <param name="place">What is wrong.</param>
    [Theory]
    [InlineData("a function that contains itself")]
    [InlineData("functions that share functions")]
    [InlineData("a colour that contains itself")]
    [InlineData("a colour that doesn't exist")]
    [InlineData("a picture that can't be unpacked")]
    public async Task LoadAsync_DamagedColourOrPicture_LoadsWithItsTextAsync(string place)
    {
        const string shading = "/Shading<</S1<</ShadingType 2/ColorSpace/DeviceRGB/Coords[0 0 1 1]/Function 7 0 R>>>>";
        const string function = "<</FunctionType 3/Domain[0 1]/Bounds[0.5]/Encode[0 1 0 1]";
        var shaded = PdfFile.WithPage(PdfFile.HelloContent + "/S1 sh", shading);
        var file = place switch
        {
            "a function that contains itself" => shaded.Add(7, function + "/Functions[7 0 R 7 0 R]>>"),
            "functions that share functions" => Enumerable.Range(7, 40).Aggregate(
                shaded, (made, i) => made.Add(i, function + $"/Functions[{i + 1} 0 R {i + 1} 0 R]>>"))
                .Add(47, "<</FunctionType 2/Domain[0 1]/N 1>>"),
            "a colour that contains itself" => PdfFile.WithPage("/C1 cs " + PdfFile.HelloContent, "/ColorSpace<</C1 6 0 R>>")
                .Add(6, "[/Separation/X 6 0 R 7 0 R]"),
            "a colour that doesn't exist" => PdfFile.WithPage("/C9 cs 1 scn " + PdfFile.HelloContent),
            _ => PdfFile.WithPage("/P1 Do " + PdfFile.HelloContent, "/XObject<</P1 6 0 R>>")
                .AddStream(6, "no picture", "/Type/XObject/Subtype/Image/Width 9/Height 9/ColorSpace/Nothing/BitsPerComponent 8/Filter/DCTDecode"),
        };

        (await LoadAsync(file.ToBytes(), _ => { })).Content.Should().Be(PdfFile.Hello + Environment.NewLine);
    }

    /// <summary>Damage to what the text needs fails as it always did, and not with a limit.</summary>
    /// <param name="place">What is damaged.</param>
    [Theory]
    [InlineData("font")]
    [InlineData("form")]
    [InlineData("file")]
    [InlineData("picture that takes the text after it")]
    [InlineData("password")]
    public async Task LoadAsync_DamagedText_FailsAsBeforeAsync(string place)
    {
        var file = place switch
        {
            "font" => PdfFile.WithPage(PdfFile.HelloContent.Replace("F1", "F9", StringComparison.Ordinal)).ToBytes(),
            "form" => PdfFile.WithPage(PdfFile.HelloContent + "/X9 Do").ToBytes(),
            "picture that takes the text after it" => PdfFile.WithPage(
                PdfFile.HelloContent + "BI /W 4 ID abcdef " + PdfFile.HelloContent).ToBytes(),
            "password" => EncryptedFile.NeedsPassword,
            _ => "this is no PDF file"u8.ToArray(),
        };

        var load = () => LoadAsync(file, _ => { });

        (await load.Should().ThrowAsync<Exception>()).Which.Should().NotBeOfType<NetIndexDocumentLoadException>();
    }

    /// <summary>A file with only pictures is still recognised as scanned, and the whole file goes to the reader of pictures.</summary>
    [Fact]
    public async Task LoadAsync_ScannedFile_GoesToTheExtractorAsync()
    {
        var file = PdfFile.WithPage("q 612 0 0 792 0 0 cm /P1 Do Q", "/XObject<</P1 6 0 R>>")
            .AddStream(6, new byte[100_000], "/Type/XObject/Subtype/Image/Width 1000/Height 100/ColorSpace/DeviceGray/BitsPerComponent 8")
            .ToBytes();
        byte[]? received = null;
        var extractor = Substitute.For<IVisionExtractor>();
        extractor.ExtractAsync(Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            using var copy = new MemoryStream();
            await call.Arg<Stream>().CopyToAsync(copy);
            received = copy.ToArray();
            return new VisionExtractionResult("read from the picture", 1, [], "engine", "1", "eng", 300);
        });
        static void Limit(PdfDocumentLoaderOptions options) => options.MaxStreamBytes = 1_000;

        var document = await LoadAsync(file, Limit, extractor);

        document.Content.Should().Be("read from the picture");
        received.Should().Equal(file);
        var withoutExtractor = () => LoadAsync(file, o => o.MinimumTextPerPageThreshold = 10);
        await withoutExtractor.Should().ThrowAsync<NetIndexOcrNotInstalledException>();
    }

    /// <summary>A long but ordinary document loads with the defaults, and nothing of it is missing.</summary>
    [Fact]
    public async Task LoadAsync_OrdinaryLongDocument_LoadsWithTheDefaultsAsync()
    {
        var lines = Enumerable.Range(0, 40).Select(i => $"Line {i} of an ordinary page with some words on it").ToList();
        var content = "BT /F1 10 Tf 50 750 Td 14 TL " + string.Concat(lines.Select(line => $"({line})Tj T* ")) + "ET";

        var document = await LoadAsync(PdfFile.WithPages(1_000, content).ToBytes(), _ => { });

        document.Metadata!["page_count"].Should().Be("1000");
        document.Content.Split("Line 39 of an ordinary page").Should().HaveCount(1_001);
    }

    /// <summary>Cancellation that comes while the file is read stops the load and is not wrapped.</summary>
    [Fact]
    public async Task LoadAsync_CancelledWhileReading_ThrowsOperationCanceledAsync()
    {
        using var cancellation = new CancellationTokenSource();
        await using var stream = new ForwardOnlyStream(new MemoryStream(PdfFile.WithPage().ToBytes()), atEnd: cancellation.Cancel);

        var load = () => Loader(_ => { }).LoadAsync(stream, cancellation.Token);

        await load.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>A limit of 0 or below fails when the loader is made.</summary>
    /// <param name="option">The option.</param>
    /// <param name="value">Its value.</param>
    [Theory]
    [InlineData(nameof(PdfDocumentLoaderOptions.MaxInputSizeBytes), 0)]
    [InlineData(nameof(PdfDocumentLoaderOptions.MaxStreamBytes), 0)]
    [InlineData(nameof(PdfDocumentLoaderOptions.MaxTotalStreamBytes), -1)]
    [InlineData(nameof(PdfDocumentLoaderOptions.MaxPageContentBytes), 0)]
    [InlineData(nameof(PdfDocumentLoaderOptions.MaxTextCharacters), -1)]
    [InlineData(nameof(PdfDocumentLoaderOptions.MaxSavedGraphicsStates), 0)]
    [InlineData(nameof(PdfDocumentLoaderOptions.MaxDeclaredCount), 0)]
    public void Constructor_LimitOutOfRange_Throws(string option, int value)
    {
        var options = new PdfDocumentLoaderOptions();
        var property = typeof(PdfDocumentLoaderOptions).GetProperty(option)!;
        property.SetValue(options, Convert.ChangeType(value, property.PropertyType));

        var create = () => new PdfDocumentLoader(MsOptions.Create(options));

        create.Should().Throw<NetIndexConfigurationException>().WithMessage($"*{option}*");
    }

    private static byte[] Content(byte[] data, string filter) =>
        PdfFile.WithPage(content: null).AddStream(5, data, $"/Filter{filter}").ToBytes();

    private static string Hex(string text) => Convert.ToHexString(PdfFile.Bytes(text));

    /// <summary>Makes runs of 128 spaces, each two bytes long.</summary>
    private static IEnumerable<byte> Runs(int count) => Enumerable.Repeat<byte[]>([129, (byte)' '], count).SelectMany(run => run);

    /// <summary>Makes LZW data in which every code stands for one byte more than the one before it.</summary>
    private static byte[] GrowingCodes(int size)
    {
        const int start = 256;
        List<(int Code, int Width)> codes = [(start, 9), (' ', 9)];
        for (int code = start + 2, total = 1; total < size; code++)
        {
            total += code - start;
            codes.Add((code, code < 511 ? 9 : code < 1023 ? 10 : code < 2047 ? 11 : 12));
        }

        var bits = string.Concat(codes.Select(item => Convert.ToString(item.Code, 2).PadLeft(item.Width, '0')));
        return [.. bits.Chunk(8).Select(chunk => Convert.ToByte(new string(chunk).PadRight(8, '0'), 2))];
    }

    /// <summary>Makes names that contain each other, in objects whose numbers only the library reads the right way.</summary>
    private static PdfFile OddNumbers() => PdfFile.WithPage(catalog: "/Names<</Dests 7 0 R>>")
        .AddRaw(7, "7 0 %9 0\nobj\n<</Kids[8 0 R]>>\nendobj\n").Add(8, "<</Kids[7 0 R]>>");

    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    private static byte[] Compact(byte[] glyph, params byte[][] subroutines) => PdfFile.WithFontProgram(
        "FontFile3", FontProgram.Compact(glyph, subroutines), "Type1", "/Subtype/Type1C").ToBytes();

    /// <summary>Makes a file whose catalog, pages and font are in an object stream.</summary>
    private static byte[] InObjectStream(string after, int count = 4)
    {
        string[] objects =
        [
            "<</Type/Catalog/Pages 2 0 R>> ",
            "<</Type/Pages/Kids[4 0 R]/Count 1>> ",
            PdfFile.Helvetica + " ",
            "<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Resources<</Font<</F1 3 0 R>>>>/Contents 5 0 R>> ",
        ];
        var places = string.Concat(objects.Select((_, i) => $"{i + 1} {objects.Take(i).Sum(item => item.Length)} "));
        return new PdfFile()
            .AddStream(5, PdfFile.HelloContent)
            .AddStream(
                6,
                PdfFile.Pack(PdfFile.Bytes(places + string.Concat(objects) + after)),
                $"/Type/ObjStm/N {count}/First {places.Length}{PdfFile.Flate}")
            .ToBytesWithListInStream(packed: [1, 2, 3, 4]);
    }

    private static PdfFile NamesThatShare(int levels)
    {
        var file = PdfFile.WithPage(catalog: "/Names<</Dests 10 0 R>>");
        for (var i = 10; i < 10 + levels; i++)
        {
            file.Add(i, $"<</Kids[{i + 1} 0 R {i + 1} 0 R]>>");
        }

        return file.Add(10 + levels, "<</Names[(a)[4 0 R/Fit]]>>");
    }

    /// <summary>Makes lists of pages that each hold the next, and the last of which holds a page or the first list again.</summary>
    private static PdfFile PageNodes(int count, bool isRing)
    {
        var file = new PdfFile().Add(1, "<</Type/Catalog/Pages 10 0 R>>");
        for (var i = 0; i < count; i++)
        {
            file.Add(10 + i, i == count - 1 && !isRing
                ? "<</Type/Page/MediaBox[0 0 9 9]>>"
                : $"<</Type/Pages/Count 1/Kids[{10 + ((i + 1) % count)} 0 R]>>");
        }

        return file;
    }

    private static PdfDocumentLoader Loader(Action<PdfDocumentLoaderOptions> configure, IVisionExtractor? extractor = null)
    {
        var options = new PdfDocumentLoaderOptions { MinimumTextPerPageThreshold = extractor is null ? 0 : 10 };
        configure(options);
        return new PdfDocumentLoader(MsOptions.Create(options), extractor);
    }

    private static async Task<IDocument> LoadAsync(
        byte[] file, Action<PdfDocumentLoaderOptions> configure, IVisionExtractor? extractor = null)
    {
        await using var stream = new MemoryStream(file);
        return await Loader(configure, extractor).LoadAsync(stream);
    }

    private static async Task<NetIndexDocumentLoadException> ShouldBeTooLargeAsync(
        byte[] file, Action<PdfDocumentLoaderOptions> configure, string limit)
    {
        var load = () => LoadAsync(file, configure);
        var failure = (await load.Should().ThrowAsync<NetIndexDocumentLoadException>()).Which;
        failure.Reason.Should().Be(DocumentLoadFailureReason.TooLarge);
        failure.Message.Should().Contain(limit);
        return failure;
    }
}
