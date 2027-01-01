using System.Text;
using NetIndex.Ingestion.Mail.Internal;

namespace NetIndex.Ingestion.Mail.Tests;

/// <summary>Files made to crash, hang or flood a reader. Every load has its own time limit (<see cref="Load.Limit"/>).</summary>
public class HostileMailTests
{
    [Fact]
    public async Task Sixth_level_of_messages_is_skippedAsync()
    {
        foreach (var mail in (MailDocument[])[await Load.EmlAsync(Eml.Nested(6)), await Load.MsgAsync(Msg.Nested(6).Build())])
        {
            var level = mail;
            for (var i = 1; i < 5; i++)
            {
                level.Content.Should().Be($"level {i}\n\nbody {i}");
                level.Skipped.Should().BeEmpty();
                level = level.AttachedMessages.Should().ContainSingle().Subject;
            }

            level.Content.Should().Be("level 5\n\nbody 5");
            level.AttachedMessages.Should().BeEmpty();
            level.Skipped.Should().ContainSingle().Which.Should().Match<MailSkippedPart>(s => s.ReasonCode == "too-deep" && s.Place == "1/1/1/1/1");
        }
    }

    [Fact]
    public async Task At_a_depth_of_one_attached_messages_are_listed_and_not_readAsync()
    {
        var options = new MailLoaderOptions { MaxMessageDepth = 1 };
        var inner = Encoding.ASCII.GetBytes(Eml.Nested(1));
        var eml = Eml.Message(Eml.Multipart("mixed", Eml.Text("body 1"), Eml.Attached(Eml.Nested(1)), Eml.File("in.eml", "message/rfc822", inner)));
        foreach (var mail in (MailDocument[])[await Load.EmlAsync(eml, options), await Load.MsgAsync(Msg.Nested(2).Build(), options)])
        {
            mail.Content.Should().EndWith("body 1");
            mail.AttachedMessages.Should().BeEmpty();
            mail.Skipped.Should().NotBeEmpty().And.OnlyContain(skipped => skipped.ReasonCode == "too-deep");
        }

        // Both readers hand over an attached message in one of these ways, and nothing unpacks it before its depth is known.
        var draft = new MailDraft(new MailReadContext(options, null, null, CancellationToken.None));
        static InvalidOperationException Opened() => new("An attached message below the last level was opened.");
        draft.Add(new SourcePart { ReadMessage = _ => throw Opened() });
        draft.Add(new SourcePart { RawName = "in.msg", Measure = _ => throw Opened(), Read = () => throw Opened() });
        draft.Build().Skipped.Select(skipped => (skipped.ReasonCode, skipped.Detail)).Should().Equal(("too-deep", null), ("too-deep", null));
    }

    [Fact]
    public async Task Levels_are_counted_across_formatsAsync()
    {
        var file = Encoding.ASCII.GetBytes(Eml.Nested(2));
        file = Msg.Mail(subject: "level").Body("x").File("in.eml", file).Build();
        file = Encoding.ASCII.GetBytes("Subject: level\r\n" + Eml.Multipart("mixed", Eml.Text("x"), Eml.File("in.msg", "application/vnd.ms-outlook", file)));
        file = Msg.Mail(subject: "level").Body("x").File("in.eml", file).Build();
        file = Msg.Mail(subject: "level").Body("x").File("in.msg", file).Build();

        var mail = await Load.MsgAsync(file);
        var levels = 1;
        while (mail.AttachedMessages.Count > 0)
        {
            mail = mail.AttachedMessages[0];
            levels++;
        }

        levels.Should().Be(5);
        mail.Skipped.Should().ContainSingle().Which.ReasonCode.Should().Be("too-deep");
    }

    [Fact]
    public async Task Hundreds_of_levels_of_messages_stop_at_the_boundAsync()
    {
        (await Load.EmlAsync(Eml.Nested(200))).AttachedMessages.Should().ContainSingle();
        (await Load.MsgAsync(Msg.Nested(60).Build())).AttachedMessages.Should().ContainSingle();
    }

