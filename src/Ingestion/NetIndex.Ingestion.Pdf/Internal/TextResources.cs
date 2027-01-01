using System.Diagnostics.CodeAnalysis;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Parser.Parts;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.PdfFonts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>The resources of a page without its colours, and with fonts that are checked before the library loads them.</summary>
internal sealed class TextResources(IResourceStore inner, IPdfTokenScanner scanner, PdfReadBudget budget) : IResourceStore
{
    private static readonly NameToken[] Colours = [NameToken.ColorSpace, NameToken.Pattern, NameToken.Shading];

    private const long StepsPerName = 25;
    private const long StepsPerBlendMode = 10;

    private readonly FontCheck _fonts = new(scanner, budget);

    public void LoadResourceDictionary(DictionaryToken resourceDictionary)
    {
        budget.ThrowIfRefused();
        foreach (var colour in Colours)
        {
            if (resourceDictionary.ContainsKey(colour))
            {
                resourceDictionary = resourceDictionary.Without(colour);
            }
        }

        // The library takes over every name in here, each time the page or form is drawn.
        foreach (var part in resourceDictionary.Data.Values)
        {
            if (DirectObjectFinder.TryGet(part, scanner, out DictionaryToken? names))
            {
                budget.TakeSteps(StepsPerName * names.Data.Count);
            }
        }

        _fonts.CheckAll(resourceDictionary);
        inner.LoadResourceDictionary(resourceDictionary);
    }

    public void UnloadResourceDictionary() => inner.UnloadResourceDictionary();

    public IFont? GetFont(NameToken name) => inner.GetFont(name);

    public bool TryGetXObject(NameToken name, [NotNullWhen(true)] out StreamToken? stream) => inner.TryGetXObject(name, out stream);

    public DictionaryToken? GetExtendedGraphicsStateDictionary(NameToken name)
    {
        var state = inner.GetExtendedGraphicsStateDictionary(name);
        if (state is not null && state.TryGet(NameToken.Bm, out var mode)
            && DirectObjectFinder.TryGet(mode, scanner, out ArrayToken? blendModes))
        {
            budget.TakeSteps(StepsPerBlendMode * blendModes.Length);
        }

        return state is not null && state.ContainsKey(NameToken.Smask) ? state.Without(NameToken.Smask) : state;
    }

    public IFont GetFontDirectly(IndirectReferenceToken fontReferenceToken)
    {
        _fonts.Check(fontReferenceToken);
        return inner.GetFontDirectly(fontReferenceToken);
    }

    public bool TryGetNamedColorSpace(NameToken name, out ResourceColorSpace namedColorSpace) =>
        inner.TryGetNamedColorSpace(name, out namedColorSpace);

    public ColorSpaceDetails GetColorSpaceDetails(NameToken? name, DictionaryToken? dictionary) =>
        inner.GetColorSpaceDetails(name, dictionary);

    public DictionaryToken? GetMarkedContentPropertiesDictionary(NameToken name) =>
        inner.GetMarkedContentPropertiesDictionary(name);

    public IReadOnlyDictionary<NameToken, PatternColor> GetPatterns() => inner.GetPatterns();

    public Shading GetShading(NameToken name) => inner.GetShading(name);
}
