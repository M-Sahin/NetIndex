using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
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

    public byte[] Cms(bool detached)
    {
        using var certificate = Certificate();
        var cms = new SignedCms(new ContentInfo(Encoding.Latin1.GetBytes(Entity)), detached);
        cms.ComputeSignature(new CmsSigner(certificate) { IncludeOption = X509IncludeOption.EndCertOnly });
        return cms.Encode();
    }

    public static byte[] Enveloped()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=reader", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cms = new EnvelopedCms(new ContentInfo("Content-Type: text/plain\r\n\r\ntop secret"u8.ToArray()));
        cms.Encrypt(new CmsRecipient(certificate));
        return cms.Encode();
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
