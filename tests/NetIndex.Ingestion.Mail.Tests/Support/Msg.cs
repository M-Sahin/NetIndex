using System.Text;
using OpenMcdf;

namespace NetIndex.Ingestion.Mail.Tests.Support;

/// <summary>Writes Outlook <c>.msg</c> files, property by property, following MS-OXMSG.</summary>
internal sealed class Msg
{
    private readonly List<(string Name, byte[] Data)> _streams = [];
    private readonly List<(uint Tag, ulong Value)> _properties = [];
    private readonly List<(string Name, Msg Part)> _parts = [];
    private int _recipients;
    private int _attachments;

    public static Msg Mail(string? messageClass = "IPM.Note", string? subject = "Quarterly plan")
    {
        var msg = new Msg();
        if (messageClass is not null)
        {
            msg.Text(0x001A, messageClass);
        }

        return subject is null ? msg : msg.Text(0x0037, subject);
    }

    /// <summary>The counterpart of <see cref="Eml.Headers"/>.</summary>
    public static Msg Standard(string messageClass = "IPM.Note") => Mail(messageClass)
        .Text(0x0042, "Ada Example").Text(0x5D02, "ada@example.test")
        .Text(0x0C1A, "Ada Example").Text(0x5D01, "ada@example.test")
        .Recipient(1, "Bob Example", "bob@example.test").Recipient(1, null, "carol@example.test")
        .Recipient(2, "Dan Example", "dan@example.test").Recipient(3, "Secret Person", "secret@example.test")
        .Time(0x0039, new DateTimeOffset(2026, 12, 1, 9, 15, 0, TimeSpan.Zero))
        .Text(0x1035, "<one@example.test>").Text(0x1042, "<zero@example.test>");

    public Msg Text(ushort id, string value) => Stream(id, 0x001F, Encoding.Unicode.GetBytes(value));

    public Msg Bytes(ushort id, byte[] value) => Stream(id, 0x0102, value);

    public Msg Stream(ushort id, ushort type, byte[] value)
    {
        _streams.Add(($"__substg1.0_{id:X4}{type:X4}", value));
        _properties.Add((((uint)id << 16) | type, (ulong)value.Length));
        return this;
    }

    public Msg Number(ushort id, int value)
    {
        _properties.Add((((uint)id << 16) | 0x0003, (uint)value));
        return this;
    }

    public Msg Flag(ushort id)
    {
        _properties.Add((((uint)id << 16) | 0x000B, 1));
        return this;
    }

    public Msg Time(ushort id, DateTimeOffset value)
    {
        _properties.Add((((uint)id << 16) | 0x0040, (ulong)value.ToFileTime()));
        return this;
    }

    public Msg Date(ushort id, long fileTime)
    {
        _properties.Add((((uint)id << 16) | 0x0040, (ulong)fileTime));
        return this;
    }

    public Msg Body(string text) => Text(0x1000, text);

    public Msg Html(string html, int codePage = 65001) => Number(0x3FDE, codePage).Bytes(0x1013, Encoding.UTF8.GetBytes(html));

    /// <summary>An RTF body in the stored, uncompressed form of MS-OXRTFCP.</summary>
    public Msg Rtf(string rtf)
    {
        var raw = Encoding.Latin1.GetBytes(rtf);
        return Bytes(0x1009, [.. BitConverter.GetBytes(raw.Length + 12), .. BitConverter.GetBytes(raw.Length), .. "MELA"u8, 0, 0, 0, 0, .. raw]);
    }

    public Msg Recipient(int type, string? name, string? address)
    {
        var part = new Msg().Number(0x0C15, type);
        if (name is not null)
        {
            part.Text(0x3001, name);
        }

        if (address is not null)
        {
            part.Text(0x39FE, address);
        }

        _parts.Add(($"__recip_version1.0_#{_recipients++:X8}", part));
        return this;
    }

    public Msg File(string? name, byte[] data, string? type = null, Action<Msg>? more = null)
    {
        var part = new Msg().Number(0x3705, 1).Bytes(0x3701, data);
        if (name is not null)
        {
            part.Text(0x3707, name);
        }

        if (type is not null)
        {
            part.Text(0x370E, type);
        }

        more?.Invoke(part);
        return Attach(part);
    }

    public Msg Attached(Msg message, string? name = null)
    {
        var part = new Msg().Number(0x3705, 5);
        if (name is not null)
        {
            part.Text(0x3001, name);
        }

        part._parts.Add(("__substg1.0_3701000D", message));
        return Attach(part);
    }

    public Msg Attach(Msg part)
    {
        _parts.Add(($"__attach_version1.0_#{_attachments++:X8}", part));
        return this;
    }

    public byte[] Build()
    {
        var file = new MemoryStream();
        using (var root = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            var names = root.CreateStorage("__nameid_version1.0");
            foreach (var name in (string[])["00020102", "00030102", "00040102"])
            {
                Write(names, "__substg1.0_" + name, []);
            }

            WriteTo(root, 32);
            root.Flush();
        }

        return file.ToArray();
    }

    /// <summary>A <c>.msg</c> with <paramref name="levels"/> messages inside each other; level 1 is the file.</summary>
    public static Msg Nested(int levels)
    {
        var message = Mail(subject: $"level {levels}").Body($"body {levels}");
        for (var level = levels - 1; level >= 1; level--)
        {
            message = Mail(subject: $"level {level}").Body($"body {level}").Attached(message);
        }

        return message;
    }

    private void WriteTo(Storage storage, int headerSize)
    {
        foreach (var (name, data) in _streams)
        {
            Write(storage, name, data);
        }

        var properties = new MemoryStream();
        properties.Write(new byte[headerSize]);
        foreach (var (tag, value) in _properties)
        {
            properties.Write(BitConverter.GetBytes(tag));
            properties.Write(BitConverter.GetBytes(6u));
            properties.Write(BitConverter.GetBytes(value));
        }

        Write(storage, "__properties_version1.0", properties.ToArray());
        foreach (var (name, part) in _parts)
        {
            part.WriteTo(storage.CreateStorage(name), name.EndsWith("3701000D", StringComparison.Ordinal) ? 24 : 8);
        }
    }

    private static void Write(Storage storage, string name, byte[] data)
    {
        using var stream = storage.CreateStream(name);
        stream.Write(data);
    }
}
