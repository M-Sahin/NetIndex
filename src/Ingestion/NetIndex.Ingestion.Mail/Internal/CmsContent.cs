namespace NetIndex.Ingestion.Mail.Internal;

internal enum CmsKind
{
    Unknown,
    Signed,
    Enveloped,
}

/// <summary>
/// Tells from the first bytes of a CMS structure (S/MIME) whether it is signed or encrypted. It reads the type and
/// nothing else: no certificate, key or signature.
/// </summary>
internal static class CmsContent
{
    // 1.2.840.113549.1.7.x, and 1.2.840.113549.1.9.16.1.x for the authenticated kinds.
    private static ReadOnlySpan<byte> Pkcs7 => [0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07];

    private static ReadOnlySpan<byte> Smime => [0x06, 0x0B, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x09, 0x10, 0x01];

    /// <summary>How many bytes are enough to decide.</summary>
    public const int Needed = 32;

    public static CmsKind KindOf(ReadOnlySpan<byte> content)
    {
        // SEQUENCE, its length in any form, then the type.
        if (content.Length < 2 || content[0] != 0x30)
        {
            return CmsKind.Unknown;
        }

        var start = 2 + (content[1] > 0x80 ? content[1] & 0x7F : 0);
        if (start >= content.Length)
        {
            return CmsKind.Unknown;
        }

        var type = content[start..];
        if (type.StartsWith(Pkcs7) && type.Length > Pkcs7.Length)
        {
            return type[Pkcs7.Length] switch { 2 => CmsKind.Signed, 3 or 4 or 6 => CmsKind.Enveloped, _ => CmsKind.Unknown };
        }

        return type.StartsWith(Smime) && type.Length > Smime.Length && type[Smime.Length] == 23 ? CmsKind.Enveloped : CmsKind.Unknown;
    }
}
