using System.Text;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>
/// Collects a message's body text, cleaned, up to a limit: lines end in <c>\n</c> and have no trailing space, the text
/// starts and ends with a visible character, and it holds nothing a database refuses (NUL, controls, lone surrogates)
/// or a reader cannot see (<see cref="FieldText.IsInvisible"/>).
/// </summary>
internal sealed class BodyText(int limit)
{
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _spaces = new();
    private long _newLines;
    private char _highSurrogate;
    private long _returns;

    /// <summary>Gets whether visible text did not fit, or a caller had to stop reading before the end.</summary>
    public bool Truncated { get; private set; }

    public bool IsEmpty => _text.Length == 0;

    /// <summary>Gets whether nothing more can be added.</summary>
    public bool IsFull { get; private set; }

    /// <summary>Records that there was more text than was handed over.</summary>
    public void Cut() => Truncated = true;

    /// <summary>What follows is separated from what is there by an empty line.</summary>
    public void StartParagraph()
    {
        _highSurrogate = default;
        _returns = 0;
        _spaces.Clear();
        _newLines = Math.Max(_newLines, 2);
    }

    public void Append(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (IsFull)
            {
                return;
            }

            Append(c);
        }
    }

    public void Clear()
    {
        _text.Clear();
        _spaces.Clear();
        _newLines = 0;
        Truncated = false;
        IsFull = false;
    }

    public bool StartsWith(string value)
    {
        if (_text.Length < value.Length)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (_text[i] != value[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Takes out every block from a line that starts with one marker to the line with the other, or to the end.
    /// </summary>
    /// <returns>Whether there was one.</returns>
    public bool Remove(string firstLine, string lastLine)
    {
        var text = _text.ToString();
        var kept = new StringBuilder();
        var from = 0;
        for (var at = 0; (at = text.IndexOf(firstLine, at, StringComparison.Ordinal)) >= 0;)
        {
            if (at > 0 && text[at - 1] != '\n')
            {
                at += firstLine.Length;
                continue;
            }

            Keep(text.AsSpan(from, at - from));
            var end = text.IndexOf(lastLine, at, StringComparison.Ordinal);
            from = at = end < 0 ? text.Length : end + lastLine.Length;
        }

        if (from == 0)
        {
            return false;
        }

        Keep(text.AsSpan(from));
        _text.Clear().Append(kept);
        return true;

        void Keep(ReadOnlySpan<char> part)
        {
            part = part.Trim();
            if (part.Length > 0)
            {
                kept.Append(kept.Length > 0 ? "\n\n" : string.Empty).Append(part);
            }
        }
    }

    public override string ToString() => _text.ToString();

    private void Append(char c)
    {
        // As if it were not there: it can stand between a return and its line feed.
        if (c == '\0')
        {
            return;
        }

        var high = _highSurrogate;
        _highSurrogate = default;
        var returns = _returns;
        _returns = 0;
        if (char.IsHighSurrogate(c))
        {
            _highSurrogate = c;
            return;
        }

        if (char.IsLowSurrogate(c))
        {
            if (high != default && !FieldText.IsInvisible(char.ConvertToUtf32(high, c)))
            {
                Write(high, c);
            }

            return;
        }

        switch (c)
        {
            // One line break, also when a program on the way has doubled the return.
            case '\n' when returns > 0:
                _newLines -= returns - 1;
                return;
            case '\n' or '\r' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029':
                _returns = c == '\r' ? returns + 1 : 0;
                _spaces.Clear();
                _newLines++;
                return;
        }

        if (c == '\t' || char.IsWhiteSpace(c))
        {
            // No more than can still be written: a gigabyte of spaces is not worth keeping.
            if (_spaces.Length <= limit)
            {
                _spaces.Append(c);
            }
        }
        else if (!char.IsControl(c) && !FieldText.IsInvisible(c))
        {
            Write(c, default);
        }
    }

    private void Write(char first, char second)
    {
        if (_text.Length > 0)
        {
            var newLines = (int)Math.Min(_newLines, limit);
            if ((long)_text.Length + newLines + _spaces.Length >= limit)
            {
                Fill();
                return;
            }

            _text.Append('\n', newLines).Append(_spaces);
        }

        _newLines = 0;
        _spaces.Clear();
        if (_text.Length + (second == default ? 1 : 2) > limit)
        {
            Fill();
            return;
        }

        _text.Append(first);
        if (second != default)
        {
            _text.Append(second);
        }
    }

    private void Fill()
    {
        IsFull = true;
        Truncated = true;
    }
}
