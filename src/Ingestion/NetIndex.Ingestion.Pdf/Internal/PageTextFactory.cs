using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Geometry;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Outline.Destinations;
using UglyToad.PdfPig.Parser;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Makes the library read pages with <see cref="PageTextReader"/>.</summary>
/// <remarks>The library makes this object, with the parameters it prescribes, so the rest comes along with the options.</remarks>
internal sealed class PageTextFactory : BasePageFactory<PageText>
{
    private readonly PageReadLog _context;

    public PageTextFactory(
        IPdfTokenScanner scanner,
        IResourceStore resourceStore,
        ILookupFilterProvider filters,
        IPageContentParser contentParser,
        ParsingOptions options)
        : this(scanner, resourceStore, filters, contentParser, options, (PageReadLog)options.Logger)
    {
    }

    private PageTextFactory(
        IPdfTokenScanner scanner,
        IResourceStore resourceStore,
        ILookupFilterProvider filters,
        IPageContentParser contentParser,
        ParsingOptions options,
        PageReadLog context)
        : base(
            scanner,
            new TextResources(resourceStore, scanner, context.Budget),
            new ContentFilters(filters, context.Budget),
            new TextContentParser(contentParser, context.Budget),
            options) => _context = context;

    protected override PageText ProcessPage(
        int pageNumber,
        DictionaryToken dictionary,
        NamedDestinations namedDestinations,
        MediaBox mediaBox,
        CropBox cropBox,
        UserSpaceUnit userSpaceUnit,
        PageRotationDegrees rotation,
        TransformationMatrix initialMatrix,
        IReadOnlyList<IGraphicsStateOperation> operations)
    {
        if (operations.Count > 0)
        {
            new PageTextReader(
                pageNumber,
                ResourceStore,
                PdfScanner,
                PageContentParser,
                FilterProvider,
                cropBox,
                userSpaceUnit,
                rotation,
                initialMatrix,
                ParsingOptions,
                _context.Budget,
                _context.Text).Process(pageNumber, operations);
        }

        _context.Text.EndPage();
        return _context.Text;
    }
}
