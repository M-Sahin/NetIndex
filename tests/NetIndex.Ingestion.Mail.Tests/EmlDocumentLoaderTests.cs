using System.Text;

namespace NetIndex.Ingestion.Mail.Tests;

public class EmlDocumentLoaderTests
{
    [Fact]
    public async Task Plain_text_mail_gives_subject_and_body_as_contentAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Text("Hello Bob,\r\n\r\nthe plan is ready.")));

        mail.Content.Should().Be("Quarterly plan\n\nHello Bob,\n\nthe plan is ready.");
        mail.SourceUri.Should().BeNull();
        mail.Place.Should().BeNull();
        mail.ParentDocumentId.Should().BeNull();
        mail.Id.Should().NotBeNullOrWhiteSpace();
        mail.Attachments.Should().BeEmpty();
        mail.AttachedMessages.Should().BeEmpty();
        mail.Skipped.Should().BeEmpty();
    }

    [Fact]
    public async Task Fields_are_typed_and_in_the_flat_metadataAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Text("Hello")));

        Fields.ShouldBeStandard(mail);
        mail.TypedMetadata.Flags.Should().Be(MailFlags.None);
        mail.Metadata.Should().NotContainKey(MailMetadataKeys.Flags);
    }

    [Fact]
    public async Task Bcc_is_read_nowhereAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Text("Hello")));

        mail.Content.Should().NotContain("ecret");
        string.Join("|", mail.Metadata.Values).Should().NotContain("ecret");
        mail.TypedMetadata.ToString().Should().NotContain("ecret");
    }

    [Fact]
    public async Task Names_and_addresses_are_not_in_the_contentAsync()
        => (await Load.EmlAsync(Eml.Message(Eml.Text("Hello")))).Content.Should().NotContain("xample");

    [Fact]
    public async Task Subject_line_can_be_left_out_of_the_contentAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Text("Hello")), new MailLoaderOptions { IncludeSubjectInContent = false });

        mail.Content.Should().Be("Hello");
        mail.TypedMetadata.Subject.Should().Be("Quarterly plan");
    }

    [Fact]
    public async Task Html_only_mail_is_reduced_to_textAsync()
        => (await Load.EmlAsync(Eml.Message(Eml.Html("<p>Hello <b>Bob</b></p><p>Second</p>")))).Content
            .Should().Be("Quarterly plan\n\nHello Bob\n\nSecond");

    [Fact]
    public async Task Plain_part_wins_over_htmlAsync()
        => (await Load.EmlAsync(Eml.Message(Eml.Multipart("alternative", Eml.Text("the plain one"), Eml.Html("<p>the html one</p>"))))).Content
            .Should().EndWith("the plain one").And.NotContain("html");

    [Fact]
    public async Task Html_is_used_when_the_plain_part_is_emptyAsync()
        => (await Load.EmlAsync(Eml.Message(Eml.Multipart("alternative", Eml.Text("  \r\n "), Eml.Html("<p>the html one</p>"))))).Content
            .Should().EndWith("the html one");

    [Fact]
    public async Task Html_inside_related_inside_alternative_is_foundAsync()
    {
        var related = Eml.Multipart("related", Eml.Html("<p>shown <img src=\"cid:x\"></p>"), Eml.File("logo.png", "image/png", [1], "inline"));
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("alternative", Eml.Text(""), related)));

        mail.Content.Should().EndWith("shown");
        mail.InlineImageCount.Should().Be(1);
        mail.Skipped.Should().BeEmpty();
    }

    [Fact]
    public async Task Text_parts_around_an_attachment_are_all_keptAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("before"), Eml.Pdf(), Eml.Text("after"))));

        mail.Content.Should().Be("Quarterly plan\n\nbefore\n\nafter");
        mail.Attachments.Should().ContainSingle();
    }

    [Fact]
    public async Task Attachments_have_name_type_size_place_and_bytesAsync()
    {
        var pdf = Load.Resource("sample.pdf");
        var docx = Load.Resource("sample.docx");
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed",
            Eml.Text("see attached"),
            Eml.File("plan.pdf", "application/pdf", pdf),
            Eml.File("plan.docx", "application/octet-stream", docx),
            Eml.File("photo.jpg", "image/jpeg", [1, 2, 3]),
            Eml.File("all.zip", "application/zip", [4, 5]))));

        mail.Attachments.Select(a => (a.Place, a.Name, a.Format, a.ContentType, a.Size)).Should().Equal(
            ("1", "plan.pdf", MailAttachmentFormat.Pdf, "application/pdf", pdf.Length),
            ("2", "plan.docx", MailAttachmentFormat.Docx, "application/octet-stream", docx.Length));
        ReadAll(mail.Attachments[0]).Should().Equal(pdf);
        ReadAll(mail.Attachments[1]).Should().Equal(docx);
        mail.Skipped.Select(s => (s.Place, s.Name, s.ReasonCode)).Should().Equal(
            ("3", "photo.jpg", "unsupported"), ("4", "all.zip", "unsupported"));
        mail.InlineImageCount.Should().Be(0);
    }

    [Fact]
    public async Task Markdown_is_recognised_by_type_and_by_nameAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed",
            Eml.Text("x"), Eml.File("a.md", "application/octet-stream", [1]), Eml.File("b", "text/markdown", [1]), Eml.File("c.txt", "text/plain", [1]))));

        mail.Attachments.Select(a => a.Format).Should().Equal(MailAttachmentFormat.Markdown, MailAttachmentFormat.Markdown);
        mail.Skipped.Should().ContainSingle().Which.Name.Should().Be("c.txt");
    }

    [Fact]
    public async Task Attachment_streams_are_independentAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), Eml.Pdf())));
        var reads = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => ReadAll(mail.Attachments[0]))));

        reads.Should().AllSatisfy(bytes => Encoding.ASCII.GetString(bytes).Should().Be("%PDF-1.4 test"));
    }

    [Fact]
    public async Task Attached_mail_is_a_nested_document_with_its_own_partsAsync()
    {
        var inner = "From: Eve <eve@example.test>\r\nSubject: Inner\r\nMessage-ID: <inner@example.test>\r\nMIME-Version: 1.0\r\n"
            + Eml.Multipart("mixed", Eml.Text("inner body"), Eml.Pdf("inner.pdf"), Eml.File("inner.zip", "application/zip", [1]));
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("outer"), Eml.Pdf(), Eml.File("a.zip", "application/zip", [1]), Eml.Attached(inner))));

        var nested = mail.AttachedMessages.Should().ContainSingle().Subject;
        nested.Place.Should().Be("3");
        nested.Content.Should().Be("Inner\n\ninner body");
        nested.ParentDocumentId.Should().Be(mail.Id);
        nested.Id.Should().NotBe(mail.Id);
        nested.Attachments.Should().ContainSingle().Which.Place.Should().Be("3/1");
        nested.Skipped.Should().ContainSingle().Which.Place.Should().Be("3/2");
        nested.Metadata.Should().Contain(MailMetadataKeys.ParentDocumentId, mail.Id)
            .And.Contain(MailMetadataKeys.ParentMessageId, "one@example.test").And.Contain(MailMetadataKeys.Place, "3");
        mail.Content.Should().NotContain("inner");
    }

    [Theory]
    [InlineData("mail.eml", "application/octet-stream")]
    [InlineData("mail", "message/rfc822")]
    public async Task Mail_attached_as_an_encoded_file_is_a_nested_documentAsync(string name, string type)
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("outer"),
            Eml.File(name, type, Encoding.ASCII.GetBytes("Subject: Inner\r\n" + Eml.Text("inner body"))))));

        mail.AttachedMessages.Should().ContainSingle().Which.Content.Should().Be("Inner\n\ninner body");
    }

    [Fact]
    public async Task Outlook_file_attached_to_an_eml_is_a_nested_documentAsync()
    {
        var msg = Msg.Mail(subject: "Inner").Body("inner body").File("in.pdf", [1, 2]).Build();
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("outer"), Eml.File("in.msg", "application/vnd.ms-outlook", msg))));

        var nested = mail.AttachedMessages.Should().ContainSingle().Subject;
        nested.Content.Should().Be("Inner\n\ninner body");
        nested.Attachments.Should().ContainSingle().Which.Place.Should().Be("1/1");
    }

    [Fact]
    public async Task Attached_mail_that_cannot_be_read_is_skipped_and_fails_nothingAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("outer"),
            Eml.File("bad.msg", "application/vnd.ms-outlook", [1, 2, 3]),
            Eml.File("bad.eml", "application/octet-stream", Encoding.ASCII.GetBytes("Subject: x\r\n" + Eml.Text("x", "text/plain; charset=klingon"))))));

        mail.Skipped.Select(s => s.ReasonCode).Should().Equal("malformed", "unsupported-charset");
        mail.Content.Should().EndWith("outer");
    }

    [Fact]
    public async Task Missing_fields_are_null_and_absentAsync()
    {
        var mail = await Load.EmlAsync("Subject: Only this\r\n" + Eml.Multipart("mixed", Eml.Text("x"), Eml.Attached("Subject: Inner\r\n" + Eml.Text("y"))));

        mail.TypedMetadata.MessageId.Should().BeNull();
        mail.TypedMetadata.SentAt.Should().BeNull();
        mail.TypedMetadata.Sender.Should().BeNull();
        mail.TypedMetadata.To.Should().BeEmpty();
        mail.Metadata.Keys.Should().Equal(MailMetadataKeys.Subject);
        mail.AttachedMessages[0].Metadata.Should().NotContainKey(MailMetadataKeys.ParentMessageId).And.ContainKey(MailMetadataKeys.ParentDocumentId);
    }

    [Theory]
    [InlineData("Date: not a date\r\n")]
    [InlineData("Date:\r\n")]
    [InlineData("Date: 99 Foo 99999 99:99:99\r\n")]
    [InlineData("")]
    public async Task Bad_or_missing_date_is_no_dateAsync(string header)
        => (await Load.EmlAsync("Subject: x\r\n" + header + Eml.Text("y"))).TypedMetadata.SentAt.Should().BeNull();

    [Fact]
    public async Task Encoded_subject_and_names_are_decodedAsync()
    {
        var mail = await Load.EmlAsync("From: =?utf-8?B?SsO8cmdlbg==?= <j@example.test>\r\nSubject: =?iso-8859-1?Q?Gr=FC=DFe?=\r\n =?iso-8859-1?Q?_aus_K=F6ln?=\r\n" + Eml.Text("x"));

        mail.TypedMetadata.Subject.Should().Be("Grüße aus Köln");
        mail.TypedMetadata.Sender.Should().Be(new MailParticipant("Jürgen", "j@example.test"));
    }

    [Theory]
    [InlineData("windows-1252", 1252, "Köln €")]
    [InlineData("iso-8859-1", 28591, "Köln")]
    [InlineData("shift_jis", 932, "日本語")]
    [InlineData("koi8-r", 20866, "Привет")]
    [InlineData("\"UTF-8\"", 65001, "Köln")]
    [InlineData("utf8", 65001, "Köln")]
    [InlineData("cp1252", 1252, "Köln")]
    public async Task Known_charsets_are_decodedAsync(string charset, int codePage, string text)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        byte[] file = [.. Encoding.ASCII.GetBytes($"Subject: x\r\nContent-Type: text/plain; charset={charset}\r\nContent-Transfer-Encoding: 8bit\r\n\r\n"), .. Encoding.GetEncoding(codePage).GetBytes(text)];

        (await Load.EmlAsync(file)).Content.Should().Be("x\n\n" + text);
    }

    [Theory]
    [InlineData("Köln", 65001)]
    [InlineData("Köln", 1252)]
    public async Task Undeclared_charset_is_utf8_or_else_windows_1252Async(string text, int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        byte[] file = [.. "Subject: x\r\n\r\n"u8, .. Encoding.GetEncoding(codePage).GetBytes(text)];

        (await Load.EmlAsync(file)).Content.Should().Be("x\n\n" + text);
    }

    [Theory]
    [InlineData("text/plain; charset=klingon")]
    [InlineData("text/html; charset=x-made-up")]
    [InlineData("text/plain; charset=utf-7")]
    public async Task Unknown_charset_is_a_typed_failureAsync(string type)
        => (await Load.FailureAsync(() => Load.EmlAsync("Subject: x\r\n" + Eml.Text("body", type)))).Should().Be(DocumentLoadFailureReason.UnsupportedCharset);

    [Fact]
    public async Task Encrypted_smime_gives_headers_and_subject_onlyAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.File("smime.p7m", "application/pkcs7-mime; smime-type=enveloped-data", SignedMail.Enveloped())));

        mail.Content.Should().Be("Quarterly plan");
        mail.TypedMetadata.Flags.Should().Be(MailFlags.Encrypted);
        mail.Metadata[MailMetadataKeys.Flags].Should().Be("encrypted");
        Fields.ShouldBeStandard(mail);
        mail.Skipped.Should().ContainSingle().Which.ReasonCode.Should().Be("encrypted");
    }

    [Fact]
    public async Task Encrypted_pgp_gives_headers_and_subject_onlyAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("encrypted; protocol=\"application/pgp-encrypted\"",
            Eml.Text("Version: 1", "application/pgp-encrypted"), Eml.Text("-----BEGIN PGP MESSAGE-----\r\nabc", "application/octet-stream"))));

        mail.Content.Should().Be("Quarterly plan");
        mail.TypedMetadata.Flags.Should().Be(MailFlags.Encrypted);
    }

    [Fact]
    public async Task Inline_pgp_block_is_encrypted_and_not_indexedAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Text("-----BEGIN PGP MESSAGE-----\r\n\r\nhQEMA\r\n-----END PGP MESSAGE-----")));

        mail.Content.Should().Be("Quarterly plan");
        mail.TypedMetadata.Flags.Should().Be(MailFlags.Encrypted);
    }

    [Fact]
    public async Task Signed_mail_is_read_and_flaggedAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(new SignedMail("http://127.0.0.1:9").ClearEntity()));

        mail.Content.Should().Be("Quarterly plan\n\nsigned body");
        mail.TypedMetadata.Flags.Should().Be(MailFlags.Signed);
        mail.Metadata[MailMetadataKeys.Flags].Should().Be("signed");
        mail.Skipped.Should().BeEmpty();
    }

    [Theory]
    [InlineData("; smime-type=signed-data")]
    [InlineData("")]
    public async Task Opaque_signed_mail_is_not_unwrappedAsync(string smimeType)
    {
        var mail = await Load.EmlAsync(Eml.Message(new SignedMail("http://127.0.0.1:9").OpaqueEntity(smimeType)));

        mail.Content.Should().Be("Quarterly plan");
        mail.TypedMetadata.Flags.Should().Be(MailFlags.OpaqueSigned);
        mail.Metadata[MailMetadataKeys.Flags].Should().Be("opaque-signed");
    }

    [Theory]
    [InlineData("..\\..\\x.pdf", "x.pdf")]
    [InlineData("../../etc/x.pdf", "x.pdf")]
    [InlineData("C:\\Windows\\x.pdf", "x.pdf")]
    [InlineData("in\u202Efdp.pdf", "infdp.pdf")]
    [InlineData("a\tb\u0001.pdf", "ab.pdf")]
    public async Task Hostile_names_are_reduced_to_a_clean_last_segmentAsync(string name, string expected)
    {
        var encoded = $"=?utf-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(name))}?=";
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), Eml.File(encoded, "application/pdf", [1]))));

        mail.Attachments.Should().ContainSingle().Which.Name.Should().Be(expected);
    }

    [Fact]
    public async Task Long_and_missing_names_are_handledAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"),
            Eml.File(new string('n', 400) + ".pdf", "application/octet-stream", [1]),
            "Content-Type: application/pdf\r\n\r\nx",
            Eml.File("..", "application/pdf", [1]))));

        mail.Attachments.Select(a => a.Name.Length).Should().Equal(255, "unnamed".Length, "unnamed".Length);
        mail.Attachments[1].Name.Should().Be("unnamed");
    }

    [Fact]
    public async Task Outlooks_wrapper_is_skippedAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), Eml.File("winmail.dat", "application/ms-tnef", [0x78, 0x9F, 0x3E, 0x22, 1, 2]))));

        mail.Skipped.Should().ContainSingle().Which.Should().Match<MailSkippedPart>(s => s.Name == "winmail.dat" && s.ReasonCode == "unsupported");
    }

    [Fact]
    public async Task External_body_is_skipped_as_a_referenceAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"),
            "Content-Type: message/external-body; access-type=URL; URL=\"http://127.0.0.1:9/x.pdf\"\r\n\r\nContent-Type: application/pdf\r\n\r\n")));

        mail.Skipped.Should().ContainSingle().Which.ReasonCode.Should().Be("external");
        mail.Attachments.Should().BeEmpty();
    }

    [Fact]
    public async Task Content_holds_no_character_a_database_refusesAsync()
    {
        var mail = await Load.EmlAsync("Subject: a\0b\r\n" + Eml.Html("x&#0;y&#xD800;z\u0001"));

        (mail.Content + string.Concat(mail.Metadata.Values)).Should().NotContainAny("\0", "\u0001", "\uD800");
    }

    [Fact]
    public async Task Long_body_is_cut_and_flaggedAsync()
    {
        var mail = await Load.EmlAsync("Subject: s\r\n" + Eml.Text(new string('a', 50)), new MailLoaderOptions { MaxBodyCharacters = 20 });

        mail.Content.Should().Be("s\n\n" + new string('a', 20));
        mail.TypedMetadata.Flags.Should().Be(MailFlags.Truncated);

        var html = await Load.EmlAsync("Subject: s\r\n" + Eml.Html("<p>" + new string('b', 50)), new MailLoaderOptions { MaxBodyCharacters = 20 });
        html.Content.Should().Be("s\n\n" + new string('b', 20));
        html.TypedMetadata.Flags.Should().Be(MailFlags.Truncated);
    }

    [Fact]
    public async Task Body_at_the_limit_is_not_flaggedAsync()
        => (await Load.EmlAsync("Subject: s\r\n" + Eml.Text(new string('a', 20)), new MailLoaderOptions { MaxBodyCharacters = 20 }))
            .TypedMetadata.Flags.Should().Be(MailFlags.None);

    [Fact]
    public async Task File_load_sets_uri_and_file_nameAsync()
    {
        using var folder = new TempFolder();
        var path = folder.Write("mail #1 100%.eml", Encoding.ASCII.GetBytes(Eml.Message(Eml.Text("x"))));

        var mail = (MailDocument)await Load.EmlLoader().LoadAsync(path);

        mail.Metadata["file_name"].Should().Be("mail #1 100%.eml");
        mail.SourceUri!.LocalPath.Should().Be(path);
    }

    [Fact]
    public Task Missing_file_is_an_io_error_and_not_a_load_failureAsync()
        => FluentActions.Awaiting(() => Load.EmlLoader().LoadAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".eml")))
            .Should().ThrowAsync<FileNotFoundException>();

    [Fact]
    public async Task Untyped_interface_shows_the_same_documentAsync()
    {
        IDocument document = await Load.EmlAsync(Eml.Message(Eml.Text("x")));

        document.Metadata.Should().ContainKey(MailMetadataKeys.Subject);
        ((IDocument<MailMetadata>)document).TypedMetadata!.Subject.Should().Be("Quarterly plan");
    }

    private static byte[] ReadAll(MailAttachment attachment)
    {
        using var copy = new MemoryStream();
        using var stream = attachment.OpenRead();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
