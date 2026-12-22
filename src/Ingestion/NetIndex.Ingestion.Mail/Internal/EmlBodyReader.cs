using MimeKit;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Walks the parts of one message: what is its text, what is a picture in it, and what is attached.</summary>
internal sealed class EmlBodyReader(MailDraft draft, bool endMissing)
{
    private const string PgpMessage = "-----BEGIN PGP MESSAGE-----";
    private const string PgpMessageEnd = "-----END PGP MESSAGE-----";
    private const string PgpSigned = "-----BEGIN PGP SIGNED MESSAGE-----";

    private readonly CancellationToken _cancellationToken = draft.Context.CancellationToken;

    // Every container asks again about all that is inside it. Without a memory the same text would be decoded each time.
    private readonly Dictionary<(MimeEntity Part, string Subtype, bool Named), bool> _hasText = [];

    private MimeEntity? _last;

    public void Read(MimeEntity root)
    {
        _last = root;
        while (_last is Multipart { Count: > 0 } multipart)
        {
            _last = multipart[^1];
        }

        Read(root, new Place(Text: true, IsRoot: true));
        ApplyInlinePgp(draft);
    }

    /// <summary>Recognises a PGP block that is written into the text itself.</summary>
    public static void ApplyInlinePgp(MailDraft draft)
    {
        if (draft.Body.StartsWith(PgpMessage))
        {
            draft.Body.Clear();
            draft.Flags |= MailFlags.Encrypted;
        }
        else if (draft.Body.Remove(PgpMessage, PgpMessageEnd))
        {
            draft.Flags |= MailFlags.Encrypted;
        }
        else if (draft.Body.StartsWith(PgpSigned))
        {
            draft.Flags |= MailFlags.Signed;
        }
    }

    private void Read(MimeEntity entity, Place place)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (entity.ContentType.IsMimeType("message", "external-body"))
        {
            Skip(entity, MailSkipReason.External);
            return;
        }

