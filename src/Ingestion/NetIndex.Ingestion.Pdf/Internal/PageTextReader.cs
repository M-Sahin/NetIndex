using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Geometry;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Parser;
using UglyToad.PdfPig.PdfFonts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Follows the drawing instructions of a page for its text only.</summary>
/// <remarks>
/// The base class does the work: fonts, positions and forms. The library's own version also keeps every character, line and
/// picture of a page, which takes a hundred times the size of the page, and works out its colours.
/// </remarks>
internal sealed class PageTextReader(
    int pageNumber,
    IResourceStore resourceStore,
    IPdfTokenScanner scanner,
    IPageContentParser contentParser,
    ILookupFilterProvider filters,
    CropBox cropBox,
    UserSpaceUnit userSpaceUnit,
    PageRotationDegrees rotation,
    TransformationMatrix initialMatrix,
    ParsingOptions options,
    PdfReadBudget budget,
    PageText text)
    : BaseStreamProcessor<PageText>(
        pageNumber, resourceStore, scanner, contentParser, filters, cropBox, userSpaceUnit, rotation, in initialMatrix, options)
{
    private const long StepsPerNumber = 10;

    private int _formDepth;

    public override PageText Process(int pageNumberCurrent, IReadOnlyList<IGraphicsStateOperation> operations)
    {
        PageNumber = pageNumberCurrent;
        CloneAllStates();
        ProcessOperations(operations);
        return text;
    }

    public override void RenderGlyph(
        IFont font,
        CurrentGraphicsState currentState,
        double fontSize,
        double pointSize,
        int code,
        string unicode,
        long currentOffset,
        in TransformationMatrix renderingMatrix,
        in TransformationMatrix textMatrix,
        in TransformationMatrix transformationMatrix,
        CharacterBoundingBox characterBoundingBox)
    {
        budget.ThrowIfCancelled();
        var box = PerformantRectangleTransformer.Transform(
            in renderingMatrix,
            in textMatrix,
            in transformationMatrix,
            new PdfRectangle(0, 0, characterBoundingBox.Width, UserSpaceUnit.PointMultiples));
        text.Add(
            new PageText.Character(
                unicode, pointSize, box.BottomLeft.X, box.BottomLeft.Y, box.BottomRight.X, TextSequence),
            isFirstInText: currentOffset <= 0);
    }

    public override void PushState()
    {
        budget.CheckSavedStates(StackSize);
        base.PushState();
    }

    protected override void ProcessFormXObject(StreamToken formStream, NameToken xObjectName)
    {
        if (++_formDepth > ParsingOptions.MaxStackDepth)
        {
            throw budget.TooDeep(ParsingOptions.MaxStackDepth);
        }

        if (formStream.StreamDictionary.TryGet(NameToken.Bbox, PdfScanner, out ArrayToken? corners))
        {
            budget.TakeSteps(StepsPerNumber * corners.Length);
        }

        base.ProcessFormXObject(formStream, xObjectName);
        _formDepth--;
    }

    public override void BeginInlineImage()
    {
    }

    public override void SetInlineImageProperties(IReadOnlyDictionary<NameToken, IToken> properties)
    {
        // A picture without these isn't one. Then its data may go on to the end of the page, and take the text with it.
        Require(value => value is NumericToken, NameToken.Width, NameToken.W);
        Require(value => value is NumericToken, NameToken.Height, NameToken.H);
        if (!Has(value => value is BooleanToken { Data: true }, NameToken.ImageMask, NameToken.Im))
        {
            Require(value => value is NumericToken, NameToken.BitsPerComponent, NameToken.Bpc);
            Require(value => value is NameToken or ArrayToken { Length: > 0 }, NameToken.ColorSpace, NameToken.Cs);
        }

        bool Has(Func<IToken, bool> isRight, NameToken name, NameToken shortName) =>
            properties.Any(entry => (entry.Key == name || entry.Key == shortName) && isRight(entry.Value));

        void Require(Func<IToken, bool> isRight, NameToken name, NameToken shortName)
        {
            if (!Has(isRight, name, shortName))
            {
                throw new PdfDocumentFormatException($"Inline image dictionary missing required entry {name}/{shortName}.");
            }
        }
    }

    public override void EndInlineImage(Memory<byte> bytes)
    {
    }

    protected override void RenderInlineImage(InlineImage inlineImage)
    {
    }

    protected override void RenderXObjectImage(XObjectContentRecord xObjectContentRecord)
    {
    }

    public override void PaintShading(NameToken shadingName)
    {
    }

    public override void BeginMarkedContent(NameToken name, NameToken? propertyDictionaryName, DictionaryToken? properties)
    {
    }

    public override void EndMarkedContent()
    {
    }

    public override void BeginSubpath()
    {
    }

    public override PdfPoint? CloseSubpath() => null;

    public override void StrokePath(bool close)
    {
    }

    public override void FillPath(FillingRule fillingRule, bool close)
    {
    }

    public override void FillStrokePath(FillingRule fillingRule, bool close)
    {
    }

    public override void MoveTo(double x, double y)
    {
    }

    public override void BezierCurveTo(double x2, double y2, double x3, double y3)
    {
    }

    public override void BezierCurveTo(double x1, double y1, double x2, double y2, double x3, double y3)
    {
    }

    public override void LineTo(double x, double y)
    {
    }

    public override void Rectangle(double x, double y, double width, double height)
    {
    }

    public override void EndPath()
    {
    }

    public override void ClosePath()
    {
    }

    public override void ModifyClippingIntersect(FillingRule clippingRule)
    {
    }

    protected override void ClipToRectangle(PdfRectangle rectangle, FillingRule clippingRule)
    {
    }
}
