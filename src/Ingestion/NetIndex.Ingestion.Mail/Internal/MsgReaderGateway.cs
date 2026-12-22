using System.Buffers.Binary;
using System.Text;
using OpenMcdf;
using MsgReaderMessage = MsgReader.Outlook.Storage.Message;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>What MsgReader reads for us from one message.</summary>
internal sealed record OutlookFields(
    string? Subject,
    MailParticipant? Sender,
    DateTimeOffset? SentAt,
    string? MessageId,
    string? PlainBody,
    bool PlainBodyCut);

/// <summary>
/// The one place where MsgReader opens anything.
/// </summary>
/// <remarks>
/// <para>
/// Left to its defaults, MsgReader checks the certificate of a signed message, and for that Windows connects to an address
/// that the sender wrote into the certificate. The check is switched off here, and an architecture test holds that this
/// stays the only way in.
/// </para>
/// <para>
/// MsgReader also reads everything in a file at once, attachments of attachments included, and its RTF converter can run
/// for minutes. It therefore gets a small message of its own, with nothing in it but the fields to read: no attachment,
/// no RTF or HTML, no recipient.
/// </para>
/// </remarks>
internal static class MsgReaderGateway
{
    private const ushort Unicode = 0x001F;
    private const ushort BodyId = 0x1000;

    // 1 January 4501, Outlook's word for "none". Zero means the same. The last days before the year 10000 have no counterpart in every time zone.
    private const ulong NoDate = 0x0CB34557A3DD4000;
    private static readonly ulong LastDate = (ulong)DateTime.SpecifyKind(DateTime.MaxValue.AddDays(-2), DateTimeKind.Utc).ToFileTimeUtc();

    // Message class, subject; name, address type, address and SMTP address of the author and of who sent for them; message id.
    private static readonly ushort[] TextFields =
        [0x001A, 0x0037, 0x0042, 0x0064, 0x0065, 0x5D02, 0x0C1A, 0x0C1E, 0x0C1F, 0x5D01, 0x1035];

    /// <summary>Opens a message without checking the certificate it may be signed with.</summary>
    public static MsgReaderMessage Open(Stream message) => new(message, verifySignature: false);

    /// <summary>Reads the fields and the plain body of a message.</summary>
    /// <param name="properties">The message.</param>
    /// <param name="maxBodyBytes">How much of the plain body is of use.</param>
    public static OutlookFields Read(OutlookProperties properties, int maxBodyBytes)
    {
        using var file = Extract(properties, maxBodyBytes, out var bodyCut);
        using var message = Open(file);
        var author = Participant(message.SenderRepresenting?.DisplayName, message.SenderRepresenting?.Email);
        var sender = Participant(message.Sender?.DisplayName, message.Sender?.Email);
        return new OutlookFields(
            FieldText.Field(message.Subject),
            author is null || (author.Address is null && author.Name == sender?.Name) ? sender : author,
            message.SentOn is { } sent && sent != default ? sent.ToUniversalTime() : null,
            FieldText.MessageId(message.Id),
            message.BodyText,
            bodyCut);
    }

    private static MemoryStream Extract(OutlookProperties properties, int maxBodyBytes, out bool bodyCut)
    {
        var file = new MemoryStream();
        using (var root = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            var names = root.CreateStorage("__nameid_version1.0");
            foreach (var name in (ReadOnlySpan<string>)["00020102", "00030102", "00040102"])
            {
                Write(names, "__substg1.0_" + name, []);
            }

            var table = new MemoryStream();
            table.Write(new byte[OutlookProperties.FileHeaderSize]);
            foreach (var id in TextFields)
            {
                AddText(root, table, id, properties.Text(id));
            }

            AddText(root, table, BodyId, properties.Text(BodyId, maxBodyBytes, strict: true, out bodyCut));
            if (properties.Time(0x0039) is { } sent and > 0 && sent < LastDate && sent != NoDate)
            {
                AddEntry(table, 0x0039, 0x0040, sent);
            }

            Write(root, "__properties_version1.0", table.ToArray());
            root.Flush();
        }

        file.Position = 0;
        return file;
    }

    private static void AddText(Storage root, Stream table, ushort id, string? text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            var bytes = Encoding.Unicode.GetBytes(text);
            Write(root, $"__substg1.0_{id:X4}{Unicode:X4}", bytes);
            AddEntry(table, id, Unicode, (ulong)bytes.Length + 2);
        }
    }

    private static void AddEntry(Stream table, ushort id, ushort type, ulong value)
    {
        Span<byte> entry = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(entry, ((uint)id << 16) | type);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], 6);
        BinaryPrimitives.WriteUInt64LittleEndian(entry[8..], value);
        table.Write(entry);
    }

    private static void Write(Storage storage, string name, byte[] bytes)
    {
        using var stream = storage.CreateStream(name);
        stream.Write(bytes);
    }

    // An address inside an Exchange organisation ("/O=...") is of no use outside it.
    private static MailParticipant? Participant(string? name, string? address)
        => EmlReader.ParticipantOf(name, address?.Contains('@') == true ? address : null);
}
