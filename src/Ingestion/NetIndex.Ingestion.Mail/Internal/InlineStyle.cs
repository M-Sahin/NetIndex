namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Reads the two declarations of a <c>style</c> attribute that plainly hide an element.</summary>
internal static class InlineStyle
{
    public static bool Hides(string css)
    {
        Declaration display = default;
        Declaration visibility = default;
        var start = 0;
        var parentheses = 0;
        var quote = '\0';
        var text = WithoutComments(css);
        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : ';';
            if (c == '\\' && i < text.Length)
            {
                // The next character is not what it seems.
                i++;
            }
            else if (quote != '\0' && i < text.Length)
            {
                if (c == quote)
                {
                    quote = '\0';
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '(')
            {
                parentheses++;
            }
            else if (c == ')')
            {
                parentheses = Math.Max(0, parentheses - 1);
            }
            else if (c == ';' && (parentheses == 0 || i == text.Length))
            {
                Read(text.AsSpan(start, i - start), ref display, ref visibility);
                start = i + 1;
            }
        }

        return display.Hides || visibility.Hides;
    }

    private static void Read(ReadOnlySpan<char> declaration, ref Declaration display, ref Declaration visibility)
    {
        var colon = declaration.IndexOf(':');
        if (colon < 0)
        {
            return;
        }

        var property = Unescape(declaration[..colon]).Trim();
        var value = Unescape(declaration[(colon + 1)..]).Trim();
        if (property.Equals("display", StringComparison.OrdinalIgnoreCase))
        {
            display = display.Next(value, "none", "none");
        }
        else if (property.Equals("visibility", StringComparison.OrdinalIgnoreCase))
        {
            visibility = visibility.Next(value, "hidden", "collapse");
        }
    }

    /// <summary>Resolves CSS escapes: a backslash and up to six hexadecimal digits, or a backslash and any character.</summary>
    private static ReadOnlySpan<char> Unescape(ReadOnlySpan<char> text)
    {
        if (!text.Contains('\\'))
        {
            return text;
        }

        var plain = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\')
            {
                plain.Append(text[i]);
                continue;
            }

            var digits = 0;
            while (digits < 6 && i + 1 + digits < text.Length && char.IsAsciiHexDigit(text[i + 1 + digits]))
            {
                digits++;
            }

            if (digits > 0)
            {
                var code = int.Parse(text.Slice(i + 1, digits), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                plain.Append(Escaped(code < 0xD800 ? (char)code : '?'));
                i += digits + (i + 1 + digits < text.Length && char.IsWhiteSpace(text[i + 1 + digits]) ? 1 : 0);
            }
            else if (i + 1 < text.Length)
            {
                plain.Append(Escaped(text[++i]));
            }
        }

        return plain.ToString();

        // An escaped space or mark is part of the word, which makes it another word: "none\9" is not "none".
        static char Escaped(char c) => char.IsWhiteSpace(c) || char.IsControl(c) || c == '!' ? '?' : c;
    }

    private static string WithoutComments(string css)
    {
        var at = css.IndexOf("/*", StringComparison.Ordinal);
        if (at < 0)
        {
            return css;
        }

        var text = new System.Text.StringBuilder(css.Length);
        var from = 0;
        while (at >= 0)
        {
            text.Append(css, from, at - from);
            var end = css.IndexOf("*/", at + 2, StringComparison.Ordinal);
            if (end < 0)
            {
                return text.ToString();
            }

            from = end + 2;
            at = css.IndexOf("/*", from, StringComparison.Ordinal);
        }

        return text.Append(css, from, css.Length - from).ToString();
    }

    /// <summary>The declaration that counts so far: the last one, unless an earlier one is marked important.</summary>
    private readonly record struct Declaration(bool Hides, bool Important)
    {
        public Declaration Next(ReadOnlySpan<char> value, string hiding, string alsoHiding)
        {
            var mark = value.LastIndexOf('!');
            var important = mark >= 0 && value[(mark + 1)..].Trim().Equals("important", StringComparison.OrdinalIgnoreCase);
            if (Important && !important)
            {
                return this;
            }

            var word = important ? value[..mark].Trim() : value;
            return new Declaration(
                word.Equals(hiding, StringComparison.OrdinalIgnoreCase) || word.Equals(alsoHiding, StringComparison.OrdinalIgnoreCase),
                important);
        }
    }
}
