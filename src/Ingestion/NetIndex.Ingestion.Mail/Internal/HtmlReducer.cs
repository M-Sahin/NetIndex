using System.Text;
using MimeKit.Text;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>
/// Reduces an HTML body to text. It renders nothing and requests nothing: it reads tags, drops what is not text or is
/// plainly hidden, and turns layout into line breaks. Runs in one pass, with an amount of work that grows only with the
/// length of the input.
/// </summary>
internal sealed class HtmlReducer
{
    /// <summary>Elements open at once. No mail comes near it; what nests deeper is cut there.</summary>
    private const int MaxOpenElements = 10_000;

    private const int MaxComparedLinkText = 2_048;

    private readonly BodyText _body;
    private readonly List<Element> _open = [];
    private readonly Dictionary<string, int> _nearest = new(StringComparer.OrdinalIgnoreCase);
    private readonly StringBuilder _linkText = new();
    private int _hidden;
    private int _preformatted;
    private int _breaks;
    private bool _space;
    private bool _bullet;
    private bool _started;

    private HtmlReducer(BodyText body) => _body = body;

    /// <summary>How many characters of HTML are read for a body limit. Markup is a multiple of the text it carries.</summary>
    public static long InputLimit(int bodyLimit) => Math.Max(10L * bodyLimit, 1_000_000);

