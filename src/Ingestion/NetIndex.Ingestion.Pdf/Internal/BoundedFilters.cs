using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Tokenization.Scanner;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>The library's own filters, each of which first finds out how much a stream unpacks to.</summary>
internal sealed class BoundedFilters(PdfReadBudget budget, StreamUse use, PdfObjectGraph? graph = null) : IFilterProvider
{
    public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary) =>
        Wrap(DefaultFilterProvider.Instance.GetFilters(dictionary));

    public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names) =>
        Wrap(DefaultFilterProvider.Instance.GetNamedFilters(names));

    public IReadOnlyList<IFilter> GetAllFilters() => Wrap(DefaultFilterProvider.Instance.GetAllFilters());

    private BoundedFilter[] Wrap(IReadOnlyList<IFilter> filters)
    {
        if (filters.Count == 0)
        {
            return [new BoundedFilter(inner: null, budget, use, graph)];
        }

        var bounded = new BoundedFilter[filters.Count];
        for (var i = 0; i < bounded.Length; i++)
        {
            bounded[i] = new BoundedFilter(filters[i], budget, use, i == bounded.Length - 1 ? graph : null);
        }

        return bounded;
    }
}

/// <summary>The filters for the content of pages and forms, which has a limit of its own, packed or not.</summary>
/// <remarks>The content of a page may consist of many streams, so they are counted together until they are parsed.</remarks>
internal sealed class ContentFilters(ILookupFilterProvider inner, PdfReadBudget budget) : ILookupFilterProvider
{
    public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary, IPdfTokenScanner scanner) =>
        ForContent(inner.GetFilters(dictionary, scanner));

    public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary) => ForContent(inner.GetFilters(dictionary));

    public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names) => ForContent(inner.GetNamedFilters(names));

    public IReadOnlyList<IFilter> GetAllFilters() => inner.GetAllFilters();

    private IFilter[] ForContent(IReadOnlyList<IFilter> filters)
    {
        if (filters.Count == 0)
        {
            return [new BoundedFilter(inner: null, budget, StreamUse.Content)];
        }

        var all = filters.ToArray();
        all[^1] = ((BoundedFilter)all[^1]).ForContent();
        return all;
    }
}
