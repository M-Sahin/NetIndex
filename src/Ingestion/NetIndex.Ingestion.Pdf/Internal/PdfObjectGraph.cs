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
/// of <c>/Kids</c>. An object may occur more than once in a file, and only the library knows which one counts. So first the
/// references of all of them are followed. If that finds a circle, which happens by chance when one PDF is attached to
/// another, only those count that the library has read so far, and that is checked again with each one it reads.
/// </remarks>
internal sealed class PdfObjectGraph(PdfReadBudget budget)
{
    private const int MaxDepth = 1_000;
    private const long MaxEntries = 1_000_000;
    private const long MaxWork = 200_000_000;
    private const int MaxMemory = 128 * 1024 * 1024;

    /// <summary>In a smaller tree of pages the library notices a circle by itself, and opens the file.</summary>
    private const int MinObjectsOfEndlessPages = 1_000;

    private readonly Dictionary<IndirectReference, List<Version>> _kids = [];
    private readonly Dictionary<IndirectReference, List<Version>> _lists = [];
    private readonly Dictionary<IndirectReference, List<Version>> _same = [];
    private readonly HashSet<IndirectReference> _names = [];
    private readonly HashSet<IndirectReference> _targets = [];

    /// <summary>What becomes known when the library reads a place in the file.</summary>
    private readonly Dictionary<int, Place> _places = [];

    /// <summary>What the objects of the file take in memory once they are read, by place and in the order of the file.</summary>
    private readonly List<(int At, int Cost)> _costs = [];

    private long _work;
    private long _memory;
    private int _readCount;
    private int _nextFullCheck;
    private bool _isChanged;
    private bool _isSuspicious;