    /// <summary>Appends the text of <paramref name="html"/> to <paramref name="body"/>.</summary>
    public static void Reduce(TextReader html, BodyText body, int bodyLimit, CancellationToken cancellationToken)
    {
        using var reader = new CappedReader(html, InputLimit(bodyLimit), cancellationToken);
        var tokenizer = new HtmlTokenizer(reader)
        {
            DecodeCharacterReferences = true,
            IgnoreTruncatedTags = true,
            MaxElementDepth = MaxOpenElements * 2,
            LimitExceededBehavior = HtmlLimitExceededBehavior.Throw,
        };
        body.StartParagraph();
        var reducer = new HtmlReducer(body);
        try
        {
            while (!body.IsFull && tokenizer.ReadNextToken(out var token))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!reducer.Read(token))
                {
                    body.Cut();
                    break;
                }
            }
        }
        catch (FormatException)
        {
            // Too deep for the tokenizer to follow; what comes after it could be misread, hidden text included.
            body.Cut();
        }

        if (reader.CutShort)
        {
            body.Cut();
        }

        reducer.CloseTo(0);
    }

    private bool Read(HtmlToken token)
    {
        switch (token)
        {
            case HtmlTagToken { IsEndTag: false } tag:
                return Start(tag);
            case HtmlTagToken tag:
                End(tag);
                return true;
            case HtmlDataToken data when data.Kind is HtmlTokenKind.Data or HtmlTokenKind.CData:
                Text(data.Data);
                return true;
            default:
                return true;
        }
    }

    private bool Start(HtmlTagToken tag)
    {
        var name = tag.Name;
        var kind = KindOf(name);
        if (TopIs("head") && !IsHeadContent(name))
        {
            CloseTo(_open.Count - 1);
        }

        CloseImplied(name, kind);
        switch (name.ToLowerInvariant())
        {
            case "br":
                LineBreak();
                return true;
            case "hr":
                Break(2);
                return true;
            case "td" or "th":
                _space = true;
                break;
        }

        if (kind.HasFlag(ElementKind.Void))
        {
            return true;
        }

        if (_open.Count >= MaxOpenElements)
        {
            return false;
        }

        if (name.Equals("a", StringComparison.OrdinalIgnoreCase) && _nearest.TryGetValue("a", out var link) && link >= 0)
        {
            Close(link);
        }

        var hidden = kind.HasFlag(ElementKind.Dropped) || IsHidden(tag);
        if (!hidden)
        {
            Break(BreaksOf(name, kind));
        }

        Push(name, kind, tag, hidden);
        if (name.Equals("li", StringComparison.OrdinalIgnoreCase) && _hidden == 0)
        {
            _bullet = true;
        }

        return true;
    }

    private void End(HtmlTagToken tag)
    {
        var name = tag.Name;
        if (name.Equals("br", StringComparison.OrdinalIgnoreCase))
        {
            LineBreak();
            return;
        }

        if (!_nearest.TryGetValue(name, out var at) || at < 0)
        {
            // By the HTML standard a paragraph that ends without a start is an empty one.
            Break(name.Equals("p", StringComparison.OrdinalIgnoreCase) ? BreaksOf(name, KindOf(name)) : 0);
            return;
        }

        var kind = KindOf(name);
        var top = _open[^1];
        if (kind.HasFlag(ElementKind.Table))
        {
            if (at >= top.Table || name.Equals("table", StringComparison.OrdinalIgnoreCase))
            {
                CloseTo(at);
            }
        }
        else if (kind.HasFlag(ElementKind.Dropped))
        {
            CloseTo(at);
        }
        else if ((kind & (ElementKind.Block | ElementKind.Boundary)) != 0)
        {
            if (at >= top.Boundary)
            {
                CloseTo(at);
            }
        }
        else if (at > top.Block)
        {
            CloseTo(at);
        }
        else if (kind.HasFlag(ElementKind.Formatting))
        {
            // <b><div></b>: the bold ends here, the block goes on.
            Close(at);
        }
    }

    private void Text(string data)
    {
        if (TopIs("head") && !string.IsNullOrWhiteSpace(data))
        {
            CloseTo(_open.Count - 1);
        }

        if (_hidden > 0)
        {
            return;
        }

        foreach (var c in data)
        {
            if (_preformatted > 0)
            {
                // The line break right after the opening tag is not part of the text.
                if (c is '\r' or '\n' && (_breaks > 0 || !_started))
                {
                    continue;
                }

                Flush();
                Write(c == '\u00A0' ? ' ' : c);
            }
            else if (c is ' ' or '\t' or '\r' or '\n' or '\f' or '\u00A0')
            {
                _space = true;
            }
            else
            {
                Flush();
                Write(c);
            }
        }
    }

    /// <summary>Writes the breaks, bullet and space that were waiting for something visible.</summary>
    private void Flush()
    {
        if (_started && _breaks > 0)
        {
            _body.Append("\n\n".AsSpan(0, _breaks));
        }
        else if (_started && _space)
        {
            Write(' ');
        }

        _breaks = 0;
        _space = false;
        _started = true;
        if (_bullet)
        {
            _body.Append("- ");
            _bullet = false;
        }
    }

    private void Write(char c)
    {
        _body.Append([c]);
        if (_linkText.Length <= MaxComparedLinkText && _nearest.TryGetValue("a", out var link) && link >= 0)
        {
            _linkText.Append(c);
        }
    }

    private void LineBreak()
    {
        if (_hidden == 0)
        {
            _breaks = Math.Min(_breaks + 1, 2);
            _space = false;
        }
    }

    private void Break(int count)
    {
        if (count > 0 && _hidden == 0)
        {
            _breaks = Math.Max(_breaks, count);
            _space = false;
        }
    }

    private void Push(string name, ElementKind kind, HtmlTagToken tag, bool hidden)
    {
        var index = _open.Count;
        var parent = index > 0 ? _open[^1] : new Element { Block = -1, Boundary = -1, Table = -1, Paragraph = -1, Item = -1, Term = -1, Cell = -1, Row = -1, Section = -1 };
        var boundary = kind.HasFlag(ElementKind.Boundary);
        var list = name.ToLowerInvariant() is "ul" or "ol" or "menu" or "dir";
        var table = name.Equals("table", StringComparison.OrdinalIgnoreCase);

        int Scope(int inherited, bool self, bool barrier) => self ? index : barrier ? -1 : inherited;
        bool Is(string other) => name.Equals(other, StringComparison.OrdinalIgnoreCase);

        _open.Add(new Element
        {
            Name = name,
            Kind = kind,
            Hidden = hidden,
            Previous = _nearest.GetValueOrDefault(name, -1),
            Address = Is("a") && !hidden && _hidden == 0 ? AddressOf(tag) : null,
            Block = kind.HasFlag(ElementKind.Block) || boundary ? index : parent.Block,
            Boundary = boundary ? index : parent.Boundary,
            Table = table ? index : parent.Table,
            Paragraph = Scope(parent.Paragraph, Is("p"), boundary),
            Item = Scope(parent.Item, Is("li"), boundary || list),
            Term = Scope(parent.Term, Is("dt") || Is("dd"), boundary || Is("dl")),
            Cell = Scope(parent.Cell, Is("td") || Is("th"), table),
            Row = Scope(parent.Row, Is("tr"), table),
            Section = Scope(parent.Section, Is("tbody") || Is("thead") || Is("tfoot"), table),
        });
        _nearest[name] = index;
        if (hidden)
        {
            _hidden++;
        }

        if (kind.HasFlag(ElementKind.Preformatted))
        {
            _preformatted++;
        }

        if (Is("a"))
        {
            _linkText.Clear();
        }
    }

    /// <summary>Closes the elements that a start tag ends without an end tag: a new paragraph, item, cell or row.</summary>
    private void CloseImplied(string name, ElementKind kind)
    {
        if (_open.Count == 0)
        {
            return;
        }

        switch (name.ToLowerInvariant())
        {
            case "li":
                CloseFrom(_open[^1].Item);
                break;
            case "dt" or "dd":
                CloseFrom(_open[^1].Term);
                break;
            case "td" or "th":
                CloseFrom(_open[^1].Cell);
                break;
            case "tr":
                CloseFrom(_open[^1].Row >= 0 ? _open[^1].Row : _open[^1].Cell);
                break;
            case "tbody" or "thead" or "tfoot":
                var top = _open[^1];
                CloseFrom(top.Section >= 0 ? top.Section : top.Row >= 0 ? top.Row : top.Cell);
                break;
            case "option" or "optgroup" when TopIs("option"):
                CloseTo(_open.Count - 1);
                break;
        }

        if (_open.Count > 0 && (kind.HasFlag(ElementKind.Block) || name.Equals("hr", StringComparison.OrdinalIgnoreCase)))
        {
            CloseFrom(_open[^1].Paragraph);
        }
    }

    private void CloseFrom(int index)
    {
        if (index >= 0)
        {
            CloseTo(index);
        }
    }

    private void CloseTo(int index)
    {
        while (_open.Count > index)
        {
            var element = _open[^1];
            if (!element.Closed)
            {
                Leave(element);
            }

            _open.RemoveAt(_open.Count - 1);
        }
    }

    /// <summary>Ends one element while those inside it stay open.</summary>
    private void Close(int index)
    {
        var element = _open[index];
        Leave(element);
        element.Closed = true;
    }

    private void Leave(Element element)
    {
        _nearest[element.Name] = element.Previous;
        if (element.Address is { } address && _hidden == 0)
        {
            WriteAddress(address);
        }

        if (element.Kind.HasFlag(ElementKind.Preformatted))
        {
            _preformatted--;
        }

        if (element.Hidden)
        {
            _hidden--;
            return;
        }

        Break(BreaksOf(element.Name, element.Kind));
        if (element.Name.Equals("li", StringComparison.OrdinalIgnoreCase))
        {
            _bullet = false;
        }
    }

    private void WriteAddress(string address)
    {
        var text = _linkText.ToString().Trim();
        if (text.Length > 0 && !Comparable(text).Equals(Comparable(address), StringComparison.OrdinalIgnoreCase))
        {
            _body.Append(" (");
            _body.Append(address);
            _body.Append(")");
        }
    }

    private static ReadOnlySpan<char> Comparable(ReadOnlySpan<char> address)
    {
        foreach (var scheme in (ReadOnlySpan<string>)["https://", "http://", "mailto:"])
        {
            if (address.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                address = address[scheme.Length..];
                break;
            }
        }

        return address.TrimEnd('/');
    }

    private static string? AddressOf(HtmlTagToken tag)
    {
        if (!tag.Attributes.TryGetValue("href", out var attribute) || attribute.Value is not { } value)
        {
            return null;
        }

        var address = string.Concat(value.Where(c => !char.IsControl(c))).Trim();
        if (address.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            var recipient = address["mailto:".Length..].Split('?')[0];
            return recipient.Length > 0 ? recipient : null;
        }

        // A place on the same page, a script, or the target's own bytes: not an address.
        string[] none = ["#", "javascript:", "vbscript:", "data:", "cid:"];
        return address.Length == 0 || none.Any(start => address.StartsWith(start, StringComparison.OrdinalIgnoreCase)) ? null : address;
    }

    private bool TopIs(string name) => _open.Count > 0 && _open[^1].Name.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static bool IsHidden(HtmlTagToken tag)
        => tag.Attributes.TryGetValue("hidden", out _)
            || (tag.Name.Equals("dialog", StringComparison.OrdinalIgnoreCase) && !tag.Attributes.TryGetValue("open", out _))
            || (tag.Attributes.TryGetValue("style", out var style) && style.Value is { } css && InlineStyle.Hides(css));

    private static bool IsHeadContent(string name) => name.ToLowerInvariant()
        is "title" or "meta" or "link" or "style" or "script" or "base" or "basefont" or "bgsound" or "noscript" or "template" or "noframes" or "xml" or "head";

    private static int BreaksOf(string name, ElementKind kind) => name.ToLowerInvariant() switch
    {
        "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "blockquote" => 2,
        "td" or "th" => 0,
        _ => (kind & (ElementKind.Block | ElementKind.Table)) != 0 ? 1 : 0,
    };

    private static ElementKind KindOf(string name) => name.ToLowerInvariant() switch
    {
        "area" or "base" or "basefont" or "bgsound" or "br" or "col" or "embed" or "frame" or "hr" or "img" or "image" or "input" or "keygen"
            or "link" or "meta" or "param" or "source" or "track" or "wbr" => ElementKind.Void,
        "head" or "script" or "style" or "title" or "template" or "iframe" or "noframes" or "noembed"
            or "datalist" or "audio" or "video" or "canvas" => ElementKind.Dropped,
        "table" => ElementKind.Block | ElementKind.Table | ElementKind.Boundary,
        "caption" or "td" or "th" => ElementKind.Table | ElementKind.Boundary | ElementKind.Block,
        "tr" or "tbody" or "thead" or "tfoot" or "colgroup" => ElementKind.Table | ElementKind.Block,
        "pre" or "listing" or "xmp" or "plaintext" or "textarea" => ElementKind.Block | ElementKind.Preformatted,
        "object" or "marquee" or "applet" or "html" => ElementKind.Boundary,
        "body" or "address" or "article" or "aside" or "blockquote" or "center" or "dd" or "details" or "dialog" or "dir" or "div" or "dl" or "dt"
            or "fieldset" or "figcaption" or "figure" or "footer" or "form" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "header" or "hgroup"
            or "li" or "main" or "menu" or "nav" or "ol" or "p" or "search" or "section" or "summary" or "ul" => ElementKind.Block,
        "a" or "b" or "big" or "code" or "em" or "font" or "i" or "nobr" or "s" or "small" or "strike" or "strong" or "tt" or "u" => ElementKind.Formatting,
        _ => ElementKind.None,
    };

    [Flags]
    private enum ElementKind
    {
        None = 0,
        Void = 1,
        Block = 2,
        Formatting = 4,
        Table = 8,
        Boundary = 16,
        Dropped = 32,
        Preformatted = 64,
    }

    /// <summary>
    /// An open element. The indexes point at the nearest open element of a kind, itself included, so that no tag needs a
    /// search through the elements around it.
    /// </summary>
    private sealed class Element
    {
        public string Name { get; init; } = string.Empty;

        public ElementKind Kind { get; init; }

        public bool Hidden { get; init; }

        public bool Closed { get; set; }

        public string? Address { get; init; }

        public int Previous { get; init; }

        public int Block { get; init; }

        public int Boundary { get; init; }

        public int Table { get; init; }

        public int Paragraph { get; init; }

        public int Item { get; init; }

        public int Term { get; init; }

        public int Cell { get; init; }

        public int Row { get; init; }

        public int Section { get; init; }
    }
}
