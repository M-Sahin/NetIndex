namespace NetIndex.Ingestion.Mail;

/// <summary>
/// What a reader of a loaded message has to know about how complete it is and how it was protected.
/// </summary>
/// <remarks>In the flat metadata the flags are lower-case names joined by commas, under <see cref="MailMetadataKeys.Flags"/>.</remarks>
[Flags]
public enum MailFlags
{
    /// <summary>Nothing to report.</summary>
    None = 0,

    /// <summary><c>encrypted</c>: the message, or a block in its text, is encrypted and was not decrypted. What is encrypted is not in the content.</summary>
    Encrypted = 1,

    /// <summary>
    /// <c>signed</c>: the message carries a signature. It was NOT checked: this says that a signature is present, never
    /// that it is valid.
    /// </summary>
    Signed = 2,

    /// <summary>
    /// <c>opaque-signed</c>: the message is wrapped inside its signature. It was not unwrapped, so only its headers and
    /// subject were read. The signature was not checked.
    /// </summary>
    OpaqueSigned = 4,

    /// <summary><c>truncated</c>: the body is longer than the limit and was cut there.</summary>
    Truncated = 8,

    /// <summary><c>incomplete</c>: the file ends before the message does, or a part has no end. What could be read is here; more may be missing.</summary>
    Incomplete = 16,
}
