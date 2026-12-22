using System.Text;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Reads Outlook message files: a message, what is attached to it, and the messages attached to that (MS-OXMSG).</summary>
internal sealed class OutlookReader
{
    private const string RecipientPrefix = "__recip_version1.0_#";
    private const string AttachmentPrefix = "__attach_version1.0_#";
    private const int MaxTransportHeaderBytes = 512 * 1024;

    private readonly CompoundFile.Folder _folder;
    private readonly OutlookProperties _properties;
    private readonly MailDraft _draft;
    private readonly int _bodyLimit;
    private (string? Html, bool Cut)? _rtf;

    private OutlookReader(CompoundFile.Folder folder, int headerSize, int? codePage, MailDraft draft)
    {
        _folder = folder;
        _properties = new OutlookProperties(folder, headerSize, codePage, draft.Context.CancellationToken);
        _draft = draft;
        _bodyLimit = draft.Context.Options.MaxBodyCharacters;
    }

    private MailReadContext Context => _draft.Context;

    /// <summary>Reads a whole <c>.msg</c> file.</summary>
    public static void ReadFile(byte[] file, MailDraft draft)
    {
        var opened = CompoundFile.Open(file, draft.Context.CancellationToken);
        if (opened.IsCut)
        {
            draft.Flags |= MailFlags.Incomplete;
        }

        new OutlookReader(opened.Root, OutlookProperties.FileHeaderSize, null, draft).Read();
    }

    private void Read()
    {
        Context.CancellationToken.ThrowIfCancellationRequested();
        var messageClass = _properties.Text(0x001A)?.Trim() ?? string.Empty;
        if (!IsMail(messageClass))
        {
            throw MailFailure.UnsupportedContent("The Outlook file is not a mail but another kind of item, for example an appointment or a contact.");
        }

        var (recipients, attachments) = Items();
        _draft.Fields = ReadFields(recipients);

        if (!(IsClass(messageClass, "IPM.Note.SMIME") && attachments.Count == 1 && TryReadProtected(attachments[0])))
        {
            ReadBody();
            var pictures = new Lazy<HashSet<string>>(FindReferencedPictures);
            foreach (var attachment in attachments)
            {
                AddAttachment(attachment, pictures);
            }
        }

        if (_properties.Damaged)
        {
            _draft.Flags |= MailFlags.Incomplete;
        }
    }

    // A message without a class is a mail by MS-OXCMSG; delivery reports are messages about a mail.
    private static bool IsMail(string messageClass)
        => messageClass.Length == 0 || IsClass(messageClass, "IPM.Note") || IsClass(messageClass, "REPORT.IPM.Note");

    private static bool IsClass(string messageClass, string expected)
        => messageClass.StartsWith(expected, StringComparison.OrdinalIgnoreCase)
            && (messageClass.Length == expected.Length || messageClass[expected.Length] == '.');

    private (List<OutlookProperties> Recipients, List<OutlookProperties> Attachments) Items()
    {
        var names = new List<string>();
        foreach (var name in _folder.FolderNames)
        {
            if (name.StartsWith(RecipientPrefix, StringComparison.OrdinalIgnoreCase) || name.StartsWith(AttachmentPrefix, StringComparison.OrdinalIgnoreCase))
            {
                Context.CountEntity();
                names.Add(name);
            }
        }

        // The names end in a hexadecimal number of fixed width: their order is the order in the message.
        names.Sort(StringComparer.OrdinalIgnoreCase);
        var recipients = new List<OutlookProperties>();
        var attachments = new List<OutlookProperties>();
        foreach (var name in names)
        {
            Context.CancellationToken.ThrowIfCancellationRequested();
            var item = new OutlookProperties(_folder.Open(name)!, OutlookProperties.ItemHeaderSize, _properties.CodePage, Context.CancellationToken);
            (name.StartsWith(RecipientPrefix, StringComparison.OrdinalIgnoreCase) ? recipients : attachments).Add(item);
        }

        return (recipients, attachments);
    }

