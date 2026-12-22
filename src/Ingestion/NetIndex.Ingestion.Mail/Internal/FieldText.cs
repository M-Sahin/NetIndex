using System.Globalization;
using System.Text;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Cleans short values that a sender wrote: subjects, names, addresses, ids and file names.</summary>
internal static class FieldText
{
    public const string Unnamed = "unnamed";
    private const int MaxFileNameLength = 255;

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
            if (char.IsControl(c) || (char.IsSurrogate(c) && !pair) || c is '\uFEFF' or '\uFFFE' or '\uFFFF')
            {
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

    /// <summary>A message id without its angle brackets.</summary>
    public static string? MessageId(string? value) => Clean(Clean(value)?.Trim('<', '>', ' '));

    /// <summary>The last segment of a name, without characters that hide what it is; cut to 255 characters.</summary>
    public static string FileName(string? value)
    {
        var name = FullFileName(value);
        if (name.Length <= MaxFileNameLength)
        {
            return name;
        }

        return name[..(char.IsHighSurrogate(name[MaxFileNameLength - 1]) ? MaxFileNameLength - 1 : MaxFileNameLength)];
    }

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