    [Fact]
    public async Task Multiparts_nested_deeper_than_32_are_malformedAsync()
    {
        (await Load.EmlAsync(Eml.DeepMultipart(32))).Content.Should().Be("deep\n\ndeepest");
        foreach (var levels in (int[])[33, 1_000, 50_000])
        {
            (await Load.FailureAsync(() => Load.EmlAsync(Eml.DeepMultipart(levels)))).Should().Be(DocumentLoadFailureReason.Malformed);
        }
    }

    [Fact]
    public async Task Ten_thousand_attachments_give_500_and_a_list_of_the_restAsync()
    {
        var eml = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", [Eml.Text("x"), .. Enumerable.Range(1, 10_000).Select(i => Eml.Pdf($"{i}.pdf"))])));

        eml.Attachments.Should().HaveCount(500);
        eml.Attachments[499].Name.Should().Be("500.pdf");
        eml.Skipped.Should().HaveCount(9_500).And.OnlyContain(s => s.ReasonCode == "limit");
        eml.Skipped[0].Should().Match<MailSkippedPart>(s => s.Name == "501.pdf" && s.Place == "501");
    }

    [Fact]
    public async Task Msg_with_more_attachments_than_the_limit_gives_500_and_a_list_of_the_restAsync()
    {
        var file = Msg.Mail().Body("x");
        for (var i = 1; i <= 1_500; i++)
        {
            file.File($"{i}.pdf", [1]);
        }

        var mail = await Load.MsgAsync(file.Build());
        mail.Attachments.Should().HaveCount(500);
        mail.Attachments[499].Name.Should().Be("500.pdf");
        mail.Skipped.Should().HaveCount(1_000).And.OnlyContain(s => s.ReasonCode == "limit");
    }

    [Fact]
    public async Task Containers_that_offer_alternatives_at_every_level_end_in_timeAsync()
    {
        var entity = Eml.Multipart("mixed", [Eml.Pdf(), .. Enumerable.Repeat("Content-Type: image/png\r\n\r\n", 20_000)]);
        for (var i = 0; i < 15; i++)
        {
            entity = Eml.Multipart("mixed", Eml.Multipart("alternative", entity));
        }

        (await Load.EmlAsync(Eml.Message(entity))).Attachments.Should().ContainSingle();
    }

