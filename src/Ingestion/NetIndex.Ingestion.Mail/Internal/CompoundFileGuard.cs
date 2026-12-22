using System.Buffers.Binary;
using System.Collections;
using System.Text;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>
/// Checks the tables of a compound file before a library walks them. A crafted table can send a reader round in circles
/// or down a list with a million steps; here every sector and every entry is visited once, or the file is refused.
/// The names in each folder are then put into a balanced tree. Some writers leave them as one long list, in which every
/// lookup would walk past all the others.
/// </summary>
internal sealed class CompoundFileGuard
{
    private const int HeaderSize = 512;
    private const int EntrySize = 128;
    private const int MiniSectorSize = 64;
    private const uint LastRegularSector = 0xFFFFFFFA;
    private const uint EndOfChain = 0xFFFFFFFE;
    private const uint NoEntry = 0xFFFFFFFF;

    private readonly byte[] _file;
    private readonly int _sectorSize;
    private readonly int _sectors;
    private readonly BitArray _used;
    private uint[] _next = [];
    private uint[] _miniNext = [];
    private List<uint> _miniContainer = [];
    private long _miniContainerSize;
    private bool _cut;

    private CompoundFileGuard(byte[] file)
    {
        _file = file;
        if (file.Length < HeaderSize || !file.AsSpan().StartsWith(Signature))
        {
            throw Malformed("it is not a compound file");
        }

        var version = Read16(26);
        var shift = Read16(30);
        if (Read16(28) != 0xFFFE || Read16(32) != 6 || !((version == 3 && shift == 9) || (version == 4 && shift == 12)))
        {
            throw Malformed("its header is not valid");
        }

        _sectorSize = 1 << shift;

        // The last sector counts even when the file ends inside it; what is read from it is checked byte by byte.
        _sectors = (int)Math.Max(0, (((long)file.Length + _sectorSize - 1) / _sectorSize) - 1);
        _used = new BitArray(_sectors);
    }

    public static ReadOnlySpan<byte> Signature => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    /// <summary>
    /// Returns the file as a stream that is safe to open.
    /// </summary>
    /// <param name="file">The file's bytes. The order of names in its directory is changed.</param>
    /// <param name="cut">Whether the file ends before all that its tables list. Reading such a stream fails.</param>
    /// <exception cref="Core.Abstractions.NetIndexDocumentLoadException">The tables are missing, or lead nowhere.</exception>
    public static MemoryStream Open(byte[] file, out bool cut)
    {
        var guard = new CompoundFileGuard(file);
        guard.Check();
        cut = guard._cut;

        var rest = file.Length % guard._sectorSize;
        if (rest == 0)
        {
            return new MemoryStream(file, writable: false);
        }

        if (cut)
        {
            // Without the last, partial sector: a stream that needs it has to fail, not to end in zeros.
            return new MemoryStream(file, 0, file.Length - rest, writable: false);
        }

        // Some writers leave out the unused end of the last sector.
        Array.Resize(ref file, file.Length - rest + guard._sectorSize);
        return new MemoryStream(file, writable: false);
    }

    private void Check()
    {
        ReadAllocationTable();
        var directory = Chain(Read32(48), long.MaxValue, mayBeCut: false);
        if (directory.Count == 0)
        {
            throw Malformed("it has no directory");
        }

        var root = Entry(directory, 0);
        if (_file[root + 66] != 5)
        {
            throw Malformed("its directory has no root");
        }

        _miniNext = ReadTable(Chain(Read32(60), long.MaxValue, mayBeCut: true));
        _miniContainerSize = SizeOf(root);
        _miniContainer = Chain(Read32(root + 116), _miniContainerSize, mayBeCut: true);
        CheckEntries(directory);
    }

    private void ReadAllocationTable()
    {
        var count = Read32(44);
        if (count == 0 || count > _sectors)
        {
            throw Malformed("its sector table is missing");
        }

        var table = new List<uint>((int)count);
        for (var i = 0; i < 109 && table.Count < count; i++)
        {
            table.Add(Read32(76 + (4 * i)));
        }

        var perSector = (_sectorSize / 4) - 1;
        for (var sector = Read32(68); table.Count < count; sector = Read32(Offset(sector) + (4 * perSector)))
        {
            Use(sector);
            for (var i = 0; i < perSector && table.Count < count; i++)
            {
                table.Add(Read32(Offset(sector) + (4 * i)));
            }
        }

        foreach (var sector in table)
        {
            Use(sector);
        }

        _next = ReadTable(table);
    }

    private uint[] ReadTable(List<uint> sectors)
    {
        var perSector = _sectorSize / 4;
        var table = new uint[sectors.Count * perSector];
        for (var i = 0; i < sectors.Count; i++)
        {
            var from = Offset(sectors[i]);
            for (var j = 0; j < perSector; j++)
            {
                table[(i * perSector) + j] = Read32(from + (4 * j));
            }
        }

        return table;
    }

