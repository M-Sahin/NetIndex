using System.Xml;

namespace NetIndex.Ingestion.Docx.Internal;

/// <summary>
/// The names an XML reader has seen. The reader keeps every different name, and all attributes of the element it is on, so
/// both are counted here, while it reads them.
/// </summary>
internal sealed class BoundedNameTable : NameTable
{
    // A prefix and a name for each attribute, and its namespace.
    private const int MaxLookupsPerNode = 4 * WordReadBudget.MaxAttributesPerElement;

    private int _names;
    private int _lookups;

    /// <summary>Called when the reader moved on to the next node.</summary>
    public void NextNode() => _lookups = 0;

    public override string Add(char[] key, int start, int len)
    {
        if (++_lookups > MaxLookupsPerNode)
        {
            throw WordReadBudget.TooManyAttributes();
        }

        return Get(key, start, len) ?? AddNew(base.Add(key, start, len));
    }

    public override string Add(string key) => Get(key) ?? AddNew(base.Add(key));

    private string AddNew(string name) => ++_names > WordReadBudget.MaxDifferentNames ? throw WordReadBudget.TooManyNames() : name;
}
