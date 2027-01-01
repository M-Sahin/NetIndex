using System.Xml;

namespace NetIndex.Ingestion.Docx.Internal;

/// <summary>
/// Reads an XML part once, without keeping any of it, and refuses it when it passes a limit. Only then is the part given to
/// the Open XML SDK, which holds whole elements in memory.
/// </summary>
internal static class PartChecker
{
    private const string CompatibilityNamespace = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    /// <summary>What the SDK's copy of one attribute costs, next to reading one character.</summary>
    private const int CopiedAttributeCost = 10;

    /// <summary>What an element costs on top of its characters, which can be as few as four.</summary>
    private const int ElementCost = 3;

    /// <summary>Checks a part whose content is read.</summary>
    public static PartCheck CheckPart(Stream part, WordReadBudget budget)
    {
        long used = 0;
        return Check(
            part,
            budget,
            (block, hidden) => budget.TakePart(block.Length - hidden, ref used),
            cost => budget.TakePart(cost, ref used));
    }

    /// <summary>Checks a list that describes the package.</summary>
    public static void CheckList(Stream list, WordReadBudget budget) =>
        Check(list, budget, (block, _) => budget.TakeList(block.Length), _ => { });

    private static PartCheck Check(Stream part, WordReadBudget budget, TakeBlock take, Action<long> charge)
    {
        long sinceNode = 0;
        var firstBytes = new List<byte>(2);

        // In UTF-8 the bytes after the first of a character don't count. If it turns out to be another encoding, they do.
        bool? isUtf8 = null;
        long notCounted = 0;
        using var counted = new CountingStream(part, block =>
        {
            // The newest block may start with the end of this piece, so it counts only once another one follows.
            if (sinceNode > budget.MaxSinglePieceCharacters)
            {
                throw budget.TooLongText();
            }

            sinceNode += block.Length;
            if (firstBytes.Count < 2)
            {
                firstBytes.AddRange(block[..Math.Min(block.Length, 2 - firstBytes.Count)]);
            }

            var hidden = isUtf8 == false ? 0 : CountFollowingBytes(block);
            notCounted += hidden;
            take(block, hidden);
        });
        var names = new BoundedNameTable();
        string? rootNamespace = null;
        try
        {
            using var reader = XmlReader.Create(
                counted, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, NameTable = names });
            var open = new List<OpenElement>();
            var buffer = new char[4096];
            var ended = false;
            while (reader.Read())
            {
                if (ended)
                {
                    // The SDK, too, looks one step past the end of the root element and no further.
                    break;
                }

                if (isUtf8 is null)
                {
                    isUtf8 = IsUtf8(reader, firstBytes);
                    charge(isUtf8.Value ? 0 : notCounted);
                }

                names.NextNode();
                sinceNode = 0;
                ended = reader is { Depth: 0, NodeType: XmlNodeType.EndElement }
                    or { Depth: 0, NodeType: XmlNodeType.Element, IsEmptyElement: true };
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        rootNamespace ??= reader.NamespaceURI;
                        CheckElement(reader, budget, open, charge);
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                        long length = 0;
                        int read;
                        while ((read = reader.ReadValueChunk(buffer, 0, buffer.Length)) > 0)
                        {
                            sinceNode = 0;
                            length += read;
                            if (length > budget.MaxSinglePieceCharacters)
                            {
                                throw budget.TooLongText();
                            }
                        }

                        break;
                }
            }
        }
        catch (XmlException damage)
        {
            return new PartCheck(damage, rootNamespace);
        }

        return new PartCheck(null, rootNamespace);
    }

    private static void CheckElement(XmlReader reader, WordReadBudget budget, List<OpenElement> open, Action<long> charge)
    {
        var depth = reader.Depth;
        if (depth >= budget.MaxNestingDepth)
        {
            throw budget.TooDeep();
        }

        if (reader.AttributeCount > WordReadBudget.MaxAttributesPerElement)
        {
            throw WordReadBudget.TooManyAttributes();
        }

        charge(ElementCost);
        open.RemoveRange(depth, open.Count - depth);
        if (depth >= 3 && open[depth - 1].IsChoice)
        {
            // For each element directly in a compatibility choice the SDK copies the choice and the element around it.
            charge(CopiedAttributeCost * (open[depth - 1].Attributes + open[depth - 3].Attributes + 1L));
        }

        var isChoice = reader.LocalName is "Choice" or "Fallback" && reader.NamespaceURI == CompatibilityNamespace;
        open.Add(new OpenElement(reader.AttributeCount, isChoice));
    }

    /// <summary>Tells from the first node and the first bytes whether the XML is in UTF-8, as the XML reader does.</summary>
    private static bool IsUtf8(XmlReader reader, List<byte> firstBytes) =>
        firstBytes is [not (0 or 0xFE or 0xFF), not 0]
        && (reader.NodeType != XmlNodeType.XmlDeclaration
            || (reader.GetAttribute("encoding") ?? "utf-8").Equals("utf-8", StringComparison.OrdinalIgnoreCase));

    private static int CountFollowingBytes(ReadOnlySpan<byte> block)
    {
        var count = 0;
        foreach (var value in block)
        {
            count += (value & 0xC0) == 0x80 ? 1 : 0;
        }

        return count;
    }

    /// <summary>What was seen of a part on the way.</summary>
    /// <param name="Damage">What is wrong with its XML, if anything. It is for whoever reads the part to report.</param>
    /// <param name="RootNamespace">The namespace of its root element, if it has one.</param>
    internal readonly record struct PartCheck(XmlException? Damage, string? RootNamespace);

    private delegate void TakeBlock(ReadOnlySpan<byte> block, int hidden);

    private readonly record struct OpenElement(int Attributes, bool IsChoice);
}
