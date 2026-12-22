using System.Globalization;
using System.Text;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Cleans short values that a sender wrote: subjects, names, addresses, ids and file names.</summary>
internal static class FieldText
{
    public const string Unnamed = "unnamed";
    private const int MaxFileNameLength = 255;
    public const int MaxFieldLength = 65_536;

    /// <summary>One line without control characters or runs of white space; <see langword="null"/> when nothing is left.</summary>
    public static string? Clean(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var text = new StringBuilder(value.Length);
        var space = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsWhiteSpace(c))
            {
                space = text.Length > 0;
                continue;
            }

            var pair = char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]);
            if (char.IsControl(c) || (char.IsSurrogate(c) && !pair) || IsInvisible(pair ? char.ConvertToUtf32(c, value[i + 1]) : c))
            {
                i += pair ? 1 : 0;
                continue;
            }

            if (space)
            {
                text.Append(' ');
                space = false;
            }

            text.Append(c);
            if (pair)
            {
                text.Append(value[++i]);
            }
        }

        return text.Length == 0 ? null : text.ToString();
    }

    /// <summary>
    /// Whether a character shows nothing and can only mislead: it reverses the text around it, or carries a message that
    /// a program reads and a person does not see (tag characters, and the variation selectors beside them, which
    /// only choose between forms of one character). Joiners and direction marks stay; some scripts need them.
    /// </summary>
    public static bool IsInvisible(int character) => character
        is 0x200B or (>= 0x202A and <= 0x202E) or (>= 0x2060 and <= 0x206F) or 0xFEFF or 0xFFFE or 0xFFFF or (>= 0xE0000 and <= 0xE0FFF);

    /// <summary>As <see cref="Clean"/>, cut to 65,536 characters. The subject goes into the content.</summary>
    public static string? Field(string? value) => Clean(value) is { } text ? Cut(text, MaxFieldLength) : null;

    /// <summary>The first message id in a field, without its angle brackets.</summary>
    public static string? MessageId(string? value)
    {
        if (Field(value) is not { } text)
        {
            return null;
        }

        var open = text.IndexOf('<');
        var close = text.IndexOf('>', open + 1);
        return Clean((close > open && open >= 0 ? text[(open + 1)..close] : text.TrimStart('<', '>', ' ').Split(' ')[0]).Trim('<', '>', ' '));
    }

    /// <summary>The last segment of a name, without characters that hide what it is; cut to 255 characters.</summary>
    public static string FileName(string? value)
    {
        return Cut(FullFileName(value), MaxFileNameLength);
    }

    private static string Cut(string text, int length)
        => text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    /// <summary>As <see cref="FileName"/>, before it is cut. Its extension is the one the sender gave.</summary>
    public static string FullFileName(string? value)
    {
        if (value is null)
        {
            return Unnamed;
        }

        var visible = string.Concat(value.Where(c => char.GetUnicodeCategory(c) is not UnicodeCategory.Format && (!char.IsControl(c) || c is '\t' or '\r' or '\n')));
        var segment = visible[(visible.LastIndexOfAny(['/', '\\']) + 1)..];
        segment = string.Concat(segment.Where(c => !char.IsControl(c)));
        return Clean(segment) is { } name && name.Trim('.', ' ').Length > 0 ? name : Unnamed;
    }
}
