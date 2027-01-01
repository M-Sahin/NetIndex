using System.Text;
using System.Xml;
using FluentAssertions;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Docx.Loaders;
using NetIndex.Ingestion.Docx.Options;
using NetIndex.Ingestion.Docx.Tests.Support;
using Xunit;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace NetIndex.Ingestion.Docx.Tests.Loaders;

/// <summary>
/// What a Word file may unpack to. Every file is made in memory, with a small limit and a file just over it.
/// </summary>
public sealed class WordDocumentLoaderLimitTests
{
    private static readonly string Line = Environment.NewLine;

    /// <summary>A part that is read may be as large as its limit and no larger, whatever is in it.</summary>
    [Fact]
    public async Task LoadAsync_PartOverItsLimit_IsTooLargeAsync()
    {
        var file = new DocxFile(string.Concat(Enumerable.Repeat("<w:p/>", 2_000))).ToBytes();

        await ShouldBeTooLargeAsync(file, o => o.MaxPartCharacters = 18_000, nameof(WordDocumentLoaderOptions.MaxPartCharacters));
        (await LoadAsync(file, o => o.MaxPartCharacters = 19_000)).Content.Should().BeEmpty();
    }

    /// <summary>Characters are counted, not bytes: text in another script is not refused earlier.</summary>
    [Fact]
    public async Task LoadAsync_TextOutsideAscii_IsCountedInCharactersAsync()
    {
        var text = new string('\u6587', 3_000);
        var file = new DocxFile(DocxFile.Paragraph(text)).ToBytes();

        (await LoadAsync(file, o => o.MaxPartCharacters = 4_000)).Content.Should().Be(text + Line);
    }

    /// <summary>In any other encoding than UTF-8 every byte counts.</summary>
    [Fact]
    public async Task LoadAsync_TextInAnotherEncoding_IsCountedAsWellAsync()
    {
        foreach (var (encoding, letter) in new[] { (Encoding.Latin1, '\u00A0'), (Encoding.Unicode, '\u8080') })
        {
            var file = new DocxFile(DocxFile.Paragraph("x" + new string(letter, 20_000))).In(encoding).ToBytes();

            await ShouldBeTooLargeAsync(
                file, o => o.MaxPartCharacters = 19_000, nameof(WordDocumentLoaderOptions.MaxPartCharacters));
            (await LoadAsync(file, _ => { })).Content.Should().HaveLength(20_001 + Line.Length);
        }
    }

    /// <summary>Parts that each fit are refused when they don't fit together.</summary>
    [Fact]
    public async Task LoadAsync_PartsOverTheirTotal_IsTooLargeAsync()
    {
        var file = new DocxFile(DocxFile.Paragraph("body"));
        for (var i = 0; i < 10; i++)
        {
            file.Header($"header{i}.xml", string.Concat(Enumerable.Repeat("<w:p/>", 200)));
        }

        await ShouldBeTooLargeAsync(
            file.ToBytes(), o => o.MaxTotalPartCharacters = 10_000, nameof(WordDocumentLoaderOptions.MaxTotalPartCharacters));
        (await LoadAsync(file.ToBytes(), o => o.MaxTotalPartCharacters = 20_000)).Content.Should().Be("body" + Line);
    }

    /// <summary>The text may be as long as its limit and no longer, and is never cut.</summary>
    [Fact]
    public async Task LoadAsync_TextOverItsLimit_IsTooLargeAsync()
    {
        var file = new DocxFile(string.Concat(Enumerable.Repeat(DocxFile.Paragraph("aaaaaaaaaa"), 100))).ToBytes();
        var length = 100 * (10 + Line.Length);

        await ShouldBeTooLargeAsync(file, o => o.MaxTextCharacters = length - 1, nameof(WordDocumentLoaderOptions.MaxTextCharacters));
        (await LoadAsync(file, o => o.MaxTextCharacters = length)).Content.Should().HaveLength(length);
    }

