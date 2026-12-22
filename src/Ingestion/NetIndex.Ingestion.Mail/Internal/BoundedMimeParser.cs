using MimeKit;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>
/// MimeKit's parser with limits on what one file may make it build. The parser leaves an attachment's bytes where they
/// are, in the file's buffer, so a message attached to a message is not copied.
/// </summary>
internal sealed class BoundedMimeParser : MimeParser
{
    private readonly MailDraft _draft;
    private readonly long _length;
    private int _multiparts;
    private int _messages;

    public BoundedMimeParser(Stream file, MailDraft draft)
        : base(OptionsFor(draft), file, MimeFormat.Entity, MimeContentStorage.Source)
    {
        _draft = draft;
        _length = file.Length;
        _multiparts = draft.MimeDepth;
        ComplianceLogger = new EndWatcher(this);
    }

    /// <summary>Gets whether something in the file has no end.</summary>
    public bool Incomplete { get; private set; }

    /// <summary>Gets whether the file ended before the message did, so that its last part is the one that was cut.</summary>
    public bool EndMissing { get; private set; }

    // A message below the last level is skipped as a whole; what it holds must not fail the file.
    private bool BelowLastLevel => _messages > _draft.RemainingLevels;

    /// <summary>Parses, and tells a header that is too long from one that is broken.</summary>
    public T Parse<T>(Func<BoundedMimeParser, T> parse)
    {
        try
        {
            return parse(this);
        }
        catch (FormatException exception) when (exception.Message.Contains("maximum header length", StringComparison.Ordinal))
        {
            throw MailFailure.TooLarge($"The mail file has a header of more than {MailReadContext.MaxHeaderBytes} bytes.", exception);
        }
    }

    protected override void OnHeaderRead(Header header, int beginLineNumber, CancellationToken cancellationToken)
    {
        _draft.Context.CountHeader(header);
        base.OnHeaderRead(header, beginLineNumber, cancellationToken);
    }

    protected override void OnMimePartBegin(ContentType contentType, long beginOffset, int beginLineNumber, CancellationToken cancellationToken)
    {
        _draft.Context.CountEntity();
        base.OnMimePartBegin(contentType, beginOffset, beginLineNumber, cancellationToken);
    }

    protected override void OnMessagePartBegin(ContentType contentType, long beginOffset, int beginLineNumber, CancellationToken cancellationToken)
    {
        _draft.Context.CountEntity();
        _messages++;
        base.OnMessagePartBegin(contentType, beginOffset, beginLineNumber, cancellationToken);
    }

    protected override void OnMessagePartEnd(ContentType contentType, long beginOffset, int beginLineNumber, long headersEndOffset, long endOffset, int lines, CancellationToken cancellationToken)
    {
        _messages--;
        base.OnMessagePartEnd(contentType, beginOffset, beginLineNumber, headersEndOffset, endOffset, lines, cancellationToken);
    }

    protected override void OnMultipartBegin(ContentType contentType, long beginOffset, int beginLineNumber, CancellationToken cancellationToken)
    {
        _draft.Context.CountEntity();
        if (!BelowLastLevel)
        {
            _multiparts++;
            var limit = _draft.Context.Options.MaxMimeDepth;
            if (_multiparts > limit)
            {
                throw MailFailure.Malformed($"The message nests its parts more than {limit} levels deep.");
            }
        }

        base.OnMultipartBegin(contentType, beginOffset, beginLineNumber, cancellationToken);
    }

    protected override void OnMultipartEnd(ContentType contentType, long beginOffset, int beginLineNumber, long headersEndOffset, long endOffset, int lines, CancellationToken cancellationToken)
    {
        if (!BelowLastLevel)
        {
            _multiparts--;
        }

        base.OnMultipartEnd(contentType, beginOffset, beginLineNumber, headersEndOffset, endOffset, lines, cancellationToken);
    }

    private static ParserOptions OptionsFor(MailDraft draft)
    {
        var options = ParserOptions.Default.Clone();
        var limits = draft.Context.Options;

        // Only a stop for what is skipped anyway: the limit that callers set is enforced above, and first.
        options.MaxMimeDepth = limits.MaxMimeDepth + limits.MaxMessageDepth + 8;
        options.MaxHeaderLength = MailReadContext.MaxHeaderBytes;
        return options;
    }

    private sealed class EndWatcher(BoundedMimeParser parser) : IMimeComplianceLogger
    {
        public void Log(in MimeComplianceIssue issue)
        {
            switch (issue.Violation)
            {
                case MimeComplianceViolation.MessageTruncated or MimeComplianceViolation.EofBeforeBodySeparator or MimeComplianceViolation.IncompleteHeader:
                    parser.EndMissing = true;
                    parser.Incomplete = true;
                    break;
                case MimeComplianceViolation.MissingMultipartBoundary:
                    parser.Incomplete = true;
                    break;

                // Some writers leave out the padding. It means a cut only where the file ends.
                case MimeComplianceViolation.IncompleteBase64Quantum or MimeComplianceViolation.IncompleteUUEncodedLine
                    or MimeComplianceViolation.IncompleteUUEncodedContent when issue.StreamOffset >= parser._length:
                    parser.Incomplete = true;
                    break;
            }
        }
    }
}
