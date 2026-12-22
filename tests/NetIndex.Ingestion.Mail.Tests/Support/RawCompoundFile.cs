using System.Text;

namespace NetIndex.Ingestion.Mail.Tests.Support;

/// <summary>
/// Writes compound files that no library would write: directories shaped to make a reader recurse, loop or crawl.
/// </summary>
internal static class RawCompoundFile
{
    private const int EndOfChain = -2;

    /// <summary>Storages that hang under each other (<paramref name="nested"/>) or that form one long sibling chain.</summary>
    public static byte[] Chain(int count, bool nested, bool loop = false, bool directoryLoop = false)
    {
        var entries = count + 1;
        var directorySectors = (entries + 3) / 4;
        var fatSectors = 1;
        while (fatSectors * 128 < directorySectors + fatSectors)
        {
            fatSectors++;
        }

        if (fatSectors > 109)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        var file = new byte[512 * (1 + fatSectors + directorySectors)];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(file, 0);
        Put16(file, 24, 0x3E);
        Put16(file, 26, 3);
        Put16(file, 28, 0xFFFE);
        Put16(file, 30, 9);
        Put16(file, 32, 6);
        Put32(file, 44, fatSectors);
        Put32(file, 48, fatSectors);
        Put32(file, 56, 4096);
        Put32(file, 60, EndOfChain);
        Put32(file, 68, EndOfChain);
        for (var i = 0; i < 109; i++)
        {
            Put32(file, 76 + (4 * i), i < fatSectors ? i : -1);
        }

        for (var i = 0; i < fatSectors * 128; i++)
        {
            var next = i < fatSectors ? -3 : i < fatSectors + directorySectors - 1 ? i + 1 : i == fatSectors + directorySectors - 1 ? EndOfChain : -1;
            Put32(file, 512 + (4 * i), next);
        }

        if (directoryLoop)
        {
            Put32(file, 512 + (4 * (fatSectors + directorySectors - 1)), fatSectors);
        }

        var directory = 512 * (1 + fatSectors);
        for (var i = 0; i < directorySectors * 4; i++)
        {
            var at = directory + (128 * i);
            Put32(file, at + 68, -1);
            Put32(file, at + 72, -1);
            Put32(file, at + 76, -1);
            if (i >= entries)
            {
                continue;
            }

            var name = i == 0 ? "Root Entry" : $"__attach_version1.0_#{i:X8}";
            Encoding.Unicode.GetBytes(name).CopyTo(file, at);
            Put16(file, at + 64, (name.Length + 1) * 2);
            file[at + 66] = (byte)(i == 0 ? 5 : 1);
            file[at + 67] = 1;
            var following = i + 1 < entries ? i + 1 : loop ? 1 : -1;
            Put32(file, at + (i == 0 || nested ? 76 : 72), following);
            if (i == 0)
            {
                Put32(file, at + 116, EndOfChain);
            }
        }

        return file;
    }

    private static void Put16(byte[] file, int at, int value) => BitConverter.GetBytes((ushort)value).CopyTo(file, at);

    private static void Put32(byte[] file, int at, int value) => BitConverter.GetBytes(value).CopyTo(file, at);

    /// <summary>
    /// The same file with its sectors moved about: along every chain (directory, tables, streams) the sectors now
    /// alternate between the front of the file and its end.
    /// </summary>
    public static byte[] Scatter(byte[] file)
    {
        var sectors = (file.Length / 512) - 1;
        var place = new int[sectors];
        for (var i = 0; i < sectors; i++)
        {
            place[i] = i % 2 == 0 ? i / 2 : sectors - 1 - (i / 2);
        }

        var table = Table(file);
        var moved = new byte[file.Length];
        file.AsSpan(0, 512).CopyTo(moved);
        for (var i = 0; i < sectors; i++)
        {
            file.AsSpan(512 * (i + 1), 512).CopyTo(moved.AsSpan(512 * (place[i] + 1)));
        }

        int Moved(int sector) => sector >= 0 && sector < sectors ? place[sector] : sector;
        foreach (var at in (int[])[48, 60, 68, .. Enumerable.Range(0, 109).Select(i => 76 + (4 * i))])
        {
            Put32(moved, at, Moved(BitConverter.ToInt32(file, at)));
        }

        foreach (var entry in Entries(file, table))
        {
            var size = BitConverter.ToInt32(file, entry + 120);
            var at = (512 * (place[(entry / 512) - 1] + 1)) + (entry % 512);
            if (file[entry + 66] == 5 || (file[entry + 66] == 2 && size >= 4096))
            {
                Put32(moved, at + 116, Moved(BitConverter.ToInt32(file, entry + 116)));
            }
        }

        for (var i = 0; i < sectors; i++)
        {
            var (from, to) = (512 * (table.Sectors[i / 128] + 1), 512 * (place[table.Sectors[place[i] / 128]] + 1));
            Put32(moved, to + (4 * (place[i] % 128)), Moved(BitConverter.ToInt32(file, from + (4 * (i % 128)))));
        }

        return moved;
    }

    /// <summary>The same file, but every stream of one size claims another.</summary>
    public static byte[] Claim(byte[] file, int size, int claimed)
    {
        foreach (var entry in Entries(file, Table(file)).Where(entry => file[entry + 66] == 2 && BitConverter.ToInt32(file, entry + 120) == size).ToList())
        {
            Put32(file, entry + 120, claimed);
        }

        return file;
    }

    private static (int[] Sectors, Func<int, int> Next) Table(byte[] file)
    {
        var count = BitConverter.ToInt32(file, 44);
        if (count > 109)
        {
            throw new ArgumentOutOfRangeException(nameof(file));
        }

        var sectors = Enumerable.Range(0, count).Select(i => BitConverter.ToInt32(file, 76 + (4 * i))).ToArray();
        return (sectors, sector => BitConverter.ToInt32(file, (512 * (sectors[sector / 128] + 1)) + (4 * (sector % 128))));
    }

    private static IEnumerable<int> Entries(byte[] file, (int[] Sectors, Func<int, int> Next) table)
    {
        for (var sector = BitConverter.ToInt32(file, 48); sector >= 0; sector = table.Next(sector))
        {
            for (var i = 0; i < 4; i++)
            {
                yield return (512 * (sector + 1)) + (128 * i);
            }
        }
    }
}
