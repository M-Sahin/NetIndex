using MimeKit;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Reads internet mail (RFC 5322 and MIME) with MimeKit.</summary>
internal static class EmlReader
{
    private const int MaxParticipants = 10_000;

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
        var message = parser.ParseMessage(draft.Context.CancellationToken);
        if (!message.Headers.Any(header => MailHeaders.Contains(header.Field)))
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
        var root = parser.ParseEntity(draft.Context.CancellationToken);
        if (parser.Incomplete)
        {
            draft.Flags |= MailFlags.Incomplete;
        }

        new EmlBodyReader(draft, parser.EndMissing).Read(root);
    }

    /// <summary>Reads the headers that Outlook keeps of a received message.</summary>
    public static MailMetadata ReadTransportHeaders(byte[] headers, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(headers, writable: false);
        return ReadFields(new MimeMessage(HeaderList.Load(stream, cancellationToken)));
    }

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
        if (message is null)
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
        var date = message.Headers.Contains(HeaderId.Date) ? message.Date : default;
        return new MailMetadata
        {
            Subject = FieldText.Clean(message.Subject),
            Sender = Participants(message.From).FirstOrDefault() ?? Participant(message.Sender),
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
        address = FieldText.Clean(address);
        name = FieldText.Clean(FieldText.Clean(name)?.Trim('\'', '"', ' '));
        if (string.Equals(name, address, StringComparison.OrdinalIgnoreCase))
        {
            name = null;
        }

        return name is null && address is null ? null : new MailParticipant(name, address);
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
        while (file.AsSpan(at).StartsWith("From "u8) || file.AsSpan(at).StartsWith(">From "u8))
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

    private static Core.Abstractions.NetIndexDocumentLoadException NotAMail()
        => MailFailure.Malformed("The file is not a mail message: it does not start with mail headers.");
}
