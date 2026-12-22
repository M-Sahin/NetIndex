# Third-party notices

NetIndex itself is licensed under Apache-2.0 (see [LICENSE](LICENSE)). This file lists the third-party packages that
`NetIndex.Ingestion.Mail` brings with it. NetIndex does not modify them and does not embed them: they are NuGet
dependencies, restored from their own packages.

It covers this one package. The other NetIndex packages name their dependencies in their own NuGet metadata.

## NetIndex.Ingestion.Mail (target net9.0)

Versions as restored; each licence as stated in the package itself, unless the row says otherwise.

| Package | Version | Licence | Publisher | Why it is here |
|---|---|---|---|---|
| [MimeKit.Core](https://github.com/jstedfast/MimeKit) | 5.1.1 | MIT | Jeffrey Stedfast | Reads `.eml`, HTML and RTF |
| [MsgReader](https://github.com/Sicos1977/MSGReader) | 6.2.2 | MIT | Kees van Spelde | Reads the fields and plain text of `.msg` |
| [OpenMcdf](https://github.com/openmcdf/openmcdf) | 3.4.0 | MPL-2.0 | ironfede, jeremy-visionaid | Compound files; by MsgReader and used directly |
| [RtfPipe](https://github.com/erdomke/RtfPipe) | 2.0.7677.4303 | MIT (1) | Eric Domke | By MsgReader; not called by NetIndex |
| [Microsoft.Maui.Graphics](https://github.com/dotnet/maui) | 11.0.20 | MIT | Microsoft | By MsgReader; not called by NetIndex |
| [Microsoft.IO.RecyclableMemoryStream](https://github.com/Microsoft/Microsoft.IO.RecyclableMemoryStream) | 4.0.1 | MIT | Microsoft | By MsgReader |
| [System.Security.Cryptography.Pkcs](https://github.com/dotnet/dotnet) | 11.0.1 | MIT | Microsoft | By MsgReader; not called by NetIndex |
| [UTF.Unknown](https://github.com/CharsetDetector/UTF-unknown) | 2.8.0 | MPL-1.1 | Julian Verdurmen, Rustam Sayfutdinov, Rudi Pettazzi, Shy Shalom | By MsgReader |
| [Microsoft.Bcl.Cryptography](https://github.com/dotnet/dotnet) | 11.0.1 | MIT | Microsoft | Part of .NET on a newer target (2) |
| [System.Formats.Asn1](https://github.com/dotnet/dotnet) | 11.0.1 | MIT | Microsoft | Part of .NET on a newer target (2) |
| [System.Security.Cryptography.Cng](https://github.com/dotnet/runtime) | 5.0.0 | MIT | Microsoft | Part of .NET on a newer target (2) |
| [System.Memory](https://github.com/dotnet/maintenance-packages) | 4.6.3 | MIT | Microsoft | Part of .NET; adds no file on net9.0 (2) |
| [System.Numerics.Vectors](https://github.com/dotnet/maintenance-packages) | 4.6.1 | MIT | Microsoft | Part of .NET; adds no file on net9.0 (2) |
| [System.Runtime.CompilerServices.Unsafe](https://github.com/dotnet/maintenance-packages) | 6.1.2 | MIT | Microsoft | Part of .NET; adds no file on net9.0 (2) |

| [Microsoft.Extensions.DependencyInjection.Abstractions](https://github.com/dotnet/dotnet) | 10.0.3 | MIT | Microsoft | In every NetIndex package (3) |
| [Microsoft.Extensions.Options](https://github.com/dotnet/dotnet) | 10.0.3 | MIT | Microsoft | In most NetIndex packages (3) |
| [Microsoft.Extensions.Primitives](https://github.com/dotnet/dotnet) | 10.0.3 | MIT | Microsoft | By Microsoft.Extensions.Options (3) |

(1) The RtfPipe package states no licence. Its source is the licence file of its repository,
<https://github.com/erdomke/RtfPipe/blob/master/LICENSE>.

(2) Brought by the packages above on this target. Several are not restored at all on a newer .NET.

(3) Not new with this package.

The 11.0.1 packages of Microsoft (System.Security.Cryptography.Pkcs, Microsoft.Bcl.Cryptography, System.Formats.Asn1) say
in the build that Microsoft does not test them on net9.0. MsgReader requires these versions. NetIndex does not call them.

The MPL-licensed packages are used unmodified. Their source is at the links above.

### Signatures are not checked

`NetIndex.Ingestion.Mail` never checks a signature or a certificate, and says so in its flags: `signed` means that a
signature is present, not that it is valid. The reason is the network. Checking a certificate makes the operating
system fetch from addresses that are written in the certificate, which is to say chosen by whoever sent the mail.
MsgReader does this check by default; NetIndex opens every file with it switched off, in one place, and does not hand it
signed content.
