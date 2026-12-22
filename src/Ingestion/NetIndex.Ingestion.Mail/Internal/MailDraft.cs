using System.Globalization;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Mail.Documents;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>A part of a message that is not its body, as a reader found it.</summary>
internal sealed record SourcePart
{
    /// <summary>The name as the sender wrote it.</summary>
    public string? RawName { get; init; }

    public string? ContentType { get; init; }

    /// <summary>Set when the reader already knows that the part cannot be read.</summary>
    public MailSkipReason? Skip { get; init; }

    public string? SkipDetail { get; init; }

    /// <summary>Reads an attached message that needs no unpacking.</summary>
    public Action<MailDraft>? ReadMessage { get; init; }

    /// <summary>Counts the decoded bytes, up to one more than the given limit.</summary>
    public Func<long, long> Measure { get; init; } = static _ => 0;

    /// <summary>Returns the decoded bytes.</summary>
    public Func<byte[]> Read { get; init; } = static () => [];
}

/// <summary>
/// One message while it is being read. Both readers fill it, so a mail gives the same result in either format.
/// </summary>
internal sealed class MailDraft
{
    private readonly MailReadContext _context;
    private readonly MailDraft? _parent;
    private readonly string? _place;
    private readonly int _level;
    private readonly List<MailAttachment> _attachments = [];
    private readonly List<MailDocument> _messages = [];
    private readonly List<MailSkippedPart> _skipped = [];
    private readonly string _id = Guid.NewGuid().ToString("N");
    private int _parts;
    private MailFlags _protectedPart;
    private bool _afterPgpVersion;
    private string? _name;
    private string? _contentType;

    public MailDraft(MailReadContext context)
        : this(context, null, null, 1, 0)
    {
    }

    private MailDraft(MailReadContext context, MailDraft? parent, string? place, int level, int mimeDepth)
    {
        _context = context;
        _parent = parent;
        _place = place;
        _level = level;
        MimeDepth = mimeDepth;
        Body = new BodyText(context.BodyLimit);
    }

    public MailReadContext Context => _context;

    public MailMetadata Fields { get; set; } = new();

    public BodyText Body { get; }

    public MailFlags Flags { get; set; }

    public int InlineImages { get; set; }

    /// <summary>How many multiparts are open around what is being read, over all messages.</summary>
    public int MimeDepth { get; set; }

    /// <summary>How many more levels of messages may be read below this one.</summary>
    public int RemainingLevels => _context.Options.MaxMessageDepth - _level;

    /// <summary>Whether anything besides the body was found.</summary>
    public bool HasParts => _parts > 0;

    /// <summary>Lists a part that is signed or encrypted as a whole. Nothing opens it.</summary>
    /// <param name="part">The part.</param>
    /// <param name="kind">What it is.</param>
    /// <param name="isMessage">
    /// Whether it stands for the message itself. Otherwise it is somebody's attachment, and says something about this
    /// message only if that has no text of its own.
    /// </param>
    public void AddProtected(SourcePart part, CmsKind kind, bool isMessage)
    {
        var flag = kind switch { CmsKind.Signed => MailFlags.OpaqueSigned, CmsKind.Enveloped => MailFlags.Encrypted, _ => MailFlags.None };
        if (isMessage)
        {
            Flags |= flag;
        }
        else if (_protectedPart == MailFlags.None)
        {
            _protectedPart = flag;
        }

        Add(part with { Skip = kind == CmsKind.Enveloped ? MailSkipReason.Encrypted : MailSkipReason.Unsupported });
    }

    /// <summary>Gives the part its place and decides what becomes of it. Never fails because of the part.</summary>
    public void Add(SourcePart part)
    {
        _context.CancellationToken.ThrowIfCancellationRequested();
        _parts++;
        var number = _parts.ToString(CultureInfo.InvariantCulture);
        var place = _place is null ? number : $"{_place}/{number}";
        var fullName = FieldText.FullFileName(part.RawName);
        var name = FieldText.FileName(part.RawName);
        var type = FieldText.Clean(part.ContentType)?.ToLowerInvariant();

        // PGP/MIME that lost its multipart/encrypted on the way: a part with the version, then one with the message.
        var isPgpVersion = type == "application/pgp-encrypted";
        if (isPgpVersion || (_afterPgpVersion && part.ReadMessage is null && IsPgpMessage(type, fullName)))
        {
            _protectedPart = MailFlags.Encrypted;
            part = part with { Skip = MailSkipReason.Encrypted };
        }

        _afterPgpVersion = isPgpVersion;
        if (type == "application/x-microsoft-rpmsg-message" || name == "message.rpmsg")
        {
            // Microsoft's rights-protected mail.
            _protectedPart = MailFlags.Encrypted;
            part = part with { Skip = MailSkipReason.Encrypted };
        }

        void Skip(MailSkipReason reason, string? detail = null) => _skipped.Add(new MailSkippedPart(place, name, type, reason, detail));

        if (part.Skip is { } known)
        {
            Skip(known, part.SkipDetail);
            return;
        }

        var isMessage = part.ReadMessage is not null || PartFormat.IsMailFile(type, fullName);
        var format = isMessage ? null : PartFormat.Find(type, fullName);
        if (isMessage && RemainingLevels <= 0)
        {
            Skip(MailSkipReason.TooDeep);
        }
        else if (!isMessage && format is null)
        {
            Skip(MailSkipReason.Unsupported);
        }
        else if (!_context.TryTakeAttachment())
        {
            Skip(MailSkipReason.Limit);
        }
        else
        {
            try
            {
                if (isMessage)
                {
                    AddMessage(part, place, part.RawName is null ? null : name, type);
                    return;
                }

                var limit = _context.Options.MaxAttachmentSizeBytes;
                var size = part.Measure(limit);
                if (size > limit)
                {
                    Skip(MailSkipReason.TooLarge);
                    return;
                }

                _attachments.Add(new MailAttachment(place, name, type, format!.Value, size, part.Read));
            }
            catch (NetIndexDocumentLoadException exception)
            {
                Skip(ReasonOf(exception.Reason), exception.Message);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                Skip(MailSkipReason.Malformed, exception.GetType().Name);
            }
        }
    }