    /// <summary>Text in nested text boxes is repeated for each paragraph around it, and every copy counts.</summary>
    [Fact]
    public Task LoadAsync_TextRepeatedByNestedBoxes_CountsEveryCopyAsync()
    {
        var body = DocxFile.Paragraph(new string('a', 1_000));
        for (var i = 0; i < 20; i++)
        {
            body = $"<w:p>{DocxFile.TextBox(body)}</w:p>";
        }

        return ShouldBeTooLargeAsync(
            new DocxFile(body).ToBytes(), o => o.MaxTextCharacters = 10_000, nameof(WordDocumentLoaderOptions.MaxTextCharacters));
    }

    /// <summary>One title, attribute, comment or field code that is longer than all text may be is refused.</summary>
    /// <param name="place">Where the long piece is.</param>
    [Theory]
    [InlineData("title")]
    [InlineData("attribute")]
    [InlineData("comment")]
    [InlineData("field")]
    public Task LoadAsync_OneEndlessPiece_IsTooLargeAsync(string place)
    {
        var piece = new string('a', 300_000);
        var file = place switch
        {
            "title" => new DocxFile(DocxFile.Paragraph("text")).Title(piece),
            "attribute" => new DocxFile($"<w:p w:rsidR=\"{piece}\"/>"),
            "comment" => new DocxFile($"<!--{piece}-->"),
            _ => new DocxFile($"<w:p><w:r><w:instrText>{piece}</w:instrText></w:r></w:p>"),
        };

        return ShouldBeTooLargeAsync(
            file.ToBytes(), o => o.MaxTextCharacters = 1_000, nameof(WordDocumentLoaderOptions.MaxTextCharacters));
    }

    /// <summary>Elements may nest as deep as the limit and no deeper.</summary>
    [Fact]
    public async Task LoadAsync_NestedOverItsLimit_IsTooLargeAsync()
    {
        // The document, its body, the paragraph, its run and the text are five levels of their own.
        var file = Nested(20);

        await ShouldBeTooLargeAsync(file, o => o.MaxNestingDepth = 44, nameof(WordDocumentLoaderOptions.MaxNestingDepth));
        (await LoadAsync(file, o => o.MaxNestingDepth = 45)).Content.Should().Be("deep" + Line);
    }

    /// <summary>Nesting that used to end the process is refused with the default limits.</summary>
    [Fact]
    public Task LoadAsync_NestedWithoutEnd_IsTooLargeAsync() =>
        ShouldBeTooLargeAsync(Nested(50_000), _ => { }, nameof(WordDocumentLoaderOptions.MaxNestingDepth));

    /// <summary>The lists that describe the package count together, before the package is opened.</summary>
    /// <param name="place">Which list is long.</param>
    [Theory]
    [InlineData("relationships")]
    [InlineData("content types")]
    [InlineData("files")]
    public async Task LoadAsync_PackageListsOverTheirLimit_IsTooLargeAsync(string place)
    {
        var file = new DocxFile(DocxFile.Paragraph("text"));
        file = place switch
        {
            "relationships" => file.Links(300),
            "content types" => file.ContentTypes(500),
            _ => file.EmptyFiles(60),
        };

        await ShouldBeTooLargeAsync(
            file.ToBytes(), o => o.MaxPackageListBytes = 20_000, nameof(WordDocumentLoaderOptions.MaxPackageListBytes));
        (await LoadAsync(file.ToBytes(), o => o.MaxPackageListBytes = 100_000)).Content.Should().Be("text" + Line);
    }