    /// <summary>Follows a chain of sectors for a number of bytes. No sector may be used twice in the whole file.</summary>
    private List<uint> Chain(uint sector, long bytes, bool mayBeCut)
    {
        var chain = new List<uint>();
        var left = bytes;
        while (left > 0)
        {
            if (sector == EndOfChain || sector > LastRegularSector)
            {
                // The stream is longer than its chain: the rest is not in the file.
                _cut |= bytes != long.MaxValue;
                break;
            }

            var needed = (int)Math.Min(left, _sectorSize);
            if (sector >= _sectors || Offset(sector) + needed > _file.Length)
            {
                if (!mayBeCut)
                {
                    throw Malformed("it ends before its directory does");
                }

                _cut = true;
                break;
            }

            Use(sector);
            chain.Add(sector);
            left -= needed;
            sector = sector < _next.Length ? _next[sector] : EndOfChain;
        }

        return chain;
    }

    private void CheckEntries(List<uint> directory)
    {
        var count = directory.Count * (_sectorSize / EntrySize);
        var seen = new BitArray(count);
        seen[0] = true;
        var miniUsed = new BitArray(_miniNext.Length);
        var pending = new Stack<uint>();
        var folders = new Queue<int>([0]);
        var children = new List<(string Name, uint Entry)>();

        void Visit(uint entry)
        {
            if (entry == NoEntry)
            {
                return;
            }

            if (entry >= count || seen[(int)entry])
            {
                throw Malformed("its directory is not a tree");
            }

            seen[(int)entry] = true;
            pending.Push(entry);
        }

        while (folders.TryDequeue(out var folder))
        {
            children.Clear();
            var first = Entry(directory, folder) + 76;
            Visit(Read32(first));
            while (pending.TryPop(out var entry))
            {
                var at = Entry(directory, (int)entry);
                Visit(Read32(at + 68));
                Visit(Read32(at + 72));
                children.Add((NameOf(at), entry));
                switch (_file[at + 66])
                {
                    case 1:
                        folders.Enqueue((int)entry);
                        break;
                    case 2:
                        CheckStream(Read32(at + 116), SizeOf(at), miniUsed);
                        break;
                    default:
                        throw Malformed("its directory lists something unknown");
                }
            }

            children.Sort(static (a, b) => a.Name.Length != b.Name.Length ? a.Name.Length.CompareTo(b.Name.Length) : string.CompareOrdinal(a.Name, b.Name));
            Write32(first, Balance(directory, children, 0, children.Count));
        }
    }

    /// <summary>Links the names between two positions into a tree as low as it can be, and returns its top.</summary>
    private uint Balance(List<uint> directory, List<(string Name, uint Entry)> names, int from, int to)
    {
        if (from >= to)
        {
            return NoEntry;
        }

        var middle = from + ((to - from) / 2);
        var at = Entry(directory, (int)names[middle].Entry);
        Write32(at + 68, Balance(directory, names, from, middle));
        Write32(at + 72, Balance(directory, names, middle + 1, to));
        return names[middle].Entry;
    }

    // The format sorts names by length, then in upper case.
    private string NameOf(int entry)
        => Encoding.Unicode.GetString(_file, entry, Math.Clamp(Read16(entry + 64) - 2, 0, 62) & ~1).ToUpperInvariant();

    private void CheckStream(uint start, long size, BitArray miniUsed)
    {
        if (size == 0)
        {
            return;
        }

        if (size >= Read32(56))
        {
            Chain(start, size, mayBeCut: true);
            return;
        }

        var left = size;
        for (var sector = start; left > 0; sector = _miniNext[sector])
        {
            var offset = (long)sector * MiniSectorSize;
            var container = (int)Math.Min(offset / _sectorSize, int.MaxValue);
            if (sector >= _miniNext.Length || container >= _miniContainer.Count
                || offset + Math.Min(left, MiniSectorSize) > _miniContainerSize)
            {
                _cut = true;
                return;
            }

            if (miniUsed[(int)sector])
            {
                throw Malformed("two of its streams share a sector");
            }

            miniUsed[(int)sector] = true;
            left -= MiniSectorSize;
        }
    }

    private void Use(uint sector)
    {
        if (sector >= _sectors || Offset(sector) + _sectorSize > _file.Length + (sector == _sectors - 1 ? _sectorSize : 0))
        {
            throw Malformed("it ends before its sector table does");
        }

        if (_used[(int)sector])
        {
            throw Malformed("two of its streams share a sector");
        }

        _used[(int)sector] = true;
    }

    private int Offset(uint sector) => checked((int)((sector + 1L) * _sectorSize));

    private int Entry(List<uint> directory, int index)
        => Offset(directory[index / (_sectorSize / EntrySize)]) + (index % (_sectorSize / EntrySize) * EntrySize);

    // The upper half of the size means nothing in a file with 512-byte sectors, and old writers leave rubbish there.
    private long SizeOf(int entry)
        => _sectorSize == 512 ? Read32(entry + 120) : (long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(_file.AsSpan(entry + 120)), long.MaxValue - 1);

    private ushort Read16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(_file.AsSpan(at));

    private uint Read32(int at)
        => at + 4 <= _file.Length ? BinaryPrimitives.ReadUInt32LittleEndian(_file.AsSpan(at)) : throw Malformed("it ends inside one of its tables");

    private void Write32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(_file.AsSpan(at), value);

    private static Core.Abstractions.NetIndexDocumentLoadException Malformed(string why)
        => MailFailure.Malformed($"The file is not a readable Outlook message: {why}.");
}
