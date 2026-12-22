namespace NetIndex.Ingestion.Mail.Tests.Support;

/// <summary>What both formats must read from <see cref="Eml.Headers"/> and <see cref="Msg.Standard"/>.</summary>
internal static class Fields
{
    public static void ShouldBeStandard(MailDocument mail)
    {
        var typed = mail.TypedMetadata;
        typed.Subject.Should().Be("Quarterly plan");
        typed.Sender.Should().Be(new MailParticipant("Ada Example", "ada@example.test"));
        typed.To.Should().Equal(new MailParticipant("Bob Example", "bob@example.test"), new MailParticipant(null, "carol@example.test"));
        typed.Cc.Should().Equal(new MailParticipant("Dan Example", "dan@example.test"));
        typed.SentAt.Should().Be(new DateTimeOffset(2026, 12, 1, 9, 15, 0, TimeSpan.Zero));
        typed.MessageId.Should().Be("one@example.test");
        typed.InReplyTo.Should().Be("zero@example.test");

        mail.Metadata.Should().Contain(new Dictionary<string, string>
        {
            ["mail_subject"] = "Quarterly plan",
            ["mail_from"] = "Ada Example <ada@example.test>",
            ["mail_to"] = "Bob Example <bob@example.test>; carol@example.test",
            ["mail_cc"] = "Dan Example <dan@example.test>",
            ["mail_sent_at"] = "2026-12-01T09:15:00Z",
            ["mail_message_id"] = "one@example.test",
            ["mail_in_reply_to"] = "zero@example.test",
        });
    }
}
