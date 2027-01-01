# NetIndex.Ingestion.Mail

Mail file loaders for NetIndex: `.eml` (internet mail) and `.msg` (Outlook). A message becomes one document: its text is the content, its fields are typed metadata. Its attachments come back beside it as raw parts, so you decide what happens to each.

```bash
dotnet add package NetIndex.Ingestion.Mail
```

```csharp
services.AddNetIndex(builder => builder
    .UseMailDocumentLoaders()
    .UsePdfDocumentLoader()      // optional: for attachments
    .UseWordDocumentLoader());   // optional: for attachments
```

```csharp
var loader = services.GetRequiredService<IDocumentLoader<EmlFormat>>();   // or MsgFormat
var mail = (MailDocument)await loader.LoadAsync("message.eml");

mail.Content;                 // subject, empty line, body as text
mail.TypedMetadata.Sender;    // also To, Cc, SentAt, MessageId, InReplyTo, Flags
mail.Attachments;             // PDF, DOCX, Markdown: Place, Name, Size, OpenRead()
mail.AttachedMessages;        // attached mails, already read, each a MailDocument with its own Name and Place
mail.Skipped;                 // every other part, with the reason

// Or let the registered loaders turn attachments into documents, each with its parent and place:
await foreach (var result in services.GetRequiredService<MailAttachmentLoader>().LoadAsync(mail)) { /* ... */ }
```

## What is read

- **Body:** the plain text when it has any, otherwise the HTML reduced to text, for `.msg` then the RTF. In HTML, scripts, styles, the head, comments, pictures, `datalist`, a `dialog` that is not open, and elements hidden by the `hidden` attribute, `display:none` or `visibility:hidden` are dropped; a link keeps its address in brackets, except for scripts, embedded data and places on the same page. Other ways to hide text (white on white, tiny fonts, style sheets) are not recognised: treat the content as untrusted text.
- **Line breaks** of the plain text are kept as sent, except that returns doubled on the way count once. Mail that marks its lines as flowed (`format=flowed`) is not joined up again.
- **Characters nobody sees** are removed from the body, the subject and names: controls, zero-width spaces, Unicode tag characters and supplementary variation selectors (a rare form of a Japanese character becomes its usual form), and the ones that reverse the direction of text. Joiners and direction marks that some scripts need stay.
- **Metadata holds names and mail addresses** of the sender and the recipients in To and Cc, under the `mail_*` keys (`MailMetadataKeys`). Whatever copies a document's metadata, onto chunks or into a log, copies personal data. The content holds none of it by itself, apart from what people wrote. Blind-copy recipients are never read. In the flat metadata `mail_to` and `mail_cc` are one text each, `; ` between people, a name in quotes when it holds a separator or looks like an address, and end at the last person who fits in 65,536 characters. To decide anything by address, use `TypedMetadata`. All of it is what the sender wrote: nobody checked it.
- **Places:** `"2"` is the second attachment of the file, `"3/1"` the first attachment of the mail attached third. Skipped parts count.

## Outlook files

`.msg` files are read by NetIndex's own code, written from Microsoft's published formats (MS-CFB, MS-OXMSG, MS-OXRTFCP), not by a library for them. MimeKit helps with what is inside: HTML, RTF, signed mail and the original headers. The code was compared with two libraries for the format on thousands of generated files. **It has not been tried on files that Outlook itself saved.** If one of yours is read wrongly, please open an issue, without the mail.

## Limits

All in `MailLoaderOptions`.

| Limit | Default | At the limit |
|---|---|---|
| File size | 100 MiB | the load fails, `TooLarge` |
| Nested messages | 5 levels, the file included | deeper ones are skipped, `too-deep` |
| Nested MIME parts | 32 levels | the load fails, `Malformed` |
| Attachments and attached messages in one file | 500 | the rest are skipped, `limit` |
| One attachment | 100 MiB | skipped, `too-large` |
| Body text of one message | 2,000,000 characters | cut there, flag `truncated` |

A mail attached as it is (`message/rfc822`), not as an encoded file, has no size of its own; what is attached to it is measured.

Fixed bounds behind them, each over the whole file: 50,000 parts or recipient entries, 250,000 header lines, 16 MiB of headers, 4 MiB of senders and recipients (`TooLarge`); attached mail files that unpack to more than the file size limit in total (skipped, `too-large`); as many characters of body text, and bytes of unpacked RTF, as the file size limit has bytes (cut, flag `truncated`); 10,000 recipients per field (the rest are left out); 65,536 characters for the subject or a name (cut); HTML or RTF of more than ten times the body limit, or with more than 10,000 elements open at once (cut, flag `truncated`).

## What is skipped, and what is flagged

A part without a document is listed in `Skipped` with its name and a reason (`ReasonCode`): `unsupported` (pictures, archives, `winmail.dat`, everything NetIndex has no loader for), `too-deep`, `limit`, `too-large`, `external` (only a reference to a file elsewhere), `encrypted`, `malformed`, `unsupported-charset`; from `MailAttachmentLoader` also `no-loader` and `load-failed`. That loader also lists an attachment as `too-large` when the PDF or Word loader refuses it because it unpacks to more than that loader's limits. It never fails the message. Pictures inside the body are counted in `InlineImageCount`, not listed.

| Flag | Meaning |
|---|---|
| `encrypted` | Not decrypted (S/MIME, PGP, Microsoft rights protection). Only the headers and the subject were read, and any readable text around a PGP block. |
| `signed` | The mail says that it is signed. **The signature was not checked.** |
| `opaque-signed` | The message is wrapped in its signature and was not unwrapped. Only the headers and the subject were read. |
| `truncated` | The body was longer than the limit. |
| `incomplete` | The file ends before the message does, or a part of it has no end. A mail of a single text part has no end mark, so a cut in its text cannot be noticed. |

**Signatures are never checked.** Checking a certificate makes the operating system fetch from addresses written in that certificate, chosen by whoever sent the mail. The loaders open no connection at all: no remote picture, no linked file, no certificate check.

## Errors

A file that cannot be read fails with `NetIndexDocumentLoadException`, whose `Reason` is `Malformed`, `TooLarge`, `UnsupportedCharset` or `UnsupportedContent` (an Outlook file that is an appointment, a contact or a task). Cancellation and I/O errors pass through as they are. `LoadDirectoryAsync` reads the files of its own format (`.eml` or `.msg`) and goes on after a bad file or a sub-folder it cannot list; set `MailLoaderOptions.OnDirectoryFileFailed`, or you won't hear about it.

Not supported: `.pst`, `.mbox`, mailboxes on a server, decryption.

## Third-party packages

MimeKit.Core 5.1.1 (MIT) reads `.eml`, and the HTML, RTF, signed mail and original headers inside `.msg`. With it come only packages that NetIndex uses anyway: Microsoft.Extensions.DependencyInjection.Abstractions, .Options and .Primitives 10.0.3 (MIT). `THIRD-PARTY-NOTICES.md` in the package has the details.

[Full documentation and source →](https://github.com/M-Sahin/NetIndex#readme)
