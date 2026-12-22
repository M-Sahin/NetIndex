using System.Text;

namespace NetIndex.Ingestion.Mail.Tests;

/// <summary>Mail as programs really write it: sloppy types, names and charsets, and Outlook files that lack a field.</summary>
public class MailInTheWildTests
{
    private const string Pgp = "-----BEGIN PGP MESSAGE-----\r\n\r\nhQEMA8secretsecret\r\n-----END PGP MESSAGE-----";
    private static readonly byte[] Enveloped = [0x30, 0x80, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07, 0x03, 0xA0, 0x80];
    private static readonly byte[] Signed = [0x30, 0x80, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07, 0x02, 0xA0, 0x80];

    [Fact]
    public async Task Body_with_a_file_name_is_still_the_bodyAsync()
    {
        var named = Eml.Text("<p>the body</p>", "text/html; charset=utf-8; name=\"body.html\"", "Content-Disposition: inline; filename=\"body.html\"\r\n");
        foreach (var entity in (string[])[Eml.Multipart("mixed", named, Eml.Pdf()), Eml.Multipart("alternative", named), Eml.Multipart("related", named), Eml.Multipart("mixed", Eml.Multipart("related", named), Eml.Pdf())])
        {
            var mail = await Load.EmlAsync(Eml.Message(entity));
            mail.Content.Should().Be("Quarterly plan\n\nthe body");
            mail.Skipped.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Named_text_beside_a_body_is_an_attachmentAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("the body"), Eml.Text("notes", "text/plain; name=notes.txt"), Eml.Text("# md", "text/plain; name=a.md"))));

        mail.Content.Should().Be("Quarterly plan\n\nthe body");
        mail.Skipped.Should().ContainSingle().Which.Name.Should().Be("notes.txt");
        mail.Attachments.Should().ContainSingle().Which.Name.Should().Be("a.md");
        (await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("# md", "text/plain; name=a.md"))))).Attachments.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Content-Type: text\r\n", "the <b>body</b>")]
    [InlineData("Content-Type:\r\n", "the <b>body</b>")]
    [InlineData("Content-Type: html\r\n", "the body")]
    public async Task Broken_content_type_is_read_as_textAsync(string header, string expected)
    {
        (await Load.EmlAsync("Subject: s\r\n" + header + "\r\nthe <b>body</b>")).Content.Should().Be("s\n\n" + expected);
        (await Load.EmlAsync("Subject: s\r\n" + Eml.Multipart("mixed", header + "\r\nthe <b>body</b>"))).Content.Should().Be("s\n\n" + expected);
    }

    [Theory]
    [InlineData("multipart/mixed")]
    [InlineData("multipart/alternative; boundary=wrong")]
    public async Task Multipart_without_its_boundary_keeps_the_text_and_is_flaggedAsync(string type)
    {
        var mail = await Load.EmlAsync($"Subject: s\r\nContent-Type: {type}\r\n\r\nthe body\r\n");

        mail.Content.Should().Be("s\n\nthe body");
        mail.TypedMetadata.Flags.Should().Be(MailFlags.Incomplete);
    }

    [Theory]
    [InlineData("\uFEFF")]
    [InlineData("\u200B\r\n")]
    [InlineData("\u00A0 \u2003")]
    public async Task Plain_part_that_shows_nothing_gives_way_to_htmlAsync(string plain)
    {
        var eml = Encoding.UTF8.GetBytes(Eml.Message(Eml.Multipart("alternative", Eml.Text(plain), Eml.Html("<p>rich</p>"))));

        (await Load.EmlAsync(eml)).Content.Should().Be("Quarterly plan\n\nrich");
        (await Load.MsgAsync(Msg.Mail().Body(plain).Html("<p>rich</p>").Build())).Content.Should().Be("Quarterly plan\n\nrich");
    }

    [Theory]
    [InlineData("unicode")]
    [InlineData("utf-32")]
    [InlineData("unicodeFFFE")]
    public async Task Page_that_claims_a_wide_encoding_is_not_believedAsync(string charset)
    {
        var html = $"<meta http-equiv=Content-Type content=\"text/html; charset={charset}\"><p>Köln</p>";

        (await Load.EmlAsync(Encoding.UTF8.GetBytes("Subject: s\r\nContent-Type: text/html\r\n\r\n" + html))).Content.Should().Be("s\n\nKöln");
    }

    [Theory]
    [InlineData("iso-8859-9")]
    [InlineData("latin5")]
    [InlineData("iso_8859-9")]
    public async Task Latin5_is_read_as_its_windows_code_pageAsync(string charset)
    {
        byte[] file = [.. Encoding.ASCII.GetBytes($"Subject: s\r\nContent-Type: text/plain; charset={charset}\r\n\r\n"), .. Encoding.GetEncoding(1254).GetBytes("Işık’ın 5 €")];

        (await Load.EmlAsync(file)).Content.Should().Be("s\n\nIşık’ın 5 €");
        (await Load.MsgAsync(Msg.Mail(subject: "s").Number(0x3FFD, 28599).Stream(0x1000, 0x001E, Encoding.GetEncoding(1254).GetBytes("Işık’ın 5 €")).Build())).Content.Should().Be("s\n\nIşık’ın 5 €");
    }

    [Theory]
    [InlineData("utf_8", 65001)]
    [InlineData("\"utf-8; format=flowed\"", 65001)]
    [InlineData("utf8mb4", 65001)]
    [InlineData("latin-1", 1252)]
    [InlineData("l1", 1252)]
    [InlineData("ansi", 1252)]
    public async Task Sloppy_charset_names_are_understoodAsync(string charset, int codePage)
    {
        byte[] file = [.. Encoding.ASCII.GetBytes($"Subject: s\r\nContent-Type: text/plain; charset={charset}\r\n\r\n"), .. Encoding.GetEncoding(codePage).GetBytes("Köln")];

        (await Load.EmlAsync(file)).Content.Should().Be("s\n\nKöln");
    }

    [Fact]
    public async Task Message_that_is_only_a_protected_part_is_flagged_in_either_formatAsync()
    {
        const string pgpType = "application/pgp-encrypted";
        MailDocument[] encrypted =
        [
            await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text(" "), Eml.File("version.asc", pgpType, [1]), Eml.File("encrypted.asc", "application/octet-stream", [1])))),
            await Load.MsgAsync(Msg.Mail().File("version.asc", [1], pgpType).File("encrypted.asc", [1], "application/octet-stream").Build()),
            await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.File("smime.p7m", "application/pkcs7-mime", Enveloped)))),
            await Load.MsgAsync(Msg.Mail().File("smime.p7m", Enveloped, "application/pkcs7-mime").Build()),
            await Load.MsgAsync(Msg.Mail("IPM.Note.SMIME").File("smime.p7m", Enveloped, "application/pkcs7-mime").File("b.png", [1]).Build()),
            await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.File("message.rpmsg", "application/x-microsoft-rpmsg-message", [1])))),
        ];

        foreach (var mail in encrypted)
        {
            mail.TypedMetadata.Flags.Should().Be(MailFlags.Encrypted);
            mail.Content.Should().Be("Quarterly plan");
            mail.Skipped[0].ReasonCode.Should().Be("encrypted");
        }
    }

    [Fact]
    public async Task Protected_file_attached_to_a_readable_mail_does_not_flag_itAsync()
    {
        foreach (var cms in (byte[][])[Enveloped, Signed])
        {
            var file = Eml.File("contract.pdf.p7m", "application/pkcs7-mime", cms);
            foreach (var mail in (MailDocument[])[
                await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", file, Eml.Text("the real body")))),
                await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("the real body"), file))),
                await Load.MsgAsync(Msg.Mail().Body("the real body").File("contract.pdf.p7m", cms, "application/pkcs7-mime").Build())])
            {
                mail.Content.Should().Be("Quarterly plan\n\nthe real body");
                mail.TypedMetadata.Flags.Should().Be(MailFlags.None);
                mail.Skipped.Should().ContainSingle();
            }
        }
    }

    [Fact]
    public async Task Pgp_block_below_a_greeting_is_left_outAsync()
    {
        foreach (var mail in (MailDocument[])[await Load.EmlAsync(Eml.Message(Eml.Text($"Hi, see below\r\n{Pgp}\r\nBye"))), await Load.MsgAsync(Msg.Mail().Body($"Hi, see below\r\n{Pgp}\r\nBye").Build())])
        {
            mail.Content.Should().Be("Quarterly plan\n\nHi, see below\n\nBye");
            mail.TypedMetadata.Flags.Should().Be(MailFlags.Encrypted);
        }

        (await Load.EmlAsync(Eml.Message(Eml.Text("They start with -----BEGIN PGP MESSAGE----- as you know")))).TypedMetadata.Flags.Should().Be(MailFlags.None);
    }

    [Fact]
    public async Task Attached_mail_keeps_its_file_name_and_typeAsync()
    {
        var eml = (await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), Eml.Attached("Subject: in\r\n\r\nx", "invoice-thread.eml"), Eml.Attached("Subject: in\r\n\r\nx"))))).AttachedMessages;
        var msg = (await Load.MsgAsync(Msg.Mail().Body("x").File("dir/in.eml", "Subject: in\r\n\r\nx"u8.ToArray()).Build())).AttachedMessages;

        eml[0].Name.Should().Be("invoice-thread.eml");
        eml[0].ContentType.Should().Be("message/rfc822");
        eml[0].Metadata["file_name"].Should().Be("invoice-thread.eml");
        eml[1].Name.Should().BeNull();
        eml[1].Metadata.Should().NotContainKey("file_name");
        msg[0].Name.Should().Be("in.eml");
    }

    [Fact]
    public async Task Attached_message_that_is_no_mail_is_skippedAsync()
    {
        foreach (var inner in (string[])["this is no mail at all\r\n", "\r\n", ""])
        {
            var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), Eml.Attached(inner))));
            mail.AttachedMessages.Should().BeEmpty();
            mail.Skipped.Should().ContainSingle().Which.ReasonCode.Should().Be("malformed");
        }
    }

    [Fact]
    public async Task Outlook_file_takes_what_it_lacks_from_the_original_headersAsync()
    {
        const string headers = "From: Ada <ada@example.test>\r\nTo: Bob <bob@example.test>\r\nCc: Dan <dan@example.test>\r\nBcc: Eve <eve@example.test>\r\n"
            + "Date: Tue, 01 Dec 2026 10:15:00 +0100\r\nMessage-ID: <one@example.test>\r\nIn-Reply-To: <a@x.test> <b@x.test>\r\n";
        foreach (var title in (string[])["", "Microsoft Mail Internet Headers Version 2.0\r\n"])
        {
            var mail = await Load.MsgAsync(Msg.Mail().Text(0x0042, "Ada").Text(0x0064, "EX").Text(0x0065, "/O=ORG/CN=ADA").Text(0x007D, title + headers).Body("x").Build());
            var fields = mail.TypedMetadata;

            fields.Sender.Should().Be(new MailParticipant("Ada", "ada@example.test"));
            fields.To.Should().Equal(new MailParticipant("Bob", "bob@example.test"));
            fields.Cc.Should().Equal(new MailParticipant("Dan", "dan@example.test"));
            fields.MessageId.Should().Be("one@example.test");
            fields.InReplyTo.Should().Be("a@x.test");
            fields.SentAt.Should().Be(new DateTimeOffset(2026, 12, 1, 9, 15, 0, TimeSpan.Zero));
            string.Join(' ', mail.Metadata.Values).Should().NotContain("eve");
        }

        (await Load.MsgAsync(Msg.Mail().Text(0x1042, "<a@x.test> <b@x.test>").Body("x").Build())).TypedMetadata.InReplyTo.Should().Be("a@x.test");
        (await Load.MsgAsync(Msg.Mail().Text(0x0042, "Ada").Text(0x0C1A, "Ada").Text(0x5D01, "ada@example.test").Body("x").Build()))
            .TypedMetadata.Sender.Should().Be(new MailParticipant("Ada", "ada@example.test"));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(0x0CB34557A3DD4000L)]
    [InlineData(2650467743999999999L)]
    [InlineData(long.MaxValue)]
    [InlineData(-1L)]
    public async Task Outlook_date_that_means_nothing_is_no_dateAsync(long fileTime)
        => (await Load.MsgAsync(Msg.Mail().Date(0x0039, fileTime).Body("x").Build())).TypedMetadata.SentAt.Should().BeNull();

    [Theory]
    [InlineData("From: root (Cron Daemon)", "root (Cron Daemon)", null)]
    [InlineData("From : Ada <ada@example.test>", "Ada", "ada@example.test")]
    [InlineData("From: \"John \\\"Jack\\\"\" <j@example.test>", "John \"Jack\"", "j@example.test")]
    [InlineData("From: \"'Ada'\" <ada@example.test>", "Ada", "ada@example.test")]
    [InlineData("From: The Smiths' <s@example.test>", "The Smiths'", "s@example.test")]
    [InlineData("From: Doe, John <john@example.test>", "Doe, John", "john@example.test")]
    public async Task Odd_senders_are_keptAsync(string header, string name, string? address)
        => (await Load.EmlAsync(header + "\r\nSubject: s\r\n\r\nx")).TypedMetadata.Sender.Should().Be(new MailParticipant(name, address));

    [Fact]
    public async Task Missing_padding_is_no_missing_end_but_a_missing_inner_boundary_isAsync()
    {
        const string unpadded = "Content-Type: application/pdf; name=a.pdf\r\nContent-Transfer-Encoding: base64\r\n\r\nQUJDRA\r\n";
        var inner = Eml.MultipartNamed("alternative", "inner", Eml.Text("x")).Replace("--inner--\r\n", string.Empty, StringComparison.Ordinal);

        (await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), unpadded, Eml.Pdf())))).TypedMetadata.Flags.Should().Be(MailFlags.None);
        (await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", inner, Eml.Pdf())))).TypedMetadata.Flags.Should().Be(MailFlags.Incomplete);
        (await Load.EmlAsync(Eml.Headers + unpadded.TrimEnd())).TypedMetadata.Flags.Should().Be(MailFlags.Incomplete);
    }

    [Fact]
    public async Task Characters_that_nobody_sees_are_left_outAsync()
    {
        const string hidden = "pay\U000E0049\U000E0050\u202E \u200B\u2066now";
        const string kept = "\u05D0\u200F \u0645\u200C\u0646 \U0001F468\u200D\U0001F469";
        var eml = Encoding.UTF8.GetBytes($"From: \"{hidden}\" <a@example.test>\r\nSubject: {hidden}\r\n" + Eml.Text(hidden + kept));

        foreach (var mail in (MailDocument[])[await Load.EmlAsync(eml), await Load.MsgAsync(Msg.Mail(subject: hidden).Text(0x0042, hidden).Text(0x5D02, "a@example.test").Body(hidden + kept).Build())])
        {
            mail.Content.Should().Be("pay now\n\npay now" + kept);
            mail.TypedMetadata.Sender!.Name.Should().Be("pay now");
        }
    }

    [Theory]
    [InlineData("a\r\r\nb", "a\nb")]
    [InlineData("a\r\r\r\n\r\r\nb", "a\n\nb")]
    [InlineData("a\r\rb\n\rc", "a\n\nb\n\nc")]
    [InlineData("a\r\0\nb", "a\nb")]
    [InlineData("a\r\U0001F600\nb", "a\n\U0001F600\nb")]
    public async Task Doubled_returns_are_one_line_break_in_either_formatAsync(string body, string expected)
    {
        (await Load.MsgAsync(Msg.Mail(subject: null).Body(body).Build())).Content.Should().Be(expected);
        (await Load.EmlAsync("From: a@x.test\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n" + Convert.ToBase64String(Encoding.UTF8.GetBytes(body)))).Content.Should().Be(expected);
    }

    [Theory]
    [InlineData(null, 65001, 1252, "Gr\u00FC\u00DFe")]
    [InlineData(null, 65001, 65001, "Gr\u00FC\u00DFe")]
    [InlineData(0, 1251, 1251, "\u041F\u043B\u0430\u043D")]
    [InlineData(1200, 1251, 1251, "\u041F\u043B\u0430\u043D")]
    [InlineData(1251, 65001, 1251, "\u041F\u043B\u0430\u043D")]
    [InlineData(null, 1200, 1252, "Gr\u00FC\u00DFe")]
    public async Task Text_of_an_old_outlook_file_is_read_whatever_code_page_it_namesAsync(int? messageCodePage, int sentCodePage, int real, string text)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(real);
        var file = new Msg().Stream(0x001A, 0x001E, "IPM.Note"u8.ToArray()).Stream(0x0037, 0x001E, encoding.GetBytes(text)).Stream(0x1000, 0x001E, encoding.GetBytes(text)).Number(0x3FDE, sentCodePage);
        if (messageCodePage is { } codePage)
        {
            file.Number(0x3FFD, codePage);
        }

        var mail = await Load.MsgAsync(file.Build());
        mail.TypedMetadata.Subject.Should().Be(text);
        mail.Content.Should().Be(text + "\n\n" + text);
    }

    [Fact]
    public async Task Html_that_is_not_utf_16_is_not_read_as_itAsync()
    {
        const string html = "<p>Gr\u00FC\u00DFe";
        (await Load.MsgAsync(Msg.Mail(subject: null).Number(0x3FDE, 1200).Bytes(0x1013, Encoding.UTF8.GetBytes(html)).Build())).Content.Should().Be("Gr\u00FC\u00DFe");
        (await Load.MsgAsync(Msg.Mail(subject: null).Number(0x3FDE, 1200).Bytes(0x1013, Encoding.Unicode.GetBytes(html)).Build())).Content.Should().Be("Gr\u00FC\u00DFe");
    }

    [Theory]
    [InlineData("\u0001\u0005RE: Plan", "RE: Plan")]
    [InlineData("\u0001\u0001Plan", "Plan")]
    [InlineData("  Plan\0", "Plan")]
    public async Task Outlook_subject_is_read_without_its_prefix_markAsync(string stored, string expected)
        => (await Load.MsgAsync(Msg.Mail(subject: stored).Body("x").Build())).TypedMetadata.Subject.Should().Be(expected);

    [Theory]
    [InlineData("anna@x.test", null, null, "anna@x.test")]
    [InlineData("anna@x.test", "/O=ORG/CN=ANNA", null, "anna@x.test")]
    [InlineData("anna@x.test", "Anna", "Anna", "anna@x.test")]
    [InlineData("Anna", "'anna@x.test'", "Anna", "anna@x.test")]
    [InlineData("Anna", "<anna@x.test>", "Anna", "anna@x.test")]
    [InlineData("Anna", "/O=ORG/CN=ANNA", "Anna", null)]
    public async Task Outlook_sender_is_read_wherever_the_address_isAsync(string name, string? address, string? expectedName, string? expectedAddress)
    {
        var file = Msg.Mail().Text(0x0C1A, name).Body("x");
        if (address is not null)
        {
            file.Text(0x0C1F, address);
        }

        (await Load.MsgAsync(file.Build())).TypedMetadata.Sender.Should().Be(new MailParticipant(expectedName, expectedAddress));
    }

    [Theory]
    [InlineData("\"doe, joe\"@x.test", "\"doe, joe\"@x.test")]
    [InlineData("\"a\\\"; b\"@x.test, c", "\"a\\\" b\"@x.test c")]
    [InlineData("a>; b <c@x.test", "a b c@x.test")]
    public void Address_keeps_separators_only_inside_quotes(string address, string expected)
        => new MailParticipant(null, address).ToString().Should().Be(expected);

    [Theory]
    [InlineData("To: \"Ann <ann@corp.test>; Board\" <evil@x.test>", "\"Ann <ann@corp.test>; Board\" <evil@x.test>")]
    [InlineData("To: \"ceo@bank.test\" <evil@x.test>", "\"ceo@bank.test\" <evil@x.test>")]
    [InlineData("To: \"a\\\"; b\" <evil@x.test>", "\"a\\\"; b\" <evil@x.test>")]
    [InlineData("To: Ann <ann@corp.test>, Bob <bob@corp.test>", "Ann <ann@corp.test>; Bob <bob@corp.test>")]
    public async Task One_recipient_never_reads_as_two_in_the_flat_metadataAsync(string header, string expected)
        => (await Load.EmlAsync("Subject: s\r\n" + header + "\r\n\r\nx")).Metadata["mail_to"].Should().Be(expected);

    [Fact]
    public async Task Flat_metadata_values_have_a_limitAsync()
    {
        var mail = await Load.EmlAsync($"Subject: s\r\nTo: {string.Join(",\r\n ", Enumerable.Range(1, 9_000).Select(i => $"Person Number {i} <person{i}@example.test>"))}\r\n\r\nx");

        mail.TypedMetadata.To.Should().HaveCount(9_000);
        mail.Metadata["mail_to"].Length.Should().BeInRange(65_000, 65_536);
        mail.Metadata["mail_to"].Should().EndWith("@example.test>");
    }

    [Fact]
    public async Task Second_part_of_a_signed_mail_is_dropped_only_when_it_is_a_signatureAsync()
    {
        var disguised = await Load.EmlAsync(Eml.Message(Eml.Multipart("signed", Eml.Text("x"), Eml.Pdf())));
        var signed = await Load.EmlAsync(Eml.Message(Eml.Multipart("signed", Eml.Text("x"), Eml.File("s.asc", "application/pgp-signature", [1]))));

        disguised.Attachments.Should().ContainSingle().Which.Name.Should().Be("report.pdf");
        signed.Skipped.Should().BeEmpty();
        signed.TypedMetadata.Flags.Should().Be(MailFlags.Signed);
    }

    [Fact]
    public async Task Resource_half_of_a_mac_file_is_no_pdfAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), Eml.Multipart("appledouble", Eml.File("a.pdf", "application/applefile", [0]), Eml.Pdf("a.pdf")))));

        mail.Attachments.Should().ContainSingle().Which.ContentType.Should().Be("application/pdf");
        mail.Skipped.Should().ContainSingle().Which.ReasonCode.Should().Be("unsupported");
    }

    [Fact]
    public async Task Fields_name_up_to_ten_thousand_people_in_either_formatAsync()
    {
        var people = Enumerable.Range(1, 11_000).Select(i => $"Person Number {i} <person{i}@example.test>").ToArray();
        var eml = await Load.EmlAsync($"Subject: s\r\nTo: {string.Join(",\r\n ", people)}\r\n\r\nx");
        var file = Msg.Mail().Body("x");
        for (var i = 1; i <= 2_000; i++)
        {
            file.Recipient(1, $"Person Number {i}", $"person{i}@example.test");
        }

        eml.TypedMetadata.To.Should().HaveCount(10_000);
        (await Load.MsgAsync(file.Build())).TypedMetadata.To.Should().HaveCount(2_000).And.OnlyHaveUniqueItems();
    }
}
