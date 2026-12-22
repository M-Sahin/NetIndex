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
            if (quote != '\0' && i < text.Length)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == quote)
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

        var property = declaration[..colon].Trim();
        var value = declaration[(colon + 1)..].Trim();
        if (property.Equals("display", StringComparison.OrdinalIgnoreCase))
        {
            display = display.Next(value, "none", "none");
        }
        else if (property.Equals("visibility", StringComparison.OrdinalIgnoreCase))
        {
            visibility = visibility.Next(value, "hidden", "collapse");
        }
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