        switch (entity)
        {
            case Multipart multipart:
                draft.MimeDepth++;
                ReadMultipart(multipart, place);
                draft.MimeDepth--;
                break;
            case MessagePart message when entity.ContentType.IsMimeType("message", "*"):
                Attach(entity, new SourcePart { ReadMessage = inner => EmlReader.ReadAttached(message.Message, inner, endMissing && ReferenceEquals(message, _last)) });
                break;
            case MimePart part:
                ReadLeaf(part, place);
                break;
            default:
                Skip(entity, MailSkipReason.Unsupported);
                break;
        }
    }

    private void ReadMultipart(Multipart multipart, Place place)
    {
        var type = multipart.ContentType;
        var inside = place with { IsRoot = false, IsRelated = false, Named = false };
        if (multipart.Count == 0 && place.Text && !type.IsMimeType("multipart", "encrypted"))
        {
            // The boundary is missing or wrong: the parser takes everything for what comes before the first part.
            draft.Flags |= MailFlags.Incomplete;
            using var text = new StringReader(multipart.Preamble ?? string.Empty);
            BodyReader.Read(text, html: false, draft);
            return;
        }

        if (type.IsMimeType("multipart", "encrypted"))
        {
            // The first part names the method, the second is the message.
            draft.Flags |= MailFlags.Encrypted;
            for (var i = Math.Min(1, multipart.Count - 1); i >= 0 && i < multipart.Count; i++)
            {
                Skip(multipart[i], MailSkipReason.Encrypted);
            }
        }
        else if (type.IsMimeType("multipart", "signed"))
        {
            draft.Flags |= MailFlags.Signed;
            for (var i = 0; i < multipart.Count; i++)
            {
                if (i != 1 || !IsSignature(multipart[i], multipart))
                {
                    Read(multipart[i], inside with { IsRoot = i == 0 && place.IsRoot });
                }
            }
        }
        else if (type.IsMimeType("multipart", "alternative"))
        {
            var chosen = place.Text ? Choose(multipart) : -1;
            for (var i = 0; i < multipart.Count; i++)
            {
                Read(multipart[i], inside with { Text = i == chosen, Named = true });
            }
        }
        else if (type.IsMimeType("multipart", "related"))
        {
            var root = RootOf(multipart);
            for (var i = 0; i < multipart.Count; i++)
            {
                Read(multipart[i], i == root ? inside with { Named = true } : inside with { Text = false, IsRelated = true });
            }
        }
        else
        {
            // Reports and scanners give the body a file name. It is the body all the same when there is no other.
            var named = place.Text && !multipart.Any(part => HasText(part, "plain", false) || HasText(part, "html", false))
                ? multipart.FirstOrDefault(part => part is MimePart leaf && IsBodyText(leaf, true) && PartFormat.Find(null, FieldText.FullFileName(leaf.FileName)) is null)
                : null;
            foreach (var part in multipart)
            {
                Read(part, inside with { Named = part == named });
            }
        }
    }

    private void ReadLeaf(MimePart part, Place place)
    {
        var type = part.ContentType;
        var attached = part.ContentDisposition?.IsAttachment == true;
        if (IsBodyText(part, place.IsRoot || place.Named))
        {
            if (place.Text)
            {
                ReadText(part);
            }
            else if (place.IsRelated)
            {
                Attach(part, new SourcePart());
            }
        }
        else if (IsCms(part, place.IsRoot))
        {
            ReadCms(part, place.IsRoot);
        }
        else if (type.IsMimeType("image", "*")
            && ((!attached && (place.IsRelated || part.ContentDisposition is not null)) || (place.IsRelated && part.ContentId is not null)))
        {
            draft.InlineImages++;
        }
        else
        {
            Attach(part, new SourcePart());
        }
    }

    private void ReadText(MimePart part)
    {
        var declared = MailCharsets.Find(part.ContentType.Charset);
        var html = IsText(part, "html");
        using var text = TextDecoding.Open(() => Open(part), declared, html, _cancellationToken);
        BodyReader.Read(text, html, draft);
    }

    /// <summary>Reads the wrapper of S/MIME. What it wraps is not opened, signed or not.</summary>
    private void ReadCms(MimePart part, bool isRoot)
    {
        var kind = part.ContentType.Parameters["smime-type"]?.ToLowerInvariant() switch
        {
            "signed-data" => CmsKind.Signed,
            "enveloped-data" or "authenveloped-data" => CmsKind.Enveloped,
            null or "" => CmsContent.KindOf(Start(part)),
            _ => CmsKind.Unknown,
        };

        draft.AddProtected(PartOf(part), kind, isMessage: isRoot);
    }

    /// <summary>
    /// The alternative to read: plain text when it says something, else the last HTML, which is the richest the sender
    /// offers; -1 when there is neither.
    /// </summary>
    private int Choose(Multipart alternatives)
    {
        var html = -1;
        for (var i = 0; i < alternatives.Count; i++)
        {
            if (HasText(alternatives[i], "plain", true))
            {
                return i;
            }

            if (HasText(alternatives[i], "html", true))
            {
                html = i;
            }
        }

        return html;
    }

    private bool HasText(MimeEntity entity, string subtype, bool named)
    {
        var key = (entity, subtype, named);
        if (!_hasText.TryGetValue(key, out var found))
        {
            found = FindText(entity, subtype, named);
            _hasText[key] = found;
        }

        return found;
    }

    private bool FindText(MimeEntity entity, string subtype, bool named) => entity switch
    {
        // An alternative inside an alternative makes its own choice; it counts for the richer kind it holds.
        Multipart inner when inner.ContentType.IsMimeType("multipart", "alternative") || inner.ContentType.IsMimeType("multipart", "related")
            => subtype == "html" && inner.Any(part => HasText(part, "html", true) || HasText(part, "plain", true)),
        Multipart inner => inner.Any(part => HasText(part, subtype, false)) && (subtype == "html" || !inner.Any(part => HasText(part, "html", false))),
        MimePart part => IsText(part, subtype) && IsBodyText(part, named) && !IsBlank(part),
        _ => false,
    };

    private bool IsBlank(MimePart part)
    {
        try
        {
            using var text = TextDecoding.Open(() => Open(part), MailCharsets.Find(part.ContentType.Charset), html: false, _cancellationToken);
            var buffer = new char[4096];
            int read;
            while ((read = text.Read(buffer, 0, buffer.Length)) > 0)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (!BodyReader.IsBlank(buffer.AsSpan(0, read)))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Core.Abstractions.NetIndexDocumentLoadException)
        {
            // An unknown character set. Reading it says so.
            return false;
        }
    }

    /// <param name="part">The part.</param>
    /// <param name="named">Whether it can be the body although it has a file name.</param>
    private static bool IsBodyText(MimePart part, bool named)
        => (IsText(part, "plain") || IsText(part, "html"))
            && part.ContentDisposition?.IsAttachment != true
            && (named || string.IsNullOrEmpty(part.FileName));

    private static bool IsText(MimePart part, string subtype)
    {
        if (part.ContentType.IsMimeType("text", subtype))
        {
            return true;
        }

        // "Content-Type: text" or nothing at all, which RFC 2045 has us read as plain text. The parser says unknown bytes.
        return part.ContentType.IsMimeType("application", "octet-stream")
            && part.Headers[HeaderId.ContentType]?.Split(';')[0].Trim().ToLowerInvariant() is { } type
            && (type == subtype || (subtype == "plain" && type is "" or "text"));
    }

    /// <summary>Whether the second part of a signed message is the signature. A sender can put anything there.</summary>
    private static bool IsSignature(MimeEntity part, Multipart signed)
        => part.ContentType.MimeType.ToLowerInvariant() is "application/pgp-signature" or "application/pkcs7-signature" or "application/x-pkcs7-signature"
            || (part.ContentType.MediaType.Equals("application", StringComparison.OrdinalIgnoreCase)
                && part.ContentType.MediaSubtype.EndsWith("-signature", StringComparison.OrdinalIgnoreCase)
                && part.ContentType.MimeType.Equals(signed.ContentType.Parameters["protocol"], StringComparison.OrdinalIgnoreCase));

    private static bool IsCms(MimePart part, bool isRoot)
        => part.ContentType.IsMimeType("application", "pkcs7-mime") || part.ContentType.IsMimeType("application", "x-pkcs7-mime")
            || (isRoot && part.FileName?.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase) == true);

    private static int RootOf(Multipart related)
    {
        var start = related.ContentType.Parameters["start"]?.Trim('<', '>', ' ');
        for (var i = 0; start is not null && i < related.Count; i++)
        {
            if (related[i].ContentId == start)
            {
                return i;
            }
        }

        return 0;
    }

    private void Skip(MimeEntity entity, MailSkipReason reason) => Attach(entity, new SourcePart { Skip = reason });

    private void Attach(MimeEntity entity, SourcePart part)
        => draft.Add(PartOf(entity) with { Skip = part.Skip, ReadMessage = part.ReadMessage });

    private SourcePart PartOf(MimeEntity entity) => new()
    {
        RawName = NameOf(entity),
        ContentType = entity.ContentType.MimeType,
        Measure = limit => entity is MimePart leaf ? Count(leaf, limit) : 0,
        Read = () => entity is MimePart leaf ? Decode(leaf) : [],
    };

    private static string? NameOf(MimeEntity entity)
        => entity is MimePart part ? part.FileName : entity.ContentDisposition?.FileName ?? entity.ContentType.Name;

    private long Count(MimePart part, long limit)
    {
        using var stream = Open(part);
        var buffer = new byte[81920];
        long size = 0;
        int read;
        while (size <= limit && (read = stream.Read(buffer)) > 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            size += read;
        }

        return size;
    }

    private byte[] Decode(MimePart part)
    {
        // All parts read through one stream over the file, so one at a time.
        lock (draft.Context.Gate)
        {
            using var stream = Open(part);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }

    private static byte[] Start(MimePart part)
    {
        using var stream = Open(part);
        var bytes = new byte[CmsContent.Needed];
        return bytes[..stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)];
    }

    private static Stream Open(MimePart part) => part.Content?.Open() ?? Stream.Null;

    /// <summary>Where a part stands: whether its text belongs to the body, and what it is a part of.</summary>
    private readonly record struct Place(bool Text, bool IsRoot = false, bool IsRelated = false, bool Named = false);
}