    private MailMetadata ReadFields(List<OutlookProperties> recipients)
    {
        var sentAt = _properties.Time(0x0039);
        var messageId = FieldText.MessageId(_properties.Text(0x1035));
        var inReplyTo = FieldText.MessageId(_properties.Text(0x1042));
        var sender = Sender();
        var to = Recipients(recipients, 1, 0x0E04);
        var cc = Recipients(recipients, 2, 0x0E03);

        // What Outlook did not keep, or keeps as an address inside an Exchange organisation, the original headers may tell.
        MailMetadata? headers = null;
        if (messageId is null || inReplyTo is null || sentAt is null || sender?.Address is null || NoAddress(to) || NoAddress(cc))
        {
            headers = ReadTransportHeaders();
        }

        return new MailMetadata
        {
            Subject = FieldText.Field(_properties.Text(0x0037)),
            Sender = sender?.Address is null && headers?.Sender?.Address is not null ? headers.Sender : sender ?? headers?.Sender,
            SentAt = sentAt ?? headers?.SentAt,
            MessageId = messageId ?? headers?.MessageId,
            InReplyTo = inReplyTo ?? headers?.InReplyTo,
            To = NoAddress(to) && headers?.To.Count > 0 ? headers.To : to,
            Cc = NoAddress(cc) && headers?.Cc.Count > 0 ? headers.Cc : cc,
        };
    }

    /// <summary>The author; when the file names none, whoever sent it for them.</summary>
    private MailParticipant? Sender()
    {
        var author = Participant(_properties.Text(0x0042), _properties.Text(0x5D02), _properties.Text(0x0065));
        var sender = Participant(_properties.Text(0x0C1A), _properties.Text(0x5D01), _properties.Text(0x0C1F));
        return author is null || (author.Address is null && author.Name == sender?.Name) ? sender : author;
    }

    // An address inside an Exchange organisation ("/O=...") is of no use outside it.
    private static MailParticipant? Participant(string? name, string? smtp, string? address)
        => new[] { smtp, address }.FirstOrDefault(a => a?.Contains('@') == true) is { } found ? EmlReader.ParticipantOf(name, found)

            // The two can be swapped.
            : name?.Contains('@') == true && address?.StartsWith('/') == false ? EmlReader.ParticipantOf(address, name)
            : EmlReader.ParticipantOf(name, null);

    private static bool NoAddress(List<MailParticipant> participants) => participants.All(p => p.Address is null);

    /// <summary>The recipients of one kind. The kind for blind copies is asked for nowhere.</summary>
    private List<MailParticipant> Recipients(List<OutlookProperties> recipients, int kind, ushort displayNames)
    {
        if (recipients.Count == 0)
        {
            var names = _properties.Text(displayNames) ?? string.Empty;
            Context.CountAddresses(names.Length);
            return names.Split(';', EmlReader.MaxParticipants)
                .Select(name => EmlReader.ParticipantOf(name, null)).OfType<MailParticipant>().ToList();
        }

        var found = new List<MailParticipant>();
        foreach (var recipient in recipients)
        {
            // The upper bits say whether a copy was already delivered.
            if ((recipient.Number(0x0C15) & 0xF) != kind)
            {
                continue;
            }

            if (Participant(recipient.Text(0x3001) ?? recipient.Text(0x5FF6), recipient.Text(0x39FE), recipient.Text(0x3003)) is { } participant)
            {
                found.Add(participant);
                if (found.Count == EmlReader.MaxParticipants)
                {
                    break;
                }
            }
        }

        return found;
    }

