using System.Text;
using UglyToad.PdfPig.Util;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Puts the characters of pages together to text, in the order in which the pages draw them.</summary>
/// <remarks>
/// This gives the same text as PdfPig's <c>ContentOrderTextExtractor</c>, but it is written as the characters come in, so a
/// page never has to hold all its characters.
/// </remarks>
internal sealed class PageText(PdfReadBudget budget)
{
    private readonly StringBuilder _text = new();
    private Character? _last;
    private Character? _previous;
    private Character? _previousNonWhitespace;
    private bool _isAfterBreak;
    private long _marks;

    public override string ToString() => _text.ToString();

    /// <summary>Adds a character that a page draws.</summary>
    /// <param name="character">The character.</param>
    /// <param name="isFirstInText">Whether it is the first character of its piece of text.</param>
    public void Add(in Character character, bool isFirstInText)
    {
        var added = character;
        if (Diacritics.IsInCombiningDiacriticRange(character.Value)
            && !isFirstInText
            && _last is { } last
            && last.TextSequence == character.TextSequence
            && Diacritics.TryCombineDiacriticWithPreviousLetter(character.Value, last.Value, out var combined))
        {
            // Counting the length each time also ends a page that puts marks on one letter for ever.
            _marks += combined.Length;
            budget.CheckText(_marks);
            added = last with { Value = combined };
        }
        else
        {
            Write();
        }

        _last = added;
    }

    /// <summary>Ends a page.</summary>
    public void EndPage()
    {
        Write();
        _last = _previous = _previousNonWhitespace = null;
        _isAfterBreak = false;
        AppendLine();
    }

    private static bool IsNewLine(in Character previous, in Character next)
    {
        var size = Math.Min((int)Math.Round(previous.PointSize), (int)Math.Round(next.PointSize));
        return Math.Abs(previous.StartY - next.StartY) > size * 0.9;
    }

    private void Write()
    {
        if (_last is not { } letter)
        {
            return;
        }

        WriteLetter(letter);
        if (!string.IsNullOrWhiteSpace(letter.Value))
        {
            _previousNonWhitespace = letter;
        }
    }

    private void WriteLetter(in Character letter)
    {
        if (string.IsNullOrEmpty(letter.Value))
        {
            return;
        }

        if (letter.Value == " " && !_isAfterBreak)
        {
            if (_previous is not { } before || !IsNewLine(before, letter))
            {
                Append(" ");
                _previous = letter;
                _isAfterBreak = true;
            }

            return;
        }

        _isAfterBreak = false;
        if (_previous is { } previous && letter.Value != " ")
        {
            if (_previousNonWhitespace is { } lastWord && IsNewLine(lastWord, letter))
            {
                if (previous.Value == " ")
                {
                    _text.Length--;
                }

                AppendLine();
                _isAfterBreak = true;
            }
            else if (previous.Value != " " && IsGap(previous, letter))
            {
                Append(" ");
                _isAfterBreak = true;
            }
        }

        Append(letter.Value);
        _previous = letter;
    }

    private static bool IsGap(in Character previous, in Character next) =>
        next.StartX - previous.EndX > (previous.PointSize * 0.27) - (previous.PointSize * 0.05);

    private void Append(string value)
    {
        budget.CheckText(_text.Length + (long)value.Length);
        _text.Append(value);
    }

    private void AppendLine()
    {
        budget.CheckText(_text.Length + (long)Environment.NewLine.Length);
        _text.AppendLine();
    }

    /// <summary>What is needed of a character to decide whether a space or a new line comes before the next.</summary>
    internal readonly record struct Character(
        string Value, double PointSize, double StartX, double StartY, double EndX, int TextSequence);
}
