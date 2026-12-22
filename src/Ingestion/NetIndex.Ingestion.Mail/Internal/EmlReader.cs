using MimeKit;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Reads internet mail (RFC 5322 and MIME) with MimeKit.</summary>
internal static class EmlReader
{
    /// <summary>How many people one field may name; the rest are left out.</summary>
    public const int MaxParticipants = 10_000;

    private static readonly HashSet<string> MailHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "From", "Sender", "Reply-To", "To", "Cc", "Bcc", "Subject", "Date", "Message-ID", "In-Reply-To", "References",
        "Received", "Return-Path", "Delivered-To", "MIME-Version", "Content-Type",
    };

    /// <summary>Reads a whole <c>.eml</c> file.</summary>
    public static void ReadFile(byte[] file, MailDraft draft)
    {
        var start = FirstHeader(file);
        var parser = Parser(file, start, draft);
        var message = parser.Parse(p => p.ParseMessage(draft.Context.CancellationToken));
        if (!IsMail(message))
        {
            throw NotAMail();
        }

        if (parser.Incomplete)
        {
            draft.Flags |= MailFlags.Incomplete;
        }

        ReadMessage(message, draft, parser.EndMissing);
    }

    /// <summary>Reads a MIME entity that stands for a message's body: the content of a signed Outlook message.</summary>
    public static void ReadEntity(byte[] entity, MailDraft draft)
    {
        var parser = Parser(entity, 0, draft);
        var root = parser.Parse(p => p.ParseEntity(draft.Context.CancellationToken));
        if (parser.Incomplete)
        {
            draft.Flags |= MailFlags.Incomplete;
        }

        new EmlBodyReader(draft, parser.EndMissing).Read(root);
    }

    /// <summary>Reads the headers that Outlook keeps of a received message.</summary>
    public static MailMetadata ReadTransportHeaders(byte[] headers, MailReadContext context)
    {
        using var stream = new MemoryStream(headers, writable: false);
        var list = HeaderList.Load(new ParserOptions { MaxHeaderLength = headers.Length + 1 }, stream, context.CancellationToken);
        foreach (var header in list)
        {
            context.CountHeader(header);
        }

        return ReadFields(new MimeMessage(list));
    }

    private static bool IsMail(MimeMessage message) => message.Headers.Any(header => MailHeaders.Contains(header.Field));

    private static BoundedMimeParser Parser(byte[] file, int start, MailDraft draft)
        => new(new MemoryStream(file, start, file.Length - start, writable: false), draft);

    private static void ReadMessage(MimeMessage message, MailDraft draft, bool endMissing)
    {
        draft.Fields = ReadFields(message);
        if (message.Body is not null)
        {
            new EmlBodyReader(draft, endMissing).Read(message.Body);
        }
    }

    /// <summary>Reads a message that is attached as it is. Its parts are already parsed.</summary>
    /// <param name="message">The message.</param>
    /// <param name="draft">Where it goes.</param>
    /// <param name="endMissing">Whether the file ends inside this message.</param>
    public static void ReadAttached(MimeMessage? message, MailDraft draft, bool endMissing)
    {
        if (message is null || !IsMail(message))
        {
            throw NotAMail();
        }

        if (endMissing)
        {
            draft.Flags |= MailFlags.Incomplete;
        }

        ReadMessage(message, draft, endMissing);
    }

    private static MailMetadata ReadFields(MimeMessage message)
    {
        // A sender like "root (Cron Daemon)" is no address by the standard; it is kept as a name.
        var date = message.Headers.Contains(HeaderId.Date) ? message.Date : default;
        return new MailMetadata
        {
            Subject = FieldText.Field(message.Subject),
            Sender = Participants(message.From).FirstOrDefault() ?? Participant(message.Sender) ?? ParticipantOf(message.Headers[HeaderId.From], null),
            To = Participants(message.To),
            Cc = Participants(message.Cc),
            SentAt = date == default ? null : date,
            MessageId = FieldText.MessageId(message.MessageId),
            InReplyTo = FieldText.MessageId(message.InReplyTo),
        };
    }

    private static List<MailParticipant> Participants(InternetAddressList addresses)
        => addresses.Mailboxes.Select(Participant).OfType<MailParticipant>().Take(MaxParticipants).ToList();

    private static MailParticipant? Participant(MailboxAddress? mailbox)
        => mailbox is null ? null : ParticipantOf(mailbox.Name, mailbox.Address);

    /// <summary>A participant from the two values; <see langword="null"/> when both say nothing.</summary>
    public static MailParticipant? ParticipantOf(string? name, string? address)
    {
        address = FieldText.Clean(FieldText.Field(address)?.Trim('\'', '<', '>', ' '));
        name = FieldText.Field(name);
        name = WithoutQuotes(name);

        // Some programs put the address where the name belongs.
        if (address is null && name is not null && name.IndexOf('@') is > 0 and var at && at == name.LastIndexOf('@') && at < name.Length - 1
            && name.AsSpan().IndexOfAny(" <>,;\"") < 0)
        {
            (address, name) = (name, null);
        }

        if (string.Equals(name, address, StringComparison.OrdinalIgnoreCase))
        {
            name = null;
        }

        return name is null && address is null ? null : new MailParticipant(name, address);
    }

    /// <summary>Takes off the quotes around a name, however many; in one pass, because a sender can write 65,000.</summary>
    private static string? WithoutQuotes(string? name)
    {
        var inner = name.AsSpan();
        while (inner is ['"', .., '"'] or ['\'', .., '\''])
        {
            inner = inner[1..^1].Trim();
        }

        return inner.Length == (name?.Length ?? 0) ? name : FieldText.Clean(inner.ToString());
    }

    /// <summary>
    /// Finds where the headers start. MimeKit reads anything as a message, so what is no mail has to be told apart here:
    /// a mail's first line is a header.
    /// </summary>
    private static int FirstHeader(byte[] file)
    {
        var at = file.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        while (at < file.Length && file[at] is (byte)'\r' or (byte)'\n')
        {
            at++;
        }

        // The separator line of a mailbox file, which some exports leave on top.
        while (IsSeparator(file.AsSpan(at)))
        {
            var end = file.AsSpan(at).IndexOf((byte)'\n');
            if (end < 0)
            {
                throw NotAMail();
            }

            at += end + 1;
        }

        var line = file.AsSpan(at);
        var colon = line.IndexOf((byte)':');
        if (colon <= 0 || line[..colon].TrimEnd(" \t"u8).ContainsAnyExceptInRange((byte)33, (byte)126))
        {
            throw NotAMail();
        }

        return at;
    }

    // "From someone@example.org Tue ...", but not "From : someone", which is a header with a space too many.
    private static bool IsSeparator(ReadOnlySpan<byte> line)
        => line.StartsWith(">From "u8) || (line.StartsWith("From "u8) && !line["From "u8.Length..].TrimStart(" \t"u8).StartsWith(":"u8));

    private static Core.Abstractions.NetIndexDocumentLoadException NotAMail()
        => MailFailure.Malformed("The file is not a mail message: it does not start with mail headers.");
}
