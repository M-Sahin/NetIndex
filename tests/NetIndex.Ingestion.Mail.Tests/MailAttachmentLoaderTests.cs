using Microsoft.Extensions.DependencyInjection;
using NetIndex.Ingestion.Docx;
using NetIndex.Ingestion.Markdown;
using NetIndex.Ingestion.Pdf;
using NSubstitute;

namespace NetIndex.Ingestion.Mail.Tests;

public class MailAttachmentLoaderTests
{
    [Fact]
    public async Task Yields_the_message_then_each_attachment_with_its_originAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("see attached"),
            Eml.File("plan.pdf", "application/pdf", Load.Resource("sample.pdf")),
            Eml.File("photo.jpg", "image/jpeg", [1]),
            Eml.File("plan.docx", "application/octet-stream", Load.Resource("sample.docx")),
            Eml.File("notes.md", "text/markdown", "# Notes\n\nmark"u8.ToArray()))));

        var results = await RunAsync(Services(b => b.UseMailDocumentLoaders().UsePdfDocumentLoader().UseWordDocumentLoader().UseMarkdownDocumentLoader()), mail);

        results[0].Document.Should().BeSameAs(mail);
        var attachments = results.Select(r => r.Document).OfType<MailAttachmentDocument>().ToList();
        attachments.Select(a => a.Attachment.Place).Should().Equal("1", "3", "4");
        attachments.Should().AllSatisfy(document =>
        {
            document.Content.Should().NotBeNullOrWhiteSpace();
            document.ParentDocumentId.Should().Be(mail.Id);
            document.ParentMessageId.Should().Be("one@example.test");
            document.Metadata.Should().Contain(MailMetadataKeys.ParentDocumentId, mail.Id)
                .And.Contain(MailMetadataKeys.ParentMessageId, "one@example.test")
                .And.Contain(MailMetadataKeys.Place, document.Attachment.Place).And.Contain("file_name", document.Attachment.Name);
        });
        attachments[0].Metadata.Should().ContainKey("page_count");
        attachments.Select(a => a.Id).Should().OnlyHaveUniqueItems().And.NotContain(mail.Id);
        results.Where(r => r.Skipped is not null).Select(r => (r.Skipped!.Name, r.Skipped.ReasonCode)).Should().Equal(("photo.jpg", "unsupported"));
    }

    [Fact]
    public async Task Attachment_without_a_registered_loader_is_listedAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), Eml.Pdf())));

        var results = await RunAsync(Services(b => b.UseMailDocumentLoaders()), mail);

        results.Should().HaveCount(2);
        results[1].Skipped.Should().Match<MailSkippedPart>(s => s.Name == "report.pdf" && s.Place == "1" && s.ReasonCode == "no-loader");
    }

    [Fact]
    public async Task Attachment_that_fails_to_load_is_listed_and_the_rest_goes_onAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), Eml.Pdf("bad.pdf"), Eml.File("ok.md", "text/markdown", "fine"u8.ToArray()))));

        var results = await RunAsync(Services(b => b.UsePdfDocumentLoader().UseMarkdownDocumentLoader().UseMailDocumentLoaders()), mail);

        results[1].Skipped.Should().Match<MailSkippedPart>(s => s.Name == "bad.pdf" && s.ReasonCode == "load-failed" && !string.IsNullOrEmpty(s.Detail));
        results[2].Document!.Content.Should().Contain("fine");
    }

    [Fact]
    public async Task Attachment_that_unpacks_to_too_much_is_listed_as_too_largeAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"),
            Eml.File("plan.pdf", "application/pdf", Load.Resource("sample.pdf")),
            Eml.File("plan.docx", "application/octet-stream", Load.Resource("sample.docx")),
            Eml.File("ok.md", "text/markdown", "fine"u8.ToArray()))));

        var results = await RunAsync(
            Services(b => b.UsePdfDocumentLoader(o => o.MaxTextCharacters = 1).UseWordDocumentLoader(o => o.MaxTextCharacters = 1)
                .UseMarkdownDocumentLoader().UseMailDocumentLoaders()),
            mail);

        results.Where(r => r.Skipped is not null).Select(r => (r.Skipped!.Name, r.Skipped.ReasonCode, r.Skipped.Detail)).Should().Equal(
            ("plan.pdf", "too-large", nameof(NetIndexDocumentLoadException)), ("plan.docx", "too-large", nameof(NetIndexDocumentLoadException)));
        results[3].Document!.Content.Should().Contain("fine");
    }

    [Fact]
    public async Task Without_a_message_id_the_parent_document_id_remainsAsync()
    {
        var mail = await Load.EmlAsync("Subject: x\r\n" + Eml.Multipart("mixed", Eml.Text("x"), Eml.File("ok.md", "text/markdown", "fine"u8.ToArray())));

        var results = await RunAsync(Services(b => b.UseMarkdownDocumentLoader().UseMailDocumentLoaders()), mail);

        var document = results[1].Document.Should().BeOfType<MailAttachmentDocument>().Subject;
        document.ParentMessageId.Should().BeNull();
        document.Metadata.Should().NotContainKey(MailMetadataKeys.ParentMessageId).And.Contain(MailMetadataKeys.ParentDocumentId, mail.Id);
    }

    [Fact]
    public async Task Attached_messages_come_out_as_read_and_are_not_loaded_againAsync()
    {
        var mail = await Load.EmlAsync(Eml.Nested(7));

        var results = await RunAsync(Services(b => b.UseMailDocumentLoaders()), mail);

        results.Select(r => r.Document?.Content.Split('\n')[0]).Where(s => s is not null).Should().Equal("level 1", "level 2", "level 3", "level 4", "level 5");
        results.Last().Skipped!.ReasonCode.Should().Be("too-deep");
        results[1].Document.Should().BeSameAs(mail.AttachedMessages[0]);
    }

    [Fact]
    public async Task Cancellation_is_not_turned_into_a_failureAsync()
    {
        var mail = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), Eml.Pdf())));
        using var source = new CancellationTokenSource();
        var pdf = Substitute.For<IDocumentLoader<PdfFormat>>();
        pdf.LoadAsync(Arg.Any<Stream>(), Arg.Any<CancellationToken>()).Returns<Task<IDocument>>(async _ =>
        {
            await source.CancelAsync();
            throw new OperationCanceledException(source.Token);
        });

        await FluentActions.Awaiting(async () =>
        {
            await foreach (var _ in new MailAttachmentLoader(pdf).LoadAsync(mail, source.Token))
            {
            }
        }).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Registration_adds_both_loaders_and_applies_options()
    {
        var services = Services(b => b.UseMailDocumentLoaders(o => o.MaxAttachments = 3));

        services.GetRequiredService<IDocumentLoader<EmlFormat>>().Should().BeOfType<EmlDocumentLoader>();
        services.GetRequiredService<IDocumentLoader<MsgFormat>>().Should().BeOfType<MsgDocumentLoader>();
        services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MailLoaderOptions>>().Value.MaxAttachments.Should().Be(3);
    }

    [Fact]
    public void Option_out_of_range_fails_at_construction()
    {
        foreach (var options in (MailLoaderOptions[])[new() { MaxFileSizeBytes = 0 }, new() { MaxMessageDepth = 0 }, new() { MaxMessageDepth = 21 },
            new() { MaxMimeDepth = 201 }, new() { MaxAttachments = -1 }, new() { MaxAttachmentSizeBytes = -1 }, new() { MaxBodyCharacters = -1 }])
        {
            FluentActions.Invoking(() => Load.EmlLoader(options)).Should().Throw<NetIndexConfigurationException>();
            FluentActions.Invoking(() => Load.MsgLoader(options)).Should().Throw<NetIndexConfigurationException>();
        }
    }

    private static ServiceProvider Services(Action<INetIndexBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddOptions();
        var builder = Substitute.For<INetIndexBuilder>();
        builder.Services.Returns(services);
        configure(builder);
        return services.BuildServiceProvider();
    }

    private static async Task<List<MailLoadResult>> RunAsync(ServiceProvider services, MailDocument mail)
    {
        await using (services)
        {
            return await Load.WithinAsync(async () =>
            {
                var results = new List<MailLoadResult>();
                await foreach (var result in services.GetRequiredService<MailAttachmentLoader>().LoadAsync(mail))
                {
                    results.Add(result);
                }

                return results;
            });
        }
    }
}
