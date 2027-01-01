using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>
/// Which objects of a file refer to each other in the places where the library follows a reference without looking whether
/// it was there before. A circle there would end the process, and objects that are referred to twice at every level would
/// keep it busy for ever.
/// </summary>
/// <remarks>
/// These places are an object that is no more than a reference, the tree of names and the tree of pages. Both trees are made
/// of <c>/Kids</c>. An object may occur more than once in a file, and only the library knows which one counts, so the
/// references of all of them are followed.
/// </remarks>
internal sealed class PdfObjectGraph(PdfReadBudget budget)
{
    private const int MaxDepth = 1_000;
    private const long MaxEntries = 1_000_000;
    private const long MaxWork = 200_000_000;

    /// <summary>In a smaller tree of pages the library notices a circle by itself, and opens the file.</summary>
    private const int MinObjectsOfEndlessPages = 1_000;

    private readonly Dictionary<IndirectReference, List<IndirectReference[]>> _kids = [];
    private readonly Dictionary<IndirectReference, List<IndirectReference[]>> _lists = [];
    private readonly Dictionary<IndirectReference, List<IndirectReference[]>> _same = [];
    private readonly HashSet<IndirectReference> _names = [];
    private readonly HashSet<IndirectReference> _targets = [];
    private long _work;
    private bool _isChanged;

    /// <summary>Notes what an object refers to.</summary>
    /// <param name="number">The number of the object, or <see langword="null"/> when it can't be read.</param>
    /// <param name="token">The object.</param>
    public void Add(IndirectReference? number, IToken token)
    {
        var kids = new List<IndirectReference>();
        var names = new List<IndirectReference>();
        var hasNames = false;
        var isList = false;
        var isSame = false;
        switch (token)
        {
            case IndirectReferenceToken reference:
                kids.Add(reference.Data);
                isSame = true;
                break;
            case ArrayToken array:
                AddReferences(array, kids);
                isList = true;
                isSame = array.Length == 1 && kids.Count == 1;
                break;
            case DictionaryToken dictionary:
                Collect(dictionary, kids, names, ref hasNames);
                break;
        }

        if (number is not { } self)
        {
            if (kids.Count > 0)
            {
                throw budget.Refuse("The PDF file has an object whose number can't be read, so what it refers to can't be checked.");
            }

            return;
        }

        if (kids.Count > 0)
        {
            // There are many lists, and most are of no interest, so those are only followed from something that is.
            AddTo(isList || isSame ? _lists : _kids, self, kids);
            if (isSame)
            {
                AddTo(_same, self, kids);
            }

            if (!isList || isSame)
            {
                _targets.UnionWith(kids);
                _isChanged = true;
            }
        }

        if (hasNames)
        {
            _names.Add(self);
            _names.UnionWith(names);
            _targets.UnionWith(names);
            _isChanged = true;
        }

        _isChanged |= _targets.Contains(self);
    }

    /// <summary>Refuses the file when the objects noted so far refer to each other without end, or in too many ways.</summary>
    public void Check()
    {
        if (!_isChanged)
        {
            return;
        }

        _isChanged = false;
        if ((Walk(_same.Keys, key => Find(_same, key)) ?? Walk(_names, Kids)) is { } refusal)
        {
            throw refusal();
        }

        if (Walk(_kids.Keys, Kids) is { } refusalOfPages && CountKids() >= MinObjectsOfEndlessPages)
        {
            throw refusalOfPages();
        }
    }

    private static void AddReferences(ArrayToken array, List<IndirectReference> references)
    {
        foreach (var item in array.Data)
        {
            if (item is IndirectReferenceToken reference)
            {
                references.Add(reference.Data);
            }
        }
    }

    private static void Collect(IToken token, List<IndirectReference> kids, List<IndirectReference> names, ref bool hasNames)
    {
        if (token is ArrayToken array)
        {
            foreach (var item in array.Data)
            {
                Collect(item, kids, names, ref hasNames);
            }

            return;
        }

        if (token is not DictionaryToken dictionary)
        {
            return;
        }

        foreach (var (key, value) in dictionary.Data)
        {
            if (key == "Kids")
            {
                if (value is ArrayToken list)
                {
                    AddReferences(list, kids);
                }
                else if (value is IndirectReferenceToken reference)
                {
                    kids.Add(reference.Data);
                }
            }
            else if (key == "Dests")
            {
                hasNames = true;
                if (value is IndirectReferenceToken reference)
                {
                    names.Add(reference.Data);
                }
            }

            Collect(value, kids, names, ref hasNames);
        }
    }

