# Third-party notices

NetIndex itself is licensed under Apache-2.0 (see [LICENSE](LICENSE)). This file lists the third-party packages that
`NetIndex.Ingestion.Mail` brings with it. NetIndex does not modify them and does not embed them: they are NuGet
dependencies, restored from their own packages.

It covers this one package. The other NetIndex packages name their dependencies in their own NuGet metadata.

## NetIndex.Ingestion.Mail (target net9.0)

Versions as restored; each licence as stated in the package itself, unless the row says otherwise.

| Package | Version | Licence | Publisher | Why it is here |
|---|---|---|---|---|
| [MimeKit.Core](https://github.com/jstedfast/MimeKit) | 5.1.1 | MIT | Jeffrey Stedfast | Reads `.eml`; HTML, RTF and headers in `.msg` |
| [Microsoft.Extensions.DependencyInjection.Abstractions](https://github.com/dotnet/dotnet) | 10.0.3 | MIT | Microsoft | In every NetIndex package (1) |
| [Microsoft.Extensions.Options](https://github.com/dotnet/dotnet) | 10.0.3 | MIT | Microsoft | In most NetIndex packages (1) |
| [Microsoft.Extensions.Primitives](https://github.com/dotnet/dotnet) | 10.0.3 | MIT | Microsoft | By Microsoft.Extensions.Options (1) |

(1) Not new with this package.

The Outlook `.msg` format is read by NetIndex's own code. MimeKit.Core reads what is inside: HTML, RTF, signed mail and
original headers.

### Only in the tests

[OpenMcdf](https://github.com/openmcdf/openmcdf) 3.4.0 (MPL-2.0; ironfede, jeremy-visionaid) writes the `.msg` files that the
tests of `NetIndex.Ingestion.Mail` read. It is used unmodified, and no NetIndex package brings it.

### Signatures are not checked

`NetIndex.Ingestion.Mail` never checks a signature or a certificate, and says so in its flags: `signed` means that a
signature is present, not that it is valid. The reason is the network. Checking a certificate makes the operating
system fetch from addresses that are written in the certificate, which is to say chosen by whoever sent the mail.
The package contains no code that could do it.
