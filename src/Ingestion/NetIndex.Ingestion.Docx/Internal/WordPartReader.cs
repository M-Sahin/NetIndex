using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace NetIndex.Ingestion.Docx.Internal;

/// <summary>Reads the paragraphs of one part, element by element.</summary>
internal static class WordPartReader
{
    /// <summary>An SDK root element needs at least this much; a shorter part counts as having none.</summary>
    private const int MinimumPartBytes = 4;

    /// <summary>Reads the paragraphs of the document's body.</summary>
    /// <returns><see langword="false"/> when the document has no body.</returns>
    public static bool ReadBody(MainDocumentPart part, ParagraphCollector paragraphs, WordReadBudget budget) =>
        Read(part, typeof(Document), typeof(Body), paragraphs, budget);

    /// <summary>Reads the paragraphs of a header or footer.</summary>
    /// <param name="part">The part.</param>
    /// <param name="root">The root element it must have.</param>
    /// <param name="paragraphs">Takes the paragraphs.</param>
    /// <param name="budget">The limits.</param>
    public static void ReadAll(OpenXmlPart part, Type root, ParagraphCollector paragraphs, WordReadBudget budget) =>
        Read(part, root, container: null, paragraphs, budget);

    private static bool Read(
        OpenXmlPart part, Type root, Type? container, ParagraphCollector paragraphs, WordReadBudget budget)
    {
        PartChecker.PartCheck check;
        using (var stream = part.GetStream(FileMode.Open, FileAccess.Read))
        {
            if (stream.Length < MinimumPartBytes)
            {
                return false;
            }

            check = PartChecker.CheckPart(stream, budget);
        }

        // The SDK builds everything in an element that should be empty before it goes on, so that is counted as it reads.
        var markup = 0;
        var content = new CountingStream(part.GetStream(FileMode.Open, FileAccess.Read), block =>
        {
            if (markup > WordReadBudget.MaxMarkupInEmptyElement)
            {
                throw WordReadBudget.TooMuchInEmptyElement();
            }

            markup += block.Count((byte)'<') + block.Count((byte)'=');
        });
        using var reader = new OpenXmlPartReader(content, part.Features, new OpenXmlPartReaderOptions { CloseStream = true });
        if (!reader.Read())
        {
            return false;
        }

        // The reader takes the names of Strict Open XML for the usual ones, whatever the package says it is.
        if (reader.ElementType != root || (IsStrict(check.RootNamespace) && !part.OpenXmlPackage.StrictRelationshipFound))
        {
            throw new InvalidDataException("Cannot load the root element from the part. The part contains invalid data.");
        }

        var found = container is null;
        var inside = container is null;
        while (reader.Read())
        {
            budget.CancellationToken.ThrowIfCancellationRequested();
            markup = 0;
            var type = reader.ElementType;
            if (container is not null && reader.Depth == 1 && type == container)
            {
                // Only the first body counts.
                inside = reader.IsStartElement && !found;
                found = true;
            }
            else if (inside && type == typeof(Paragraph))
            {
                if (reader.IsStartElement)
                {
                    paragraphs.Start();
                }
                else if (reader.IsEndElement)
                {
                    paragraphs.End();
                }
            }
            else if (inside && type == typeof(Text) && reader.IsStartElement)
            {
                paragraphs.Add(reader.GetText());
            }
        }

        return check.Damage is null ? found : throw check.Damage;
    }

    private static bool IsStrict(string? rootNamespace) =>
        rootNamespace?.StartsWith("http://purl.oclc.org/ooxml/", StringComparison.Ordinal) == true;
}