    public MailDocument Build()
    {
        if (Body.IsEmpty)
        {
            Flags |= _protectedPart;
        }

        if (Body.Truncated)
        {
            Flags |= MailFlags.Truncated;
        }

        var fields = Fields with { Flags = Flags };
        var body = Body.ToString();
        _context.CountBody(body.Length);
        var subject = _context.Options.IncludeSubjectInContent ? fields.Subject : null;
        var content = subject is null ? body : body.Length == 0 ? subject : $"{subject}\n\n{body}";
        return new MailDocument(
            _id, content, fields, Metadata(fields), _context.SourceUri, _place, _parent?._id, _attachments, _messages, _skipped, InlineImages)
        {
            Name = _parent is null ? _context.FileName : _name,
            ContentType = _contentType,
        };
    }

    private static bool IsPgpMessage(string? type, string fullName)
        => type is null or "application/octet-stream" || Path.GetExtension(fullName).ToLowerInvariant() is ".asc" or ".pgp" or ".gpg";

    private void AddMessage(SourcePart part, string place, string? name, string? contentType)
    {
        var draft = new MailDraft(_context, this, place, _level + 1, MimeDepth) { _name = name, _contentType = contentType };
        if (part.ReadMessage is not null)
        {
            part.ReadMessage(draft);
        }
        else
        {
            var limit = Math.Min(_context.Options.MaxAttachmentSizeBytes, _context.Options.MaxFileSizeBytes);
            var size = part.Measure(limit);
            if (size > limit)
            {
                throw MailFailure.TooLarge("The attached mail file is larger than the limit.");
            }

            _context.CountAttachedFile(size);
            MailFileLoader.ReadInto(draft, part.Read());
        }

        _messages.Add(draft.Build());
    }

    private Dictionary<string, string> Metadata(MailMetadata fields)
    {
        var metadata = new Dictionary<string, string>();

        void Set(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                metadata[key] = value;
            }
        }

        Set(MailMetadataKeys.Subject, fields.Subject);
        Set(MailMetadataKeys.Sender, fields.Sender?.ToString());
        Set(MailMetadataKeys.To, Joined(fields.To));
        Set(MailMetadataKeys.Cc, Joined(fields.Cc));
        Set(MailMetadataKeys.SentAt, fields.SentAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        Set(MailMetadataKeys.MessageId, fields.MessageId);
        Set(MailMetadataKeys.InReplyTo, fields.InReplyTo);
        Set(MailMetadataKeys.Flags, FlagNames(fields.Flags));
        Set("file_name", _parent is null ? _context.FileName : _name);
        if (_parent is not null)
        {
            Set(MailMetadataKeys.ParentDocumentId, _parent._id);
            Set(MailMetadataKeys.ParentMessageId, _parent.Fields.MessageId);
            Set(MailMetadataKeys.Place, _place);
        }

        return metadata;
    }

    /// <summary>The people in one value, as far as they fit. A store may keep it once per chunk.</summary>
    private static string Joined(IReadOnlyList<MailParticipant> participants)
    {
        var text = new System.Text.StringBuilder();
        foreach (var participant in participants)
        {
            var next = participant.ToString();
            if (text.Length + 2 + next.Length > FieldText.MaxFieldLength)
            {
                break;
            }

            text.Append(text.Length > 0 ? "; " : string.Empty).Append(next);
        }

        return text.ToString();
    }

    private static string FlagNames(MailFlags flags)
    {
        (MailFlags Flag, string Name)[] names =
        [
            (MailFlags.Encrypted, "encrypted"), (MailFlags.Signed, "signed"), (MailFlags.OpaqueSigned, "opaque-signed"),
            (MailFlags.Truncated, "truncated"), (MailFlags.Incomplete, "incomplete"),
        ];
        return string.Join(',', names.Where(n => flags.HasFlag(n.Flag)).Select(n => n.Name));
    }

    private static MailSkipReason ReasonOf(DocumentLoadFailureReason reason) => reason switch
    {
        DocumentLoadFailureReason.TooLarge => MailSkipReason.TooLarge,
        DocumentLoadFailureReason.UnsupportedCharset => MailSkipReason.UnsupportedCharset,
        DocumentLoadFailureReason.UnsupportedContent => MailSkipReason.Unsupported,
        _ => MailSkipReason.Malformed,
    };
}