    /// <summary>Notes what an object refers to.</summary>
    /// <param name="number">The number of the object, or <see langword="null"/> when it can't be read.</param>
    /// <param name="token">The object.</param>
    /// <param name="readAt">Where the library reads the object, or <see langword="null"/> when it does in any case.</param>
    public void Add(IndirectReference? number, IToken token, int? readAt = null)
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
                Refuse(readAt, () => budget.Refuse(
                    "The PDF file has an object whose number can't be read, so what it refers to can't be checked."));
            }

            return;
        }

        if (kids.Count > 0)
        {
            // There are many lists, and most are of no interest, so those are only followed from something that is.
            var version = new Version([.. kids]) { IsRead = readAt is null };
            _memory += 200 + (16L * kids.Count);
            if (_memory > MaxMemory)
            {
                throw budget.Fixed("has lists of objects that take more bytes of memory", MaxMemory);
            }

            if (readAt is { } at)
            {
                PlaceAt(at).Objects.Add((self, version));
            }

            AddTo(isList || isSame ? _lists : _kids, self, version);
            if (isSame)
            {
                AddTo(_same, self, version);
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

    /// <summary>Refuses the file as soon as the library reads a place, or at once if there is none.</summary>
    public void Refuse(int? readAt, Func<Exception> refusal)
    {
        if (readAt is not { } at)
        {
            throw refusal();
        }

        PlaceAt(at).Refusal ??= refusal;
    }

    /// <summary>Notes what an object takes in memory. The places have to come in the order of the file.</summary>
    public void AddCost(int readAt, int cost) => _costs.Add((readAt, cost));

    /// <summary>Counts an object that the library starts to read, which is where its first word ends.</summary>
    public void OnRead(int position)
    {
        var index = _costs.BinarySearch((position, int.MinValue));
        index = index < 0 ? ~index : index;
        if (index < _costs.Count && _costs[index].At == position)
        {
            budget.TakeObjectMemory(_costs[index].Cost);
            _costs[index] = (position, 0);
        }

        if (!_places.Remove(position, out var place))
        {
            return;
        }

        if (place.Refusal is not null)
        {
            throw place.Refusal();
        }

        foreach (var (self, version) in place.Objects)
        {
            version.IsRead = true;
            _readCount++;

            // A new circle goes through the new object. Anything else grows slowly enough to look at now and then.
            if (_isSuspicious && (_readCount >= _nextFullCheck || Walk([self], Kids) is not null || Walk([self], Same) is not null))
            {
                _nextFullCheck = _readCount + (_readCount / 8);
                CheckWhatIsRead();
            }
        }
    }

    /// <summary>Refuses the file when the objects noted so far refer to each other without end, or in too many ways.</summary>
    public void Check()
    {
        if (!_isChanged)
        {
            return;
        }

        _isChanged = false;
        _isSuspicious = _isSuspicious || FindRefusal() is not null;
        if (_isSuspicious)
        {
            CheckWhatIsRead();
        }
    }

    private void CheckWhatIsRead()
    {
        if (FindRefusal() is { } refusal)
        {
            throw refusal();
        }
    }

    private Func<Exception>? FindRefusal() =>
        Walk(_same.Keys, Same) ?? Walk(_names, Kids)
        ?? (Walk(_kids.Keys, Kids) is { } refusalOfPages && CountKids() >= MinObjectsOfEndlessPages ? refusalOfPages : null);

    private Place PlaceAt(int position)
    {
        if (!_places.TryGetValue(position, out var place))
        {
            _places.Add(position, place = new Place());
        }

        return place;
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

    private static void AddTo(Dictionary<IndirectReference, List<Version>> map, IndirectReference self, Version version)
    {
        if (!map.TryGetValue(self, out var versions))
        {
            map.Add(self, versions = []);
        }

        versions.Add(version);
    }

    private IReadOnlyList<Version> Find(Dictionary<IndirectReference, List<Version>> map, IndirectReference key) =>
        !map.TryGetValue(key, out var versions) ? []
        : !_isSuspicious || versions.TrueForAll(version => version.IsRead) ? versions
        : versions.FindAll(version => version.IsRead);

    private IReadOnlyList<Version> Same(IndirectReference key) => Find(_same, key);

    private IReadOnlyList<Version> Kids(IndirectReference key)
    {
        var kids = Find(_kids, key);
        var lists = Find(_lists, key);
        return kids.Count == 0 ? lists : lists.Count == 0 ? kids : [.. kids, .. lists];
    }

    private int CountKids()
    {
        var objects = new HashSet<IndirectReference>(_kids.Keys);
        foreach (var version in _kids.Values.SelectMany(versions => versions))
        {
            _work += version.References.Length;
            objects.UnionWith(version.References);
        }

        // A list that holds the kids is one more step, and holds others.
        foreach (var reference in objects.ToArray())
        {
            foreach (var version in Find(_lists, reference))
            {
                objects.UnionWith(version.References);
            }
        }

        return objects.Count;
    }

    /// <summary>Follows every reference from the given objects, and returns how to refuse the file if that would not end.</summary>
    private Func<Exception>? Walk(
        IReadOnlyCollection<IndirectReference> from, Func<IndirectReference, IReadOnlyList<Version>> next)
    {
        var done = new Dictionary<IndirectReference, (long Entries, int Depth)>();
        var open = new HashSet<IndirectReference>();
        var steps = new Stack<Step>();
        foreach (var start in from)
        {
            _work++;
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

    /// <summary>One occurrence of an object in the file.</summary>
    private sealed class Version(IndirectReference[] references)
    {
        public IndirectReference[] References => references;

        /// <summary>Gets or sets whether the library has read this one.</summary>
        public bool IsRead { get; set; }
    }

    /// <summary>A place where an object starts.</summary>
    private sealed class Place
    {
        public List<(IndirectReference Self, Version Version)> Objects { get; } = [];

        public Func<Exception>? Refusal { get; set; }
    }

    /// <summary>An object whose references are being followed.</summary>
    private sealed class Step(IndirectReference self, IReadOnlyList<Version> versions)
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
                if (_index < versions[_version].References.Length)
                {
                    child = versions[_version].References[_index++];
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
