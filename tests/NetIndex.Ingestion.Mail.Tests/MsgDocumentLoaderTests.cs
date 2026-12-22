using System.Text;

namespace NetIndex.Ingestion.Mail.Tests;

public class MsgDocumentLoaderTests
{
    [Fact]
    public async Task Plain_body_gives_the_same_result_as_the_emlAsync()
    {
        var msg = await Load.MsgAsync(Msg.Standard().Body("Hello Bob,\r\n\r\nthe plan is ready.\r\n").Build());
        var eml = await Load.EmlAsync(Eml.Message(Eml.Text("Hello Bob,\r\n\r\nthe plan is ready.")));

        Fields.ShouldBeStandard(msg);
        msg.Content.Should().Be(eml.Content);
        msg.Metadata.Should().BeEquivalentTo(eml.Metadata);
        msg.TypedMetadata.Flags.Should().Be(MailFlags.None);
    }

    [Fact]
    public async Task Html_body_gives_the_same_result_as_the_emlAsync()
    {
        const string html = "<html><head><style>p{}</style></head><body><p>Größe <b>42</b></p><p>Second</p></body></html>";
        var msg = await Load.MsgAsync(Msg.Standard().Html(html).Build());

        msg.Content.Should().Be("Quarterly plan\n\nGröße 42\n\nSecond");
        msg.Content.Should().Be((await Load.EmlAsync(Encoding.UTF8.GetBytes(Eml.Message(Eml.Html(html))))).Content);
    }

    [Theory]
    [InlineData(@"{\rtf1\ansi\ansicpg1252 Hello \b w\'f6rld\b0\par next \u8364?}", "Hello wörld\n\nnext €")]
    [InlineData(@"{\rtf1\ansi\ansicpg1252\fromhtml1 {\*\htmltag64 <p>}\htmlrtf {\htmlrtf0 Hello w\'f6rld{\*\htmltag72 </p>}\htmlrtf\par}\htmlrtf0}", "Hello wörld")]
    public async Task Rtf_body_is_reduced_to_textAsync(string rtf, string expected)
        => (await Load.MsgAsync(Msg.Mail(subject: "s").Rtf(rtf).Build())).Content.Replace("\n\n", "\n", StringComparison.Ordinal)
            .Should().Be("s\n" + expected.Replace("\n\n", "\n", StringComparison.Ordinal));

    [Fact]
    public async Task Compressed_rtf_is_readAsync()
    {
        // The example of MS-OXRTFCP 3.1.1: "{\rtf1\ansi\ansicpg1252\pard hello world}\r\n".
        var compressed = Convert.FromHexString("2D0000002B0000004C5A4675F1C5C7A703000A007263706731323542320AF32068656C090020627705B06C647D0A800FA0");
        (await Load.MsgAsync(Msg.Mail(subject: "s").Bytes(0x1009, compressed).Build())).Content.Should().Be("s\n\nhello world");
    }

    [Fact]
    public async Task Plain_wins_over_html_and_html_over_rtfAsync()
    {
        (await Load.MsgAsync(Msg.Mail(subject: "s").Body("plain").Html("<p>html").Rtf(@"{\rtf1 rtf}").Build())).Content.Should().Be("s\n\nplain");
        (await Load.MsgAsync(Msg.Mail(subject: "s").Body(" \r\n").Html("<p>html").Rtf(@"{\rtf1 rtf}").Build())).Content.Should().Be("s\n\nhtml");
    }

    [Fact]
    public async Task Eight_bit_strings_use_the_message_code_pageAsync()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cyrillic = Encoding.GetEncoding(1251);
        var mail = await Load.MsgAsync(Msg.Mail(subject: null).Number(0x3FFD, 1251).Number(0x3FDE, 1251)
            .Stream(0x0037, 0x001E, cyrillic.GetBytes("Привет")).Stream(0x1000, 0x001E, cyrillic.GetBytes("Как дела")).Build());

