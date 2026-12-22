using System.Buffers.Binary;
using System.Text;
using OpenMcdf;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>
/// Reads the properties of one object in an Outlook file: a message, a recipient or an attachment (MS-OXMSG). A stream
/// is read only when it is asked for, and never beyond the size that the caller has use for.
/// </summary>
internal sealed class OutlookProperties
{
    public const int FileHeaderSize = 32;
    public const int EmbeddedHeaderSize = 24;
    public const int ItemHeaderSize = 8;

    private const string PropertyStream = "__properties_version1.0";
    private const int MaxPropertyStreamSize = 1024 * 1024;
    private const int MaxTextBytes = 128 * 1024;

    private readonly Storage _storage;
    private readonly Dictionary<ushort, (ushort Type, ulong Value)> _fixed = [];

    public OutlookProperties(Storage storage, int headerSize, int? inheritedCodePage = null)
    {
        _storage = storage;
        var properties = ReadStream(PropertyStream, MaxPropertyStreamSize, out _)
            ?? throw MailFailure.Malformed("The file is not an Outlook message: it has no properties.");
        for (var at = headerSize; at + 16 <= properties.Length; at += 16)
        {
            var tag = BinaryPrimitives.ReadUInt32LittleEndian(properties.AsSpan(at));
            _fixed[(ushort)(tag >> 16)] = ((ushort)tag, BinaryPrimitives.ReadUInt64LittleEndian(properties.AsSpan(at + 8)));
        }

        CodePage = Number(0x3FFD) ?? Number(0x3FDE) ?? inheritedCodePage;
    }

    /// <summary>Gets the code page of the texts that are not Unicode.</summary>
    public int? CodePage { get; }

    /// <summary>Gets whether a stream that is listed could not be read to its end.</summary>
    public bool Damaged { get; private set; }

    public int? Number(ushort id) => _fixed.TryGetValue(id, out var value) && value.Type is 0x0003 or 0x0002 ? (int)value.Value : null;

    public bool Flag(ushort id) => _fixed.TryGetValue(id, out var value) && value.Type == 0x000B && (value.Value & 0xFFFF) != 0;

    /// <summary>The raw value of a date, for passing on.</summary>
    public ulong? Time(ushort id) => _fixed.TryGetValue(id, out var value) && value.Type == 0x0040 ? value.Value : null;

    public string? Text(ushort id) => Text(id, MaxTextBytes, strict: false, out _);

    /// <param name="id">The property.</param>
    /// <param name="maxBytes">How much of it is of use.</param>
    /// <param name="strict">Whether an unknown code page is an error rather than read as Windows-1252.</param>
    /// <param name="cut">Whether the text goes on.</param>
    public string? Text(ushort id, int maxBytes, bool strict, out bool cut)
    {
        if (ReadStream(Name(id, 0x001F), maxBytes & ~1, out cut) is { } unicode)
        {
            return Encoding.Unicode.GetString(unicode).TrimEnd('\0');
        }

        if (ReadStream(Name(id, 0x001E), maxBytes, out cut) is not { } bytes)
        {
            return null;
        }

        var encoding = strict ? MailCharsets.Find(CodePage ?? 0) : KnownEncoding();
        using var reader = TextDecoding.Open(() => new MemoryStream(bytes, writable: false), encoding, html: false, CancellationToken.None);
        return reader.ReadToEnd().TrimEnd('\0');
    }

    public byte[]? Bytes(ushort id, int maxBytes, out bool cut) => ReadStream(Name(id, 0x0102), maxBytes, out cut);

    /// <summary>The size of a binary property; <see langword="null"/> when there is none.</summary>
    public long? Size(ushort id) => _storage.TryGetEntryInfo(Name(id, 0x0102), out var entry) && entry.Type == EntryType.Stream ? entry.Length : null;

    public Storage? Object(ushort id) => _storage.TryOpenStorage(Name(id, 0x000D), out var inner) ? inner : null;

    private Encoding? KnownEncoding()
    {
        try
        {
            return MailCharsets.Find(CodePage ?? 0);
        }
        catch (Core.Abstractions.NetIndexDocumentLoadException)
        {
            return null;
        }
    }

    private byte[]? ReadStream(string name, int maxBytes, out bool cut)
    {
        cut = false;
        if (!_storage.TryGetEntryInfo(name, out var entry) || entry.Type != EntryType.Stream)
        {
            return null;
        }

        try
        {
            using var stream = _storage.OpenStream(name);
            var bytes = new byte[Math.Min(stream.Length, maxBytes)];
            stream.ReadExactly(bytes);
            cut = stream.Length > bytes.Length;
            return bytes;
        }
        catch (Exception exception) when (exception is IOException or FormatException or ArgumentException or InvalidOperationException)
        {
            Damaged = true;
            return null;
        }
    }

    private static string Name(ushort id, ushort type) => $"__substg1.0_{id:X4}{type:X4}";
}
