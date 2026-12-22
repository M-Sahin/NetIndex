using System.Buffers.Binary;
using System.Collections;
using System.Text;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>
/// Reads compound files, the format around an Outlook message (MS-CFB). All its tables are checked before anything is
/// read: every sector and every entry is visited once, or the file is refused.
/// </summary>
/// <remarks>
/// Our own reader, because a crafted file made the library for this format crawl: it went back to the start of a table for
/// each step backwards, and a file can be laid out so that every step is one. Here the cost grows with the file's size only.
/// </remarks>
internal sealed class CompoundFile
{
    private const int HeaderSize = 512;
    private const int EntrySize = 128;
    private const int MiniSectorSize = 64;
    private const int MiniStreamLimit = 4096;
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
    private List<uint> _directory = [];

    private CompoundFile(byte[] file)
    {
        _file = file;
        if (file.Length < HeaderSize || !file.AsSpan().StartsWith(Signature))
        {
            throw Malformed("it is not a compound file");
        }

        var version = Read16(26);
        var shift = Read16(30);
        if (Read16(28) != 0xFFFE || Read16(32) != 6 || Read32(56) != MiniStreamLimit || !((version == 3 && shift == 9) || (version == 4 && shift == 12)))
        {
            throw Malformed("its header is not valid");
        }

        _sectorSize = 1 << shift;

        // The last sector counts even when the file ends inside it; what is read from it is checked byte by byte.
        _sectors = (int)Math.Max(0, (((long)file.Length + _sectorSize - 1) / _sectorSize) - 1);
        _used = new BitArray(_sectors);
    }

    public static ReadOnlySpan<byte> Signature => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    /// <summary>Gets whether the file ends before all that its tables list. A stream that needs the rest cannot be read.</summary>
    public bool IsCut { get; private set; }

    public Folder Root => new(this, 0);

    /// <param name="file">The file's bytes. They are kept, not copied.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="Core.Abstractions.NetIndexDocumentLoadException">The tables are missing, or lead nowhere.</exception>
    public static CompoundFile Open(byte[] file, CancellationToken cancellationToken)
    {
        var opened = new CompoundFile(file);
        opened.Check(cancellationToken);
        return opened;
    }

    private void Check(CancellationToken cancellationToken)
    {
        ReadAllocationTable();
        _directory = Chain(Read32(48), long.MaxValue, mayBeCut: false);
        if (_directory.Count == 0)
        {
            throw Malformed("it has no directory");
        }

        var root = Entry(0);
        if (_file[root + 66] != 5)
        {
            throw Malformed("its directory has no root");
        }

        _miniNext = ReadTable(Chain(Read32(60), long.MaxValue, mayBeCut: true));
        _miniContainerSize = SizeOf(root);
        _miniContainer = Chain(Read32(root + 116), _miniContainerSize, mayBeCut: true);
        CheckEntries(cancellationToken);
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
                IsCut |= bytes != long.MaxValue;
                break;
            }

            var needed = (int)Math.Min(left, _sectorSize);
            if (sector >= _sectors || Offset(sector) + needed > _file.Length)
            {
                if (!mayBeCut)
                {
                    throw Malformed("it ends before its directory does");
                }

                IsCut = true;
                break;
            }