    /// <summary>What the XML reader and the SDK must keep in memory has fixed limits that no ordinary file comes near.</summary>
    /// <param name="what">What there is too much of.</param>
    /// <param name="message">What the message says about it.</param>
    [Theory]
    [InlineData("attributes", "attributes")]
    [InlineData("names", "different names")]
    [InlineData("elements in an empty one", "should be empty")]
    public async Task LoadAsync_OverAFixedLimit_IsTooLargeAsync(string what, string message)
    {
        var body = what switch
        {
            "attributes" => $"<w:p {string.Concat(Enumerable.Range(0, 5_000).Select(i => $"a{i}=\"\" "))}/>",
            "names" => string.Concat(Enumerable.Range(0, 101_000).Select(i => $"<a{i}/>")),
            _ => $"<w:p><w:r><w:tab>{string.Concat(Enumerable.Repeat("<w:t>a</w:t>", 90_000))}</w:tab></w:r></w:p>",
        };

        var failure = await ShouldBeTooLargeAsync(new DocxFile(body).ToBytes(), _ => { }, "fixed limit");
        failure.Message.Should().Contain(message);
    }

    /// <summary>A part that isn't read isn't unpacked either, so its size doesn't matter.</summary>
    [Fact]
    public async Task LoadAsync_LargePartThatIsNotRead_LoadsAsync()
    {
        var file = new DocxFile(DocxFile.Paragraph("text"))
            .Styles($"<w:styles {DocxFile.Namespaces}>{new string(' ', 100_000)}</w:styles>");

        (await LoadAsync(file.ToBytes(), o => o.MaxTotalPartCharacters = 1_000)).Content.Should().Be("text" + Line);
    }

    /// <summary>A part that unpacks to more than it declares is never read past what it declares.</summary>
    [Fact]
    public Task LoadAsync_PartDeclaresLessThanItHolds_FailsWithoutReadingItAllAsync()
    {
        var file = new DocxFile(DocxFile.Paragraph(new string('a', 500_000))).ToBytesWithDeclaredSize("word/document.xml", 2_000);

        var load = () => LoadAsync(file, o => o.MaxPartCharacters = 100_000);

        return load.Should().ThrowAsync<XmlException>("the reader stops where the part says it ends");
    }

    /// <summary>A file over the input limit is refused before it is parsed, also when the stream doesn't tell its length.</summary>
    /// <param name="knownLength">Whether the stream can tell its length.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadAsync_InputOverItsLimit_IsTooLargeAsync(bool knownLength)
    {
        var file = new DocxFile(DocxFile.Paragraph("text")).ToBytes();
        await using var memory = new MemoryStream(file);
        await using var stream = knownLength ? (Stream)memory : new ForwardOnlyStream(memory);

        var load = () => Loader(o => o.MaxInputSizeBytes = file.Length - 1).LoadAsync(stream);

        var failure = (await load.Should().ThrowAsync<NetIndexDocumentLoadException>()).Which;
        failure.Reason.Should().Be(DocumentLoadFailureReason.TooLarge);
        failure.Message.Should().Contain(nameof(WordDocumentLoaderOptions.MaxInputSizeBytes));
    }

    /// <summary>The limits hold for a file path as they do for a stream.</summary>
    [Fact]
    public async Task LoadAsync_FromPath_HoldsTheLimitsAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"netindex-test-{Guid.NewGuid():N}.docx");
        await File.WriteAllBytesAsync(path, Nested(600));
        try
        {
            var load = () => Loader(_ => { }).LoadAsync(path);
            (await load.Should().ThrowAsync<NetIndexDocumentLoadException>()).Which.Reason.Should().Be(DocumentLoadFailureReason.TooLarge);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A large but ordinary document loads with the defaults, and nothing of it is missing.</summary>
    [Fact]
    public async Task LoadAsync_OrdinaryLargeDocument_LoadsWithTheDefaultsAsync()
    {
        var paragraphs = Enumerable.Range(0, 5_000).Select(i => $"Paragraph {i}: " + new string('x', 200)).ToList();
        var file = new DocxFile(string.Concat(paragraphs.Select(DocxFile.Paragraph))).ToBytes();

        var document = await LoadAsync(file, _ => { });

        document.Content.Should().Be(string.Concat(paragraphs.Select(p => p + Line)));
        document.Metadata!["paragraph_count"].Should().Be("5000");
    }

    /// <summary>A paragraph with text boxes comes before the paragraphs inside them, and holds their text as well.</summary>
    [Fact]
    public async Task LoadAsync_TextBoxesTablesHeadersAndFooters_KeepTheirOrderAsync()
    {
        var box = DocxFile.TextBox(DocxFile.Paragraph("in1") + $"<w:p>{DocxFile.TextBox(DocxFile.Paragraph("deep"))}</w:p>" + DocxFile.Paragraph(" "));
        var file = new DocxFile(
                $"<w:p><w:r><w:t>out1</w:t></w:r>{box}<w:r><w:t>out2</w:t></w:r></w:p>"
                + $"<w:tbl><w:tr><w:tc>{DocxFile.Paragraph("cell")}</w:tc></w:tr></w:tbl><w:p/>")
            .Header("header1.xml", DocxFile.Paragraph("head"))
            .Footer("footer1.xml", DocxFile.Paragraph("foot"))
            .Title("A title");

        var document = await LoadAsync(file.ToBytes(), _ => { });

        document.Content.Split(Line).Should().Equal("out1in1deep out2", "in1", "deep", "deep", "cell", "head", "foot", string.Empty);
        document.Metadata.Should().Contain("paragraph_count", "7").And.Contain("title", "A title");
    }

    /// <summary>Cancellation that comes while the file is unpacked stops the load and is not wrapped.</summary>
    [Fact]
    public async Task LoadAsync_CancelledWhileUnpacking_ThrowsOperationCanceledAsync()
    {
        using var cancellation = new CancellationTokenSource();
        var file = new DocxFile(string.Concat(Enumerable.Repeat(DocxFile.Paragraph("text"), 1_000))).ToBytes();
        await using var stream = new ForwardOnlyStream(new MemoryStream(file), atEnd: cancellation.Cancel);

        var load = () => Loader(_ => { }).LoadAsync(stream, cancellation.Token);

        await load.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>A limit of 0 or below fails when the loader is made.</summary>
    /// <param name="option">The option.</param>
    /// <param name="value">Its value.</param>
    [Theory]
    [InlineData(nameof(WordDocumentLoaderOptions.MaxInputSizeBytes), 0)]
    [InlineData(nameof(WordDocumentLoaderOptions.MaxPartCharacters), 0)]
    [InlineData(nameof(WordDocumentLoaderOptions.MaxTotalPartCharacters), -1)]
    [InlineData(nameof(WordDocumentLoaderOptions.MaxTextCharacters), 0)]
    [InlineData(nameof(WordDocumentLoaderOptions.MaxNestingDepth), -1)]
    [InlineData(nameof(WordDocumentLoaderOptions.MaxPackageListBytes), 0)]
    public void Constructor_LimitOutOfRange_Throws(string option, int value)
    {
        var options = new WordDocumentLoaderOptions();
        var property = typeof(WordDocumentLoaderOptions).GetProperty(option)!;
        property.SetValue(options, Convert.ChangeType(value, property.PropertyType));

        var create = () => new WordDocumentLoader(MsOptions.Create(options));

        create.Should().Throw<NetIndexConfigurationException>().WithMessage($"*{option}*");
    }

    private static byte[] Nested(int controls) =>
        new DocxFile(string.Concat(Enumerable.Repeat("<w:sdt><w:sdtContent>", controls))
            + DocxFile.Paragraph("deep")
            + string.Concat(Enumerable.Repeat("</w:sdtContent></w:sdt>", controls))).ToBytes();

    private static WordDocumentLoader Loader(Action<WordDocumentLoaderOptions> configure)
    {
        var options = new WordDocumentLoaderOptions();
        configure(options);
        return new WordDocumentLoader(MsOptions.Create(options));
    }

    private static async Task<IDocument> LoadAsync(byte[] file, Action<WordDocumentLoaderOptions> configure)
    {
        await using var stream = new MemoryStream(file);
        return await Loader(configure).LoadAsync(stream);
    }

    private static async Task<NetIndexDocumentLoadException> ShouldBeTooLargeAsync(
        byte[] file, Action<WordDocumentLoaderOptions> configure, string limit)
    {
        var load = () => LoadAsync(file, configure);
        var failure = (await load.Should().ThrowAsync<NetIndexDocumentLoadException>()).Which;
        failure.Reason.Should().Be(DocumentLoadFailureReason.TooLarge);
        failure.Message.Should().Contain(limit);
        return failure;
    }
}