    private static void AddTo(
        Dictionary<IndirectReference, List<IndirectReference[]>> map, IndirectReference self, List<IndirectReference> references)
    {
        if (!map.TryGetValue(self, out var versions))
        {
            map.Add(self, versions = []);
        }

        versions.Add([.. references]);
    }

    private static IReadOnlyList<IndirectReference[]> Find(
        Dictionary<IndirectReference, List<IndirectReference[]>> map, IndirectReference key) =>
        map.TryGetValue(key, out var versions) ? versions : [];

    private IReadOnlyList<IndirectReference[]> Kids(IndirectReference key)
    {
        var kids = Find(_kids, key);
        var lists = Find(_lists, key);
        return kids.Count == 0 ? lists : lists.Count == 0 ? kids : [.. kids, .. lists];
    }

    private int CountKids()
    {
        var objects = new HashSet<IndirectReference>(_kids.Keys);
        foreach (var references in _kids.Values.SelectMany(versions => versions))
        {
            _work += references.Length;
            objects.UnionWith(references);
        }

        // A list that holds the kids is one more step, and holds others.
        foreach (var reference in objects.ToArray())
        {
            foreach (var references in Find(_lists, reference))
            {
                objects.UnionWith(references);
            }
        }

        return objects.Count;
    }

    /// <summary>Follows every reference from the given objects, and returns how to refuse the file if that would not end.</summary>
    private Func<Exception>? Walk(
        IReadOnlyCollection<IndirectReference> from, Func<IndirectReference, IReadOnlyList<IndirectReference[]>> next)
    {
        var done = new Dictionary<IndirectReference, (long Entries, int Depth)>();
        var open = new HashSet<IndirectReference>();
        var steps = new Stack<Step>();
        foreach (var start in from)
        {
            if (done.ContainsKey(start))
            {
                continue;
            }

            open.Add(start);
            steps.Push(new Step(start, next(start)));
            while (steps.TryPeek(out var step))
            {
                if (!step.TryMoveNext(out var child))
                {
                    steps.Pop();
                    open.Remove(step.Self);
                    done.Add(step.Self, (step.MaxEntries, step.Depth));
                    if (steps.TryPeek(out var parent))
                    {
                        parent.Take(step.MaxEntries, step.Depth);
                    }

                    if (step.MaxEntries > MaxEntries)
                    {
                        return () => budget.Fixed("lists its pages or names in more entries", MaxEntries);
                    }

                    continue;
                }

                if (++_work > MaxWork)
                {
                    throw budget.TooMuchWork();
                }

                if ((_work & 0xFFFF) == 0)
                {
                    budget.ThrowIfCancelled();
                }

                if (done.TryGetValue(child, out var known))
                {
                    step.Take(known.Entries, known.Depth);
                }
                else if (!open.Add(child))
                {
                    return () => budget.Endless("an object");
                }
                else
                {
                    steps.Push(new Step(child, next(child)));
                }

                if (steps.Count > MaxDepth || step.Depth > MaxDepth)
                {
                    return () => budget.TooDeep(MaxDepth);
                }
            }
        }

        return null;
    }

    /// <summary>An object whose references are being followed.</summary>
    private sealed class Step(IndirectReference self, IReadOnlyList<IndirectReference[]> versions)
    {
        private int _version;
        private int _index;
        private long _entries = 1;

        public IndirectReference Self => self;

        /// <summary>Gets how many entries the library meets below this object, in the version of it that has most.</summary>
        public long MaxEntries { get; private set; } = 1;

        public int Depth { get; private set; } = 1;

        public void Take(long entries, int depth)
        {
            _entries = Math.Min(long.MaxValue / 2, _entries + entries);
            MaxEntries = Math.Max(MaxEntries, _entries);
            Depth = Math.Max(Depth, depth + 1);
        }

        public bool TryMoveNext(out IndirectReference child)
        {
            while (_version < versions.Count)
            {
                if (_index < versions[_version].Length)
                {
                    child = versions[_version][_index++];
                    return true;
                }

                _version++;
                _index = 0;
                _entries = 1;
            }

            child = default;
            return false;
        }
    }
}