            Use(sector);
            chain.Add(sector);
            left -= needed;
            sector = sector < _next.Length ? _next[sector] : EndOfChain;
        }

        return chain;
    }

    private void CheckEntries(CancellationToken cancellationToken)
    {
        var count = _directory.Count * (_sectorSize / EntrySize);
        var seen = new BitArray(count);
        seen[0] = true;
        var miniUsed = new BitArray(_miniNext.Length);
        var pending = new Stack<uint>();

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

        Visit(Read32(Entry(0) + 76));
        while (pending.TryPop(out var next))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var at = Entry((int)next);
            Visit(Read32(at + 68));
            Visit(Read32(at + 72));
            switch (_file[at + 66])
            {
                case 1:
                    Visit(Read32(at + 76));
                    break;
                case 2:
                    CheckStream(Read32(at + 116), SizeOf(at), miniUsed);
                    break;
                default:
                    throw Malformed("its directory lists something unknown");
            }
        }
    }

    private void CheckStream(uint start, long size, BitArray miniUsed)
    {
        if (size >= MiniStreamLimit)
        {
            Chain(start, size, mayBeCut: true);
            return;
        }

        var sector = start;
        for (var left = size; left > 0; left -= MiniSectorSize)
        {
            if (Locate(sector, mini: true, (int)Math.Min(left, MiniSectorSize)) < 0)
            {
                IsCut = true;
                return;
            }

            if (miniUsed[(int)sector])
            {
                throw Malformed("two of its streams share a sector");
            }

            miniUsed[(int)sector] = true;
            sector = _miniNext[sector];
        }
    }

    /// <summary>Where a sector's bytes are in the file; -1 when they are not there.</summary>
    private int Locate(uint sector, bool mini, int needed)
    {
        if (!mini)
        {
            return sector < _sectors && Offset(sector) + needed <= _file.Length ? Offset(sector) : -1;
        }

        // Small streams share one large one, the container.
        var offset = (long)sector * MiniSectorSize;
        var container = offset / _sectorSize;
        if (sector >= _miniNext.Length || container >= _miniContainer.Count || offset + needed > _miniContainerSize)
        {
            return -1;
        }

        var at = Offset(_miniContainer[(int)container]) + (int)(offset % _sectorSize);
        return at + needed <= _file.Length ? at : -1;
    }

    /// <summary>Copies the start of a stream, or only counts it. Returns how much of it is in the file.</summary>
    private long Copy(int entry, long wanted, byte[]? target)
    {
        var mini = SizeOf(entry) < MiniStreamLimit;
        var unit = mini ? MiniSectorSize : _sectorSize;
        var table = mini ? _miniNext : _next;
        var sector = Read32(entry + 116);
        long done = 0;
        while (done < wanted)
        {
            var needed = (int)Math.Min(unit, wanted - done);
            var at = Locate(sector, mini, needed);
            if (at < 0)
            {
                break;
            }

            if (target is not null)
            {
                _file.AsSpan(at, needed).CopyTo(target.AsSpan((int)done));
            }

            done += needed;
            sector = sector < table.Length ? table[sector] : EndOfChain;
        }

        return done;
    }

    private Dictionary<string, int> EntriesOf(int folder)
    {
        var entries = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<uint>();
        pending.Push(Read32(Entry(folder) + 76));
        while (pending.TryPop(out var entry))
        {
            if (entry != NoEntry)
            {
                var at = Entry((int)entry);
                if (!entries.TryAdd(Encoding.Unicode.GetString(_file, at, Math.Clamp(Read16(at + 64) - 2, 0, 62) & ~1), (int)entry))
                {
                    throw Malformed("its directory lists one name twice");
                }

                pending.Push(Read32(at + 68));
                pending.Push(Read32(at + 72));
            }
        }

        return entries;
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

    private int Entry(int index)
        => Offset(_directory[index / (_sectorSize / EntrySize)]) + (index % (_sectorSize / EntrySize) * EntrySize);

    // The upper half of the size means nothing in a file with 512-byte sectors, and old writers leave rubbish there.
    private long SizeOf(int entry)
        => _sectorSize == 512 ? Read32(entry + 120) : (long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(_file.AsSpan(entry + 120)), long.MaxValue - 1);

    private ushort Read16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(_file.AsSpan(at));

    private uint Read32(int at)
        => at + 4 <= _file.Length ? BinaryPrimitives.ReadUInt32LittleEndian(_file.AsSpan(at)) : throw Malformed("it ends inside one of its tables");

    private static Core.Abstractions.NetIndexDocumentLoadException Malformed(string why)
        => MailFailure.Malformed($"The file is not a readable Outlook message: {why}.");

    /// <summary>One folder ("storage") of the file.</summary>
    internal sealed class Folder(CompoundFile file, int index)
    {
        private readonly Dictionary<string, int> _entries = file.EntriesOf(index);

        public IEnumerable<string> FolderNames => _entries.Where(e => !IsStream(e.Value)).Select(e => e.Key);

        public Folder? Open(string name) => _entries.TryGetValue(name, out var entry) && !IsStream(entry) ? new Folder(file, entry) : null;

        public Content? Find(string name) => _entries.TryGetValue(name, out var entry) && IsStream(entry) ? new Content(file, file.Entry(entry)) : null;

        private bool IsStream(int entry) => file._file[file.Entry(entry) + 66] == 2;
    }

    /// <summary>One stream of the file. It can be read from several threads at once.</summary>
    internal sealed class Content(CompoundFile file, int at)
    {
        /// <summary>Gets the length that the directory states.</summary>
        public long Length { get; } = file.SizeOf(at);

        /// <summary>Gets whether all of it is in the file.</summary>
        public bool IsWhole => file.Copy(at, Length, null) == Length;

        /// <summary>Returns the first bytes; <see langword="null"/> when they are not in the file. Claimed bytes cost no memory.</summary>
        public byte[]? Read(int maxBytes)
        {
            var wanted = Math.Min(Length, maxBytes);
            if (file.Copy(at, wanted, null) < wanted)
            {
                return null;
            }

            var bytes = new byte[wanted];
            file.Copy(at, wanted, bytes);
            return bytes;
        }
    }
}
