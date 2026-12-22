using System.Buffers.Binary;
using System.Text;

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

    // 1 January 4501, Outlook's word for "none"; zero means the same. The last days before the year 10000 have no counterpart in every time zone.
    private const ulong NoDate = 0x0CB34557A3DD4000;
    private static readonly ulong LastDate = (ulong)DateTime.SpecifyKind(DateTime.MaxValue.AddDays(-2), DateTimeKind.Utc).ToFileTimeUtc();

    private readonly CompoundFile.Folder _folder;
    private readonly CancellationToken _cancellationToken;
    private readonly Dictionary<ushort, (ushort Type, ulong Value)> _fixed = [];

    public OutlookProperties(CompoundFile.Folder folder, int headerSize, int? inheritedCodePage, CancellationToken cancellationToken)
    {
        _folder = folder;
        _cancellationToken = cancellationToken;
        var properties = ReadStream(PropertyStream, MaxPropertyStreamSize, out _)
            ?? throw MailFailure.Malformed("The file is not an Outlook message: it has no properties.");
        for (var at = headerSize; at + 16 <= properties.Length; at += 16)
        {
            var tag = BinaryPrimitives.ReadUInt32LittleEndian(properties.AsSpan(at));
            _fixed[(ushort)(tag >> 16)] = ((ushort)tag, BinaryPrimitives.ReadUInt64LittleEndian(properties.AsSpan(at + 8)));
        }

        // 0x3FFD is about these texts. 0x3FDE is about the mail as it was sent: a hint, and "UTF-8" there is often not true
        // of them, so that is left to be found out.
        var sent = Number(0x3FDE) is { } codePage and not 65001 ? Usable(codePage) : null;
        CodePage = Usable(Number(0x3FFD)) ?? sent ?? (Number(0x3FDE) == 65001 ? null : inheritedCodePage);
    }

    /// <summary>Gets the code page of the texts that are not Unicode.</summary>
    public int? CodePage { get; }

    /// <summary>Whether a code page has no characters of one byte. Texts that are not Unicode cannot be in it, whatever the file says.</summary>
    public static bool IsWide(int codePage) => codePage is 1200 or 1201 or 12000 or 12001;

    private static int? Usable(int? codePage) => codePage is { } value and not 0 && !IsWide(value) ? value : null;

    /// <summary>Gets whether a stream that is listed could not be read to its end.</summary>
    public bool Damaged { get; private set; }

    public int? Number(ushort id) => _fixed.TryGetValue(id, out var value) && value.Type is 0x0003 or 0x0002 ? (int)value.Value : null;

    public bool Flag(ushort id) => _fixed.TryGetValue(id, out var value) && value.Type == 0x000B && (value.Value & 0xFFFF) != 0;

    /// <summary>A date, in UTC; <see langword="null"/> also when it means nothing.</summary>
    public DateTimeOffset? Time(ushort id)
        => _fixed.TryGetValue(id, out var value) && value.Type == 0x0040 && value.Value is > 0 and not NoDate && value.Value < LastDate
            ? new DateTimeOffset(DateTime.FromFileTimeUtc((long)value.Value))
            : null;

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
        using var reader = TextDecoding.Open(() => new MemoryStream(bytes, writable: false), encoding, html: false, _cancellationToken);
        return reader.ReadToEnd().TrimEnd('\0');
    }

    public byte[]? Bytes(ushort id, int maxBytes, out bool cut) => ReadStream(Name(id, 0x0102), maxBytes, out cut);

    /// <summary>A binary property that has not been read yet; <see langword="null"/> when there is none.</summary>
    public CompoundFile.Content? Content(ushort id) => _folder.Find(Name(id, 0x0102));

    public CompoundFile.Folder? Object(ushort id) => _folder.Open(Name(id, 0x000D));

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
        _cancellationToken.ThrowIfCancellationRequested();
        cut = false;
        if (_folder.Find(name) is not { } content)
        {
            return null;
        }

        var bytes = content.Read(maxBytes);
        Damaged |= bytes is null;
        cut = content.Length > maxBytes;
        return bytes;
    }

    private static string Name(ushort id, ushort type) => $"__substg1.0_{id:X4}{type:X4}";
}
