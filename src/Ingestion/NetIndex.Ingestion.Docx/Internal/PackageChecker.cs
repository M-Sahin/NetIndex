using System.IO.Compression;

namespace NetIndex.Ingestion.Docx.Internal;

/// <summary>
/// Checks the lists of a Word package before it is opened: the Open XML SDK reads the content types and every relationship
/// list into memory at once.
/// </summary>
internal static class PackageChecker
{
    private const int MinimumListBytes = 1_000;

    /// <summary>What an entry of the archive takes once it is opened as a part of the package.</summary>
    private const int FileEntryBytes = 1_000;

    public static void Check(MemoryStream package, WordReadBudget budget)
    {
        // Counted on the raw bytes, because opening the archive already makes an object of every entry.
        var bytes = package.GetBuffer().AsSpan(0, (int)package.Length);
        int next;
        while ((next = bytes.IndexOf("PK\x01\x02"u8)) >= 0)
        {
            budget.TakeList(FileEntryBytes);
            bytes = bytes[(next + 4)..];
        }

        try
        {
            package.Position = 0;
            using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in archive.Entries)
            {
                // A part may be split into pieces, which carry its name with something behind it.
                if (!entry.FullName.Contains(".rels", StringComparison.OrdinalIgnoreCase)
                    && !entry.FullName.Contains("[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                budget.TakeList(MinimumListBytes);
                using var list = entry.Open();
                PartChecker.CheckList(list, budget);
            }
        }
        catch (InvalidDataException)
        {
            // Not a readable package. Opening it fails the way it always did.
        }
        finally
        {
            package.Position = 0;
        }
    }
}