    private MailMetadata? ReadTransportHeaders()
    {
        if (_properties.Text(0x007D, MaxTransportHeaderBytes, strict: false, out _) is not { } text)
        {
            return null;
        }

        // Old versions put a title above them: "Microsoft Mail Internet Headers Version 2.0".
        var rest = text.AsSpan().Trim();
        while (rest.IndexOf('\n') is var end and > 0 && rest[..end].IndexOfAny(": ") is var at && (at < 0 || rest[at] == ' '))
        {
            Context.CancellationToken.ThrowIfCancellationRequested();
            rest = rest[(end + 1)..].TrimStart();
        }

        try
        {
            return EmlReader.ReadTransportHeaders(Encoding.UTF8.GetBytes(string.Concat(rest, "\r\n\r\n")), Context);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private void ReadBody()
    {
        // More characters than the body may have, at up to four bytes each, and some that are dropped.
        var limit = (int)Math.Min((4L * _bodyLimit) + 65_536, int.MaxValue / 2);
        if (_properties.Text(0x1000, limit, strict: true, out var cut) is { } plain && !BodyReader.IsBlank(plain))
        {
            Append(plain, html: false, cut);
        }

        if (_draft.Body.IsEmpty && OpenHtml(out cut) is { } html)
        {
            using (html)
            {
                Append(html, html: true, cut);
            }
        }

        if (_draft.Body.IsEmpty && ReadRtf(out cut) is { } rtf)
        {
            Append(rtf, html: true, cut);
        }

        EmlBodyReader.ApplyInlinePgp(_draft);
    }

    private void Append(string text, bool html, bool cut)
    {
        using var reader = new StringReader(text);
        Append(reader, html, cut);
    }

    private void Append(TextReader text, bool html, bool cut)
    {
        BodyReader.Read(text, html, _draft);
        if (cut)
        {
            _draft.Body.Cut();
        }
    }

    private TextReader? OpenHtml(out bool cut)
    {
        var limit = (int)Math.Min(2 * HtmlReducer.InputLimit(_bodyLimit), int.MaxValue / 2);
        if (_properties.Bytes(0x1013, limit, out cut) is { } bytes)
        {
            // Named UTF-16, but it starts with two characters of one byte each: then it is not, and has to be found out.
            var codePage = _properties.Number(0x3FDE) ?? 0;
            codePage = OutlookProperties.IsWide(codePage) && bytes is [not (0 or 0xFE or 0xFF), not (0 or 0xFE or 0xFF), ..] ? 0 : codePage;
            return TextDecoding.Open(() => new MemoryStream(bytes, writable: false), MailCharsets.Find(codePage), html: true, Context.CancellationToken);
        }

        return _properties.Text(0x1013, limit, strict: true, out cut) is { } text ? new StringReader(text) : null;
    }

    private string? ReadRtf(out bool cut)
    {
        if (_rtf is null)
        {
            var limit = (int)Math.Min(HtmlReducer.InputLimit(_bodyLimit), int.MaxValue / 2);
            var cutInside = false;
            var html = _properties.Bytes(0x1009, limit, out cut) is { Length: > 0 } compressed ? RtfReducer.ToHtml(compressed, Context, out cutInside) : null;
            _rtf = (html, cut || cutInside);
        }

        (var result, cut) = _rtf.Value;
        return result;
    }

    /// <summary>
    /// Reads a signed or encrypted message. Outlook keeps it as one attachment that holds the original, as it was sent.
    /// </summary>
    private bool TryReadProtected(OutlookProperties attachment)
    {
        var size = attachment.Content(0x3701)?.Length ?? 0;
        if (attachment.Bytes(0x3701, CmsContent.Needed, out _) is not { Length: > 0 } start)
        {
            return false;
        }

        if (CmsContent.KindOf(start) is var kind and not CmsKind.Unknown)
        {
            _draft.AddProtected(Part(attachment), kind, isMessage: true);
            return true;
        }

        // Text, then: the headers of a multipart/signed.
        if (start[0] is < 0x20 or > 0x7E || size > Context.Options.MaxAttachmentSizeBytes)
        {
            return false;
        }

        Context.CountAttachedFile(size);
        if (attachment.Bytes(0x3701, (int)size, out _) is not { } entity)
        {
            return false;
        }

        EmlReader.ReadEntity(entity, _draft);
        return true;
    }

    private void AddAttachment(OutlookProperties attachment, Lazy<HashSet<string>> pictures)
    {
        var part = Part(attachment);
        var method = attachment.Number(0x3705) ?? 1;
        if (method is 2 or 3 or 4 or 7)
        {
            _draft.Add(part with { Skip = MailSkipReason.External });
            return;
        }

        if (method == 6)
        {
            _draft.Add(part with { Skip = MailSkipReason.Unsupported, SkipDetail = "OLE object" });
            return;
        }

        if (method == 5)
        {
            _draft.Add(attachment.Object(0x3701) is { } message
                ? part with { ContentType = part.ContentType ?? "application/vnd.ms-outlook", ReadMessage = inner => ReadEmbedded(message, inner) }
                : part with { Skip = MailSkipReason.Malformed });
            return;
        }

        if (IsPicture(part) && (attachment.Flag(0x7FFE) || (attachment.Number(0x3714) & 4) == 4
            || (attachment.Text(0x3712)?.Trim('<', '>', ' ') is { Length: > 0 } id && pictures.Value.Contains(id))))
        {
            _draft.InlineImages++;
            return;
        }

        if (IsCms(part))
        {
            _draft.AddProtected(part, CmsContent.KindOf(attachment.Bytes(0x3701, CmsContent.Needed, out _) ?? []), isMessage: false);
            return;
        }

        _draft.Add(part);
    }

    private static bool IsCms(SourcePart part)
        => part.ContentType?.Split(';')[0].Trim().ToLowerInvariant() is "application/pkcs7-mime" or "application/x-pkcs7-mime"
            || string.Equals(part.RawName, "smime.p7m", StringComparison.OrdinalIgnoreCase);

    private void ReadEmbedded(CompoundFile.Folder message, MailDraft inner)
        => new OutlookReader(message, OutlookProperties.EmbeddedHeaderSize, _properties.CodePage, inner).Read();

    private SourcePart Part(OutlookProperties attachment)
    {
        var content = attachment.Content(0x3701);
        return new SourcePart
        {
            RawName = attachment.Text(0x3707) ?? attachment.Text(0x3704) ?? attachment.Text(0x3001),
            ContentType = attachment.Text(0x370E),
            Measure = limit => content is null || (content.Length <= limit && !content.IsWhole)
                ? throw MailFailure.Malformed("The attachment's bytes are not in the file.")
                : content.Length,
            Read = () => content?.Read((int)content.Length) ?? [],
        };
    }

    private static bool IsPicture(SourcePart part)
        => part.ContentType?.TrimStart().StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
            || Path.GetExtension(FieldText.FullFileName(part.RawName)).ToLowerInvariant()
                is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".webp" or ".svg" or ".emf" or ".wmf" or ".ico";

    /// <summary>The content ids that the HTML body shows as pictures.</summary>
    private HashSet<string> FindReferencedPictures()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var html = _properties.Bytes(0x1013, (int)Math.Min(2 * HtmlReducer.InputLimit(_bodyLimit), int.MaxValue / 2), out _) is { } bytes
            ? Encoding.Latin1.GetString(bytes)
            : _properties.Text(0x1013) ?? ReadRtf(out _) ?? string.Empty;
        for (var at = html.IndexOf("cid:", StringComparison.OrdinalIgnoreCase); at >= 0; at = html.IndexOf("cid:", at + 4, StringComparison.OrdinalIgnoreCase))
        {
            var rest = html.AsSpan(at + 4);
            var end = rest[..Math.Min(rest.Length, 1024)].IndexOfAny("\"'<> )\r\n\t");
            if (end > 0)
            {
                found.Add(Uri.UnescapeDataString(rest[..end].ToString()));
            }
        }

        return found;
    }
}