    [Fact]
    public async Task Mime_levels_are_counted_through_encoded_filesAsync()
    {
        var inner = Encoding.ASCII.GetBytes(Eml.DeepMultipart(20));
        var outer = Eml.File("in.eml", "application/octet-stream", inner);
        for (var i = 0; i < 20; i++)
        {
            outer = Eml.Multipart("mixed", outer);
        }

        var mail = await Load.EmlAsync(Eml.Message(outer));
        mail.AttachedMessages.Should().BeEmpty();
        mail.Skipped.Should().ContainSingle().Which.ReasonCode.Should().Be("malformed");
        (await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.File("in.eml", "application/octet-stream", inner))))).AttachedMessages.Should().ContainSingle();
    }

    [Fact]
    public async Task Headers_beyond_their_total_are_too_largeAsync()
    {
        var line = new string('x', 1_000_000);
        (await Load.FailureAsync(() => Load.EmlAsync("Subject: s\r\nTo: " + new StringBuilder().Insert(0, "a@b,", 1_100_000) + "\r\n\r\nx"))).Should().Be(DocumentLoadFailureReason.TooLarge);
        (await Load.FailureAsync(() => Load.EmlAsync("Subject: s\r\n" + new StringBuilder().Insert(0, $"X: {line}\r\n", 20) + "\r\nx"))).Should().Be(DocumentLoadFailureReason.TooLarge);
        (await Load.EmlAsync($"Subject: {line}\r\n\r\nx")).TypedMetadata.Subject.Should().HaveLength(65_536);
    }

    [Fact]
    public async Task Addresses_in_outlook_files_count_over_all_levelsAsync()
    {
        // Small on disk, but every message keeps its own list of thousands of people.
        foreach (var (property, text) in (IEnumerable<(ushort, string)>)[(0x0E04, new StringBuilder().Insert(0, "a;", 30_000).ToString()), (0x007D, "To: " + new StringBuilder().Insert(0, "a@b,", 60_000))])
        {
            var file = Msg.Mail().Body("x");
            for (var i = 0; i < 100; i++)
            {
                file.Attached(Msg.Mail().Body("in").Text(property, text));
            }

            var mail = await Load.MsgAsync(file.Build());
            mail.AttachedMessages.Should().HaveCountGreaterThan(10).And.HaveCountLessThan(100);
            mail.Skipped.Should().NotBeEmpty().And.OnlyContain(s => s.ReasonCode == "too-large");
        }
    }

    [Fact]
    public async Task Attachment_limit_covers_the_whole_treeAsync()
    {
        var inner = Msg.Mail(subject: "in").Body("x").File("1.pdf", [1]).File("2.pdf", [1]).File("3.pdf", [1]);
        var mail = await Load.MsgAsync(Msg.Mail().Body("x").Attached(inner).File("4.pdf", [1]).Build(), new MailLoaderOptions { MaxAttachments = 3 });

        mail.AttachedMessages[0].Attachments.Should().HaveCount(2);
        mail.AttachedMessages[0].Skipped.Should().ContainSingle().Which.ReasonCode.Should().Be("limit");
        mail.Skipped.Should().ContainSingle().Which.Should().Match<MailSkippedPart>(s => s.ReasonCode == "limit" && s.Name == "4.pdf");
    }

    [Fact]
    public async Task Flood_of_empty_parts_or_headers_is_too_largeAsync()
    {
        var parts = new StringBuilder("Subject: x\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n").Insert(0, "");
        parts.Insert(parts.Length, "--b\n\n\n", 300_000);
        (await Load.FailureAsync(() => Load.EmlAsync(parts.ToString()))).Should().Be(DocumentLoadFailureReason.TooLarge);

        var headers = new StringBuilder("Subject: x\r\n").Insert(12, "a:\n", 1_000_000);
        (await Load.FailureAsync(() => Load.EmlAsync(headers + "\nx"))).Should().Be(DocumentLoadFailureReason.TooLarge);
    }

    [Fact]
    public async Task File_over_the_limit_is_too_large_whether_or_not_its_length_is_knownAsync()
    {
        const long size = 101L * 1024 * 1024;
        foreach (var seekable in (bool[])[true, false])
        {
            await FluentActions.Awaiting(() => Load.WithinAsync(() => Load.EmlLoader().LoadAsync(new EndlessStream(size, seekable))))
                .Should().ThrowExactlyAsync<NetIndexDocumentLoadException>().Where(e => e.Reason == DocumentLoadFailureReason.TooLarge);
            await FluentActions.Awaiting(() => Load.WithinAsync(() => Load.MsgLoader().LoadAsync(new EndlessStream(size, seekable))))
                .Should().ThrowExactlyAsync<NetIndexDocumentLoadException>().Where(e => e.Reason == DocumentLoadFailureReason.TooLarge);
        }
    }

    [Fact]
    public async Task Attachment_over_the_limit_is_skippedAsync()
    {
        var options = new MailLoaderOptions { MaxAttachmentSizeBytes = 100 };
        var eml = await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("x"), Eml.File("big.pdf", "application/pdf", new byte[101]), Eml.File("fits.pdf", "application/pdf", new byte[100]))), options);
        var msg = await Load.MsgAsync(Msg.Mail().Body("x").File("big.pdf", new byte[101]).File("fits.pdf", new byte[100]).Build(), options);

        foreach (var mail in (MailDocument[])[eml, msg])
        {
            mail.Skipped.Should().ContainSingle().Which.Should().Match<MailSkippedPart>(s => s.Name == "big.pdf" && s.ReasonCode == "too-large");
            mail.Attachments.Should().ContainSingle().Which.Name.Should().Be("fits.pdf");
        }
    }

    [Fact]
    public async Task Files_that_are_not_mail_are_malformedAsync()
    {
        var pdf = Load.Resource("sample.pdf");
        byte[][] files = [pdf, Load.Resource("sample.docx"), [], [0], new byte[5000], "just a sentence, no header"u8.ToArray(), "Note: hello\n\nnot a mail"u8.ToArray()];
        foreach (var file in files)
        {
            (await Load.FailureAsync(() => Load.EmlAsync(file))).Should().Be(DocumentLoadFailureReason.Malformed);
            (await Load.FailureAsync(() => Load.MsgAsync(file))).Should().Be(DocumentLoadFailureReason.Malformed);
        }

        (await Load.FailureAsync(() => Load.MsgAsync(RawCompoundFile.Chain(3, nested: false)))).Should().Be(DocumentLoadFailureReason.Malformed);
        (await Load.FailureAsync(() => Load.EmlAsync(Msg.Mail().Body("x").Build()))).Should().Be(DocumentLoadFailureReason.Malformed);
    }

    [Fact]
    public async Task Msg_laid_out_to_make_a_reader_jump_ends_in_timeAsync()
    {
        // 2,000 recipients; first and last alternate, in the directory and in the container of small streams.
        var file = Msg.Mail(subject: "s").Body("x");
        for (var i = 0; i < 2_000; i++)
        {
            file.Recipient(1, $"Person {i}", $"p{i}@example.test");
        }

        var jumping = RawCompoundFile.Scatter(file.Build());
        var mail = await Load.MsgAsync(jumping);
        mail.TypedMetadata.To.Should().HaveCount(2_000);
        mail.TypedMetadata.To[1_999].Should().Be(new MailParticipant("Person 1999", "p1999@example.test"));
    }

    [Fact]
    public async Task Fields_written_to_take_time_end_in_timeAsync()
    {
        // Half a megabyte of lines that are no header, in each of 20 messages; 100 names of nothing but quotes.
        var lines = Encoding.Latin1.GetBytes(string.Concat(Enumerable.Repeat("a\n", 256 * 1024)));
        var quotes = new string('"', 65_536);
        var file = Msg.Mail().Body("x").Stream(0x007D, 0x001E, lines);
        for (var i = 0; i < 20; i++)
        {
            file.Attached(Msg.Mail().Body("x").Stream(0x007D, 0x001E, lines));
        }

        for (var i = 0; i < 100; i++)
        {
            file.Recipient(1, quotes, "a@example.test");
        }

        var time = System.Diagnostics.Stopwatch.StartNew();
        (await Load.MsgAsync(file.Build())).TypedMetadata.To.Should().HaveCount(100).And.OnlyContain(p => p.Name == null);
        await Load.EmlAsync($"From: \"{string.Concat(Enumerable.Repeat("\\\"", 40_000))}\" <a@example.test>\r\nSubject: s\r\n\r\nx");
        time.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "one such field took seconds before");
    }

    [Fact]
    public async Task Msg_that_lists_one_name_twice_is_malformedAsync()
    {
        var bytes = Msg.Mail().Body("x").File("one.pdf", [1]).File("two.pdf", [2]).Build();
        var second = bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes("__attach_version1.0_#00000001"));
        bytes[second + (2 * 28)] = (byte)'0';

        (await FluentActions.Awaiting(() => Load.MsgAsync(bytes)).Should().ThrowAsync<NetIndexDocumentLoadException>())
            .Which.Reason.Should().Be(DocumentLoadFailureReason.Malformed);
    }

    [Fact]
    public async Task Attachments_that_claim_more_bytes_than_the_file_has_cost_no_memoryAsync()
    {
        var file = Msg.Mail().Body("x");
        for (var i = 0; i < 300; i++)
        {
            file.File($"{i}.pdf", new byte[5_000]);
        }

        var bytes = RawCompoundFile.Claim(file.Build(), 5_000, 90_000_000);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var mail = await Load.MsgAsync(bytes);
        (GC.GetTotalAllocatedBytes(precise: true) - before).Should().BeLessThan(2_000_000_000, "300 times 90 MB would be 27 GB");
        mail.TypedMetadata.Flags.Should().Be(MailFlags.Incomplete);
        mail.Skipped.Should().HaveCount(300).And.OnlyContain(s => s.ReasonCode == "malformed");
    }

    [Fact]
    public async Task Compressed_bodies_of_one_file_have_one_limit_togetherAsync()
    {
        var options = new MailLoaderOptions { MaxFileSizeBytes = 3_000_000, MaxBodyCharacters = 1_000_000 };
        var file = Msg.Mail(subject: "s").Body("x");
        for (var i = 0; i < 6; i++)
        {
            file.Attached(Msg.Mail(subject: null).Bytes(0x1009, PackedRtf(1_000_000)));
        }

        var mail = await Load.MsgAsync(file.Build(), options);
        mail.AttachedMessages.Should().HaveCount(6);
        mail.AttachedMessages.Sum(m => (long)m.Content.Length).Should().BeInRange(1_000_000, 3_000_000);
        mail.AttachedMessages[^1].TypedMetadata.Flags.Should().Be(MailFlags.Truncated);
    }

    [Fact]
    public async Task Cancellation_is_seen_while_a_directory_is_readAsync()
    {
        var file = Msg.Mail().Body("x").Build();
        using var source = new CancellationTokenSource();
        var context = new MailReadContext(new MailLoaderOptions(), null, null, source.Token);
        await source.CancelAsync();
        FluentActions.Invoking(() => CompoundFile.Open(file, source.Token)).Should().Throw<OperationCanceledException>();
        var opened = CompoundFile.Open(file, CancellationToken.None);
        FluentActions.Invoking(() => new OutlookProperties(opened.Root, OutlookProperties.FileHeaderSize, null, context.CancellationToken)).Should().Throw<OperationCanceledException>();
    }

    [Theory]
    [InlineData(100_000 / 8, false, false, false)]
    [InlineData(50_000, false, false, false)]
    [InlineData(50_000, true, false, false)]
    [InlineData(50_000, false, true, false)]
    [InlineData(50_000, true, true, false)]
    [InlineData(1_000, false, false, true)]
    public async Task Compound_file_with_a_hostile_directory_ends_in_timeAsync(int count, bool nested, bool loop, bool directoryLoop)
        => (await Load.FailureAsync(() => Load.MsgAsync(RawCompoundFile.Chain(count, nested, loop, directoryLoop)))).Should().Be(DocumentLoadFailureReason.Malformed);

    [Fact]
    public async Task Eml_cut_at_any_byte_is_never_passed_off_as_wholeAsync()
    {
        var file = Encoding.ASCII.GetBytes(Eml.Headers + Eml.Multipart("mixed", Eml.Text("the body"), Eml.Pdf(), Eml.Attached("Subject: Inner\r\n" + Eml.Text("inner"))).TrimEnd());
        await Load.WithinAsync(async () =>
        {
            var loader = Load.EmlLoader();
            for (var length = 0; length < file.Length - 2; length++)
            {
                var mail = await Load.TolerateAsync(loader, file[..length]);
                (mail is null || mail.TypedMetadata.Flags.HasFlag(MailFlags.Incomplete)).Should().BeTrue("the file was cut at byte {0}", length);
            }

            return true;
        });
        (await Load.EmlAsync(file)).TypedMetadata.Flags.Should().Be(MailFlags.None);
    }

    [Fact]
    public async Task Attached_message_that_the_file_ends_in_is_flagged_itselfAsync()
    {
        var file = Eml.Headers + Eml.Multipart("mixed", Eml.Text("x"), Eml.Attached("Subject: whole\r\n" + Eml.Text("a")), Eml.Attached("Subject: cut\r\n" + Eml.Text("a long text")));
        var mail = await Load.EmlAsync(file[..file.IndexOf("long", StringComparison.Ordinal)]);

        mail.TypedMetadata.Flags.Should().Be(MailFlags.Incomplete);
        mail.AttachedMessages.Select(m => m.TypedMetadata.Flags).Should().Equal(MailFlags.None, MailFlags.Incomplete);
    }

    [Fact]
    public Task Msg_cut_at_any_sector_is_never_passed_off_as_wholeAsync()
    {
        var file = Msg.Standard().Body(new string('b', 9000)).File("a.pdf", new byte[20_000]).File("b.pdf", new byte[100]).Attached(Msg.Mail().Body("in")).Build();
        return Load.WithinAsync(async () =>
        {
            var loader = Load.MsgLoader();
            for (var length = 0; length < file.Length - 512; length += 61)
            {
                var mail = await Load.TolerateAsync(loader, file[..length]);
                (mail is null || mail.TypedMetadata.Flags.HasFlag(MailFlags.Incomplete)).Should().BeTrue("the file was cut at byte {0} of {1}", length, file.Length);
            }

            return true;
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public Task Randomly_damaged_files_give_a_document_or_the_typed_errorAsync(int seed)
    {
        var eml = Encoding.ASCII.GetBytes(Eml.Message(Eml.Multipart("mixed", Eml.Multipart("alternative", Eml.Text("t"), Eml.Html("<p style='display:none'>x</p><a href=http://a>b</a>")), Eml.Pdf(), Eml.Attached(Eml.Nested(3)))));
        var msg = Msg.Standard().Html("<p>x</p>").Rtf(@"{\rtf1\ansi hello}").File("a.pdf", new byte[6000]).Attached(Msg.Mail().Body("in").File("b.docx", [1])).Build();
        return Load.WithinAsync(async () =>
        {
            var random = new Random(seed);
            var emlLoader = Load.EmlLoader();
            var msgLoader = Load.MsgLoader();
            for (var i = 0; i < 400; i++)
            {
                await Load.TolerateAsync(emlLoader, Damage(eml, random));
                await Load.TolerateAsync(msgLoader, Damage(msg, random));
            }

            return true;
        });
    }

    [Fact]
    public async Task Hostile_html_ends_in_timeAsync()
    {
        const int size = 5_000_000;
        foreach (var unit in (string[])["<div>", "<b><p>", "</div>", "<table><td>", "<p><table><td><div>", "<a href=http://x>", "<", "<!--", "&", "<div hidden>", "<x y=\"", "<a b=c ", "<span style=\"display:none;", "</p>", "<svg><p>", "<div style=\"" + new string(';', 500) + "\">"])
        {
            var html = new StringBuilder().Insert(0, unit, size / unit.Length).ToString();
            await Load.EmlAsync("Subject: x\r\n" + Eml.Html(html));
        }
    }

    [Fact]
    public async Task Hostile_rtf_ends_in_timeAsync()
    {
        const int size = 2_000_000;
        foreach (var unit in (string[])["{", "}", @"\trowd\cellx100 a\cell\row ", @"{\*\htmltag <p>}", @"\u-1000000?", @"\'", @"\bin99999999 ", @"{\field{\*\fldinst HYPERLINK x}{\fldrslt y}", @"{\fonttbl{\f0 a;}}", @"\b"])
        {
            await Load.TolerateAsync(Load.MsgLoader(), Msg.Mail().Rtf(@"{\rtf1\ansi\fromhtml1 " + new StringBuilder().Insert(0, unit, size / unit.Length)).Build()).WaitAsync(Load.Limit);
        }
    }

    [Fact]
    public void Compressed_rtf_that_unpacks_to_gigabytes_stops_at_the_bound()
    {
        // Control byte 0xFF, then references of 17 bytes each: every 17 bytes in give 136 out.
        var data = new byte[16 + (17 * 100_000)];
        BitConverter.GetBytes(data.Length - 4).CopyTo(data, 0);
        BitConverter.GetBytes(int.MaxValue).CopyTo(data, 4);
        "LZFu"u8.CopyTo(data.AsSpan(8));
        for (var i = 16; i < data.Length; i += 17)
        {
            data[i] = 0xFF;
            for (var j = 1; j < 17; j += 2)
            {
                data[i + j + 1] = 0x0F;
            }
        }

        RtfDecompressor.Decompress(data, 50_000, out var cut).Length.Should().Be(50_000);
        cut.Should().BeTrue();
    }

    [Theory]
    [InlineData("a@b,")]
    [InlineData("a:")]
    [InlineData("<")]
    [InlineData("(")]
    [InlineData("\"")]
    [InlineData("=?utf-8?B?YQ==?= ")]
    public Task Hostile_address_headers_end_in_timeAsync(string unit)
    {
        var line = "To: " + new StringBuilder().Insert(0, unit, 200_000 / unit.Length) + "\r\n";
        return Load.TolerateAsync(Load.EmlLoader(), Encoding.ASCII.GetBytes("Subject: x\r\n" + string.Concat(Enumerable.Repeat(line, 20)) + "\r\nx")).WaitAsync(Load.Limit);
    }

    [Fact]
    public async Task Cancellation_passes_through_unwrappedAsync()
    {
        using var before = new CancellationTokenSource();
        await before.CancelAsync();
        await FluentActions.Awaiting(() => Load.EmlLoader().LoadAsync(new MemoryStream("Subject: x\r\n\r\nx"u8.ToArray()), before.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => Load.MsgLoader().LoadAsync(new MemoryStream(Msg.Mail().Body("x").Build()), before.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Cancellation_while_parsing_ends_the_loadAsync()
    {
        var eml = Encoding.ASCII.GetBytes(Eml.Message(Eml.Html(new StringBuilder().Insert(0, "<p>x</p>", 5_000_000).ToString())));
        var msg = Msg.Mail().Html(new StringBuilder().Insert(0, "<p>x</p>", 5_000_000).ToString()).Build();
        foreach (var load in (Func<CancellationToken, Task<IDocument>>[])[t => Load.EmlLoader(Unlimited).LoadAsync(new MemoryStream(eml), t), t => Load.MsgLoader(Unlimited).LoadAsync(new MemoryStream(msg), t)])
        {
            using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));
            await FluentActions.Awaiting(() => Load.WithinAsync(() => load(source.Token))).Should().ThrowAsync<OperationCanceledException>();
        }
    }

    /// <summary>RTF text of one letter, compressed to an eighth: a literal, then references to what came just before.</summary>
    private static byte[] PackedRtf(int length)
    {
        var data = new List<byte>(new byte[16]);
        var start = Encoding.ASCII.GetBytes(@"{\rtf1\ansi " + new string('a', 32));
        for (var i = 0; i < start.Length; i += 8)
        {
            data.Add(0);
            data.AddRange(start.Skip(i).Take(8));
        }

        while (data.Count % 9 != 7)
        {
            data.Add((byte)'a');
        }

        // The dictionary is a ring of 4,096 characters, of which the first 207 are given. Each reference is to the last 17.
        var position = 207 + (data.Count - 16 - ((data.Count - 16 + 8) / 9));
        for (var done = start.Length; done < length; done += 8 * 17)
        {
            data.Add(0xFF);
            for (var i = 0; i < 8; i++)
            {
                var from = (position - 17) & 0xFFF;
                data.AddRange([(byte)(from >> 4), (byte)(((from & 0xF) << 4) | 0xF)]);
                position += 17;
            }
        }

        var bytes = data.ToArray();
        BitConverter.GetBytes(bytes.Length - 4).CopyTo(bytes, 0);
        BitConverter.GetBytes(length).CopyTo(bytes, 4);
        "LZFu"u8.CopyTo(bytes.AsSpan(8));
        return bytes;
    }

    private static MailLoaderOptions Unlimited => new() { MaxBodyCharacters = 100_000_000 };

    private static byte[] Damage(byte[] file, Random random)
    {
        var copy = (byte[])file.Clone();
        for (var i = random.Next(1, 12); i > 0; i--)
        {
            // Half of the damage goes to the first kilobytes, where headers and tables of contents are.
            var at = random.Next(random.Next(2) == 0 ? Math.Min(2048, copy.Length) : copy.Length);
            copy[at] = random.Next(3) switch { 0 => 0xFF, 1 => 0, _ => (byte)random.Next(256) };
        }

        return copy;
    }
}
