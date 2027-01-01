using System.Text;

namespace NetIndex.Ingestion.Docx.Internal;

/// <summary>
/// Puts the text of paragraphs together while the document is read. A paragraph that holds others, for example in a text
/// box, comes first and with their text in it; after it each of them follows on its own, in document order.
/// </summary>
internal sealed class ParagraphCollector(WordReadBudget budget)
{
    private readonly StringBuilder _result = new();
    private readonly StringBuilder _text = new();
    private readonly Stack<OpenParagraph> _open = new();
    private readonly List<Paragraph> _finished = [];
    private int _started;
    private int _visible;

    /// <summary>Gets how many paragraphs with visible text were found.</summary>
    public int Count { get; private set; }

    public void Start() => _open.Push(new OpenParagraph(_started++, _text.Length, _visible));

    public void Add(string text)
    {
        if (_open.Count == 0)
        {
            return;
        }

        budget.CheckText((long)_text.Length + text.Length);
        _text.Append(text);
        _visible += string.IsNullOrWhiteSpace(text) ? 0 : 1;
    }

    public void End()
    {
        var paragraph = _open.Pop();
        if (_visible > paragraph.VisibleBefore)
        {
            _finished.Add(new Paragraph(paragraph.Order, paragraph.Start, _text.Length - paragraph.Start));
        }

        if (_open.Count > 0)
        {
            return;
        }

        _finished.Sort(static (left, right) => left.Order.CompareTo(right.Order));

        // To copy a piece out of a builder takes longer the longer that is, and there can be many pieces.
        var text = _finished.Count > 1 ? _text.ToString() : null;
        foreach (var (_, start, length) in _finished)
        {
            budget.TakeText((long)length + Environment.NewLine.Length);
            _ = text is null ? _result.Append(_text, start, length) : _result.Append(text, start, length);
            _result.AppendLine();
            Count++;
        }

        _finished.Clear();
        _text.Clear();
        _started = 0;
        _visible = 0;
    }

    public override string ToString() => _result.ToString();

    private readonly record struct OpenParagraph(int Order, int Start, int VisibleBefore);

    private readonly record struct Paragraph(int Order, int Start, int Length);
}
