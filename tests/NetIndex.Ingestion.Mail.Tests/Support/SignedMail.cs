using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NetIndex.Ingestion.Mail.Tests.Support;

/// <summary>
/// Mail signed with a throw-away certificate that tells a verifier to fetch from <paramref name="baseUrl"/>: whoever
/// checks the certificate connects to that address.
/// </summary>
internal sealed class SignedMail(string baseUrl)
{
    public const string Entity = "Content-Type: text/plain; charset=utf-8\r\n\r\nsigned body\r\n";

    public string ClearEntity() => "Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; micalg=sha-256; boundary=\"sig\"\r\n\r\n"
        + "--sig\r\n" + Entity + "\r\n--sig\r\n" + Eml.File("smime.p7s", "application/pkcs7-signature; name=smime.p7s", Cms(true)) + "--sig--\r\n";

    public string OpaqueEntity(string smimeType = "; smime-type=signed-data")
        => Eml.File("smime.p7m", "application/pkcs7-mime; name=smime.p7m" + smimeType, Cms(false));

    public Msg ClearMsg() => Msg.Standard("IPM.Note.SMIME.MultipartSigned").File("smime.p7m", Encoding.Latin1.GetBytes(ClearEntity()), "multipart/signed");

    public Msg OpaqueMsg() => Msg.Standard("IPM.Note.SMIME").File("smime.p7m", Cms(false), "application/pkcs7-mime");

    /// <summary>A CMS SignedData (RFC 5652), with a true signature by a certificate that is inside.</summary>
    public byte[] Cms(bool detached)
    {
        using var certificate = Certificate();
        using var key = certificate.GetRSAPrivateKey()!;
        var content = Encoding.Latin1.GetBytes(Entity);
        return Content("1.2.840.113549.1.7.2", writer =>
        {
            writer.WriteInteger(1);
            using (writer.PushSetOf())
            {
                Algorithm(writer, Sha256);
            }

            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier(Data);
                if (!detached)
                {
                    using (writer.PushSequence(Tag(0)))
                    {
                        writer.WriteOctetString(content);
                    }
                }
            }

            using (writer.PushSetOf(Tag(0)))
            {
                writer.WriteEncodedValue(certificate.RawData);
            }

            using (writer.PushSetOf())
            using (writer.PushSequence())
            {
                writer.WriteInteger(1);
                IssuerAndSerial(writer, certificate);
                Algorithm(writer, Sha256);
                Algorithm(writer, RsaEncryption);
                writer.WriteOctetString(key.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            }
        });
    }

    /// <summary>The certificate inside what <see cref="Cms"/> returns.</summary>
    public static X509Certificate2 SignerOf(byte[] cms)
    {
        var message = new AsnReader(cms, AsnEncodingRules.BER).ReadSequence();
        message.ReadObjectIdentifier();
        var signed = message.ReadSequence(Tag(0)).ReadSequence();
        signed.ReadInteger();
        signed.ReadSetOf();
        signed.ReadSequence();
        return X509CertificateLoader.LoadCertificate(signed.ReadSetOf(Tag(0)).ReadEncodedValue().Span);
    }

    /// <summary>A CMS EnvelopedData (RFC 5652): encrypted for a reader who does not exist.</summary>
    public static byte[] Enveloped()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=reader", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var aes = Aes.Create();
        return Content("1.2.840.113549.1.7.3", writer =>
        {
            writer.WriteInteger(0);
            using (writer.PushSetOf())
            using (writer.PushSequence())
            {
                writer.WriteInteger(0);
                IssuerAndSerial(writer, certificate);
                Algorithm(writer, RsaEncryption);
                writer.WriteOctetString(key.Encrypt(aes.Key, RSAEncryptionPadding.Pkcs1));
            }

            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier(Data);
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("2.16.840.1.101.3.4.1.42");
                    writer.WriteOctetString(aes.IV);
                }

                writer.WriteOctetString(aes.EncryptCbc("Content-Type: text/plain\r\n\r\ntop secret"u8, aes.IV), Tag(0, constructed: false));
            }
        });
    }

    private const string Data = "1.2.840.113549.1.7.1";
    private const string Sha256 = "2.16.840.1.101.3.4.2.1";
    private const string RsaEncryption = "1.2.840.113549.1.1.1";

    private static Asn1Tag Tag(int number, bool constructed = true) => new(TagClass.ContextSpecific, number, constructed);

    private static byte[] Content(string type, Action<AsnWriter> write)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier(type);
            using (writer.PushSequence(Tag(0)))
            using (writer.PushSequence())
            {
                write(writer);
            }
        }

        return writer.Encode();
    }

    private static void Algorithm(AsnWriter writer, string id)
    {
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier(id);
            writer.WriteNull();
        }
    }

    private static void IssuerAndSerial(AsnWriter writer, X509Certificate2 certificate)
    {
        using (writer.PushSequence())
        {
            writer.WriteEncodedValue(certificate.IssuerName.RawData);
            writer.WriteInteger(certificate.SerialNumberBytes.Span);
        }
    }

    private X509Certificate2 Certificate()
    {
        var tag = Guid.NewGuid().ToString("N");
        using var issuerKey = RSA.Create(2048);
        var issuerRequest = new CertificateRequest("CN=issuer " + tag, issuerKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        issuerRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var issuer = issuerRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(9));

        var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=signer " + tag, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(null, [$"{baseUrl}/{tag}/issuer.cer"]));
        request.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([$"{baseUrl}/{tag}/crl"]));
        using var certificate = request.Create(issuer, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(5), RandomNumberGenerator.GetBytes(8));
        return certificate.CopyWithPrivateKey(key);
    }
}