        mail.Content.Should().Be("Привет\n\nКак дела");
    }

    [Fact]
    public async Task Unknown_code_page_of_the_body_is_a_typed_failureAsync()
    {
        (await Load.FailureAsync(() => Load.MsgAsync(Msg.Mail().Html("<p>x", codePage: 12345).Build()))).Should().Be(DocumentLoadFailureReason.UnsupportedCharset);
        (await Load.FailureAsync(() => Load.MsgAsync(Msg.Mail().Number(0x3FDE, 12345).Stream(0x1000, 0x001E, [65, 200]).Build())))
            .Should().Be(DocumentLoadFailureReason.UnsupportedCharset);
    }

    [Fact]
    public async Task Bcc_is_read_nowhereAsync()
    {
        var mail = await Load.MsgAsync(Msg.Standard().Text(0x0E02, "Secret Person")
            .Text(0x007D, "Bcc: secret@example.test\r\nSubject: x\r\n\r\n").Body("x").Build());

        (mail.Content + string.Join("|", mail.Metadata.Values) + mail.TypedMetadata + string.Join("|", mail.TypedMetadata.To) + string.Join("|", mail.TypedMetadata.Cc))
            .Should().NotContain("ecret");
    }

    [Fact]
    public async Task Ids_and_date_fall_back_to_the_transport_headersAsync()
    {
        var mail = await Load.MsgAsync(Msg.Mail().Text(0x007D,
            "Message-ID: <h1@example.test>\r\nIn-Reply-To: <h0@example.test>\r\nDate: Tue, 01 Dec 2026 10:15:00 +0100\r\n\r\n").Body("x").Build());

        mail.TypedMetadata.MessageId.Should().Be("h1@example.test");
        mail.TypedMetadata.InReplyTo.Should().Be("h0@example.test");
        mail.TypedMetadata.SentAt.Should().Be(new DateTimeOffset(2026, 12, 1, 9, 15, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task Missing_fields_are_nullAsync()
    {
        var mail = await Load.MsgAsync(Msg.Mail(subject: "s").Body("x").Build());

        mail.TypedMetadata.Should().BeEquivalentTo(new MailMetadata { Subject = "s" });
        mail.Metadata.Keys.Should().Equal(MailMetadataKeys.Subject);
    }

    [Fact]
    public async Task Attachments_match_those_of_the_emlAsync()
    {
        var mail = await Load.MsgAsync(Msg.Standard().Body("see attached").File("plan.pdf", [1, 2, 3], "application/pdf").File("plan.docx", [4, 5])
            .File("photo.jpg", [6], "image/jpeg").File("all.zip", [7]).Build());

        mail.Attachments.Select(a => (a.Place, a.Name, a.Format, a.Size)).Should().Equal(
            ("1", "plan.pdf", MailAttachmentFormat.Pdf, 3), ("2", "plan.docx", MailAttachmentFormat.Docx, 2));
        using var stream = mail.Attachments[0].OpenRead();
        stream.ReadByte().Should().Be(1);
        mail.Skipped.Select(s => (s.Place, s.Name, s.ReasonCode)).Should().Equal(("3", "photo.jpg", "unsupported"), ("4", "all.zip", "unsupported"));
    }

    [Fact]
    public async Task Pictures_of_the_body_are_counted_not_listedAsync()
    {
        var mail = await Load.MsgAsync(Msg.Mail().Html("<p>x<img src=\"cid:logo@1\">")
            .File("logo.png", [1], "image/png", a => a.Text(0x3712, "logo@1"))
            .File("other.png", [1], "image/png", a => a.Text(0x3712, "unused@1"))
            .File("hidden.png", [1], "image/png", a => a.Flag(0x7FFE)).File("real.pdf", [1]).Build());

        mail.InlineImageCount.Should().Be(2);
        mail.Skipped.Should().ContainSingle().Which.Name.Should().Be("other.png");
        mail.Attachments.Should().ContainSingle().Which.Place.Should().Be("2");
    }

    [Fact]
    public async Task Attached_message_is_a_nested_documentAsync()
    {
        var inner = Msg.Mail(subject: "Inner").Text(0x1035, "<inner@example.test>").Body("inner body").File("in.pdf", [1, 2]);
        var mail = await Load.MsgAsync(Msg.Standard().Body("outer").File("a.pdf", [1]).File("b.zip", [1]).Attached(inner, "Inner").Build());

        var nested = mail.AttachedMessages.Should().ContainSingle().Subject;
        nested.Place.Should().Be("3");
        nested.Content.Should().Be("Inner\n\ninner body");
        nested.TypedMetadata.MessageId.Should().Be("inner@example.test");
        nested.Metadata.Should().Contain(MailMetadataKeys.ParentMessageId, "one@example.test");
        nested.Attachments.Should().ContainSingle().Which.Place.Should().Be("3/1");
        using var stream = nested.Attachments[0].OpenRead();
        stream.Length.Should().Be(2);
    }

    [Fact]
    public async Task Eml_and_msg_files_attached_to_a_msg_are_nested_documentsAsync()
    {
        var mail = await Load.MsgAsync(Msg.Mail().Body("outer")
            .File("in.eml", Encoding.ASCII.GetBytes("Subject: E\r\n" + Eml.Text("eml body"))).File("in.msg", Msg.Mail(subject: "M").Body("msg body").Build()).Build());

        mail.AttachedMessages.Select(m => (m.Place, m.Content)).Should().Equal(("1", "E\n\neml body"), ("2", "M\n\nmsg body"));
    }

    [Fact]
    public async Task Attachments_by_reference_and_ole_objects_are_skippedAsync()
    {
        var mail = await Load.MsgAsync(Msg.Mail().Body("x")
            .Attach(new Msg().Number(0x3705, 2).Text(0x3707, "net.pdf").Text(0x3708, @"\\127.0.0.1\share\net.pdf"))
            .Attach(new Msg().Number(0x3705, 7).Text(0x3707, "cloud.docx"))
            .Attach(new Msg().Number(0x3705, 6).Text(0x3707, "chart")).Build());

        mail.Skipped.Select(s => (s.Name, s.ReasonCode)).Should().Equal(("net.pdf", "external"), ("cloud.docx", "external"), ("chart", "unsupported"));
    }

    [Theory]
    [InlineData("IPM.Appointment")]
    [InlineData("IPM.Contact")]
    [InlineData("IPM.Task")]
    [InlineData("IPM.Schedule.Meeting.Request")]
    [InlineData("IPM.StickyNote")]
    public async Task Item_that_is_not_a_mail_is_unsupported_contentAsync(string messageClass)
        => (await Load.FailureAsync(() => Load.MsgAsync(Msg.Mail(messageClass).Body("x").Build()))).Should().Be(DocumentLoadFailureReason.UnsupportedContent);

    [Theory]
    [InlineData("IPM.Note")]
    [InlineData("ipm.note")]
    [InlineData("IPM.Note.Custom.Form")]
    [InlineData("REPORT.IPM.Note.NDR")]
    [InlineData(null)]
    public async Task Mail_classes_are_readAsync(string? messageClass)
        => (await Load.MsgAsync(Msg.Mail(messageClass, "s").Body("x").Build())).Content.Should().Be("s\n\nx");

    [Fact]
    public async Task Calendar_item_attached_to_a_mail_is_skippedAsync()
        => (await Load.MsgAsync(Msg.Mail().Body("x").Attached(Msg.Mail("IPM.Appointment", "Meeting"), "Meeting").Build()))
            .Skipped.Should().ContainSingle().Which.Should().Match<MailSkippedPart>(s => s.Name == "Meeting" && s.ReasonCode == "unsupported");

    [Fact]
    public async Task Clear_signed_message_is_read_and_flagged_with_its_attachmentsAsync()
    {
        var entity = "Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; boundary=s\r\n\r\n--s\r\n"
            + Eml.Multipart("mixed", Eml.Text("signed body"), Eml.Pdf("in.pdf")) + "\r\n--s\r\n" + Eml.File("smime.p7s", "application/pkcs7-signature", [1]) + "--s--\r\n";
        var mail = await Load.MsgAsync(Msg.Standard("IPM.Note.SMIME.MultipartSigned").File("smime.p7m", Encoding.ASCII.GetBytes(entity)).Build());

        mail.Content.Should().Be("Quarterly plan\n\nsigned body");
        mail.TypedMetadata.Flags.Should().Be(MailFlags.Signed);
        mail.Attachments.Should().ContainSingle().Which.Place.Should().Be("1");
        Fields.ShouldBeStandard(mail);
    }

    [Fact]
    public async Task Opaque_signed_and_encrypted_messages_are_not_openedAsync()
    {
        var opaque = await Load.MsgAsync(new SignedMail("http://127.0.0.1:9").OpaqueMsg().Build());
        opaque.Content.Should().Be("Quarterly plan");
        opaque.TypedMetadata.Flags.Should().Be(MailFlags.OpaqueSigned);

        var encrypted = await Load.MsgAsync(Msg.Standard("IPM.Note.SMIME").File("smime.p7m", SignedMail.Enveloped()).Build());
        encrypted.Content.Should().Be("Quarterly plan");
        encrypted.TypedMetadata.Flags.Should().Be(MailFlags.Encrypted);
        Fields.ShouldBeStandard(encrypted);
    }

    [Fact]
    public async Task Long_body_is_cut_and_flaggedAsync()
    {
        var options = new MailLoaderOptions { MaxBodyCharacters = 20 };
        foreach (var msg in (Msg[])[Msg.Mail(subject: "s").Body(new string('a', 50)), Msg.Mail(subject: "s").Html("<p>" + new string('a', 50)),
            Msg.Mail(subject: "s").Rtf(@"{\rtf1 " + new string('a', 50) + "}")])
        {
            var mail = await Load.MsgAsync(msg.Build(), options);
            mail.Content.Should().Be("s\n\n" + new string('a', 20));
            mail.TypedMetadata.Flags.Should().Be(MailFlags.Truncated);
        }
    }

    [Fact]
    public async Task Many_recipients_are_all_readAsync()
    {
        var msg = Msg.Mail().Body("x");
        for (var i = 0; i < 300; i++)
        {
            msg.Recipient(1, null, $"r{i}@example.test");
        }

        (await Load.MsgAsync(msg.Build())).TypedMetadata.To.Should().HaveCount(300);
    }
}
