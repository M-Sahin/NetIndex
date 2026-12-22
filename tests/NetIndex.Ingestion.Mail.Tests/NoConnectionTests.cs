using System.Text;
using NetIndex.Ingestion.Mail.Internal;

namespace NetIndex.Ingestion.Mail.Tests;

/// <summary>
/// No mail file makes the loaders open a connection. Each file here asks for one, at a listener on this machine.
/// </summary>
[Trait("Category", "SecurityContract")]
public class NoConnectionTests
{
    // Certificate checks connect on a background thread; this is how long the listener is given to see one.
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1.5);

    [Fact]
    public async Task The_listener_sees_a_certificate_checkAsync()
    {
        // Proves that the files below are bait: a reader that checks the signer's certificate does connect.
        using var listener = new LoopbackListener();
        var cms = new System.Security.Cryptography.Pkcs.SignedCms();
        cms.Decode(new SignedMail(listener.BaseUrl).Cms(false));
        using (var certificate = cms.Certificates[0])
        {
            _ = await Task.Run(certificate.Verify).WaitAsync(Load.Limit);
        }

        await Task.Delay(Settle);
        listener.Connections.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Signed_mail_is_loaded_without_a_connection_at_every_levelAsync()
    {
        using var listener = new LoopbackListener();
        var signed = new SignedMail(listener.BaseUrl);
        Msg[] messages = [signed.ClearMsg(), signed.OpaqueMsg()];
        foreach (var msg in messages)
        {
            var file = msg.Build();
            Protection(await Load.MsgAsync(file)).Should().BeTrue();
            Protection((await Load.MsgAsync(Msg.Mail().Body("outer").Attached(msg).Build())).AttachedMessages[0]).Should().BeTrue();
            Protection((await Load.MsgAsync(Msg.Mail().Body("outer").Attached(Msg.Mail().Body("middle").Attached(msg)).Build())).AttachedMessages[0].AttachedMessages[0]).Should().BeTrue();
            Protection((await Load.MsgAsync(Msg.Mail().Body("outer").File("in.msg", file).Build())).AttachedMessages[0]).Should().BeTrue();
            Protection((await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("outer"), Eml.File("in.msg", "application/vnd.ms-outlook", file))))).AttachedMessages[0]).Should().BeTrue();
        }

        foreach (var entity in (string[])[signed.ClearEntity(), signed.OpaqueEntity()])
        {
            Protection(await Load.EmlAsync(Eml.Message(entity))).Should().BeTrue();
            Protection((await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Text("outer"), Eml.Attached(Eml.Message(entity)))))).AttachedMessages[0]).Should().BeTrue();
            Protection((await Load.MsgAsync(Msg.Mail().Body("outer").File("in.eml", Encoding.Latin1.GetBytes(Eml.Message(entity))).Build())).AttachedMessages[0]).Should().BeTrue();
        }

        await Task.Delay(Settle);
        listener.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task Hostile_files_are_loaded_without_a_connectionAsync()
    {
        using var listener = new LoopbackListener();
        await Load.WithinAsync(async () =>
        {
            foreach (var file in HostileSet.Files(listener.BaseUrl))
            {
                await Load.TolerateAsync(Load.EmlLoader(), file);
                await Load.TolerateAsync(Load.MsgLoader(), file);
            }

            return true;
        });

        await Task.Delay(Settle);
        listener.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task MsgReader_itself_is_opened_with_the_certificate_check_offAsync()
    {
        // The loaders never hand MsgReader signed content. This is the second line: even if they did, nested or not.
        using var listener = new LoopbackListener();
        var signed = new SignedMail(listener.BaseUrl);
        foreach (var msg in (Msg[])[signed.ClearMsg(), signed.OpaqueMsg(), Msg.Mail().Attached(signed.ClearMsg()), Msg.Mail().Attached(signed.OpaqueMsg()), Msg.Mail().Attached(Msg.Mail().Attached(signed.ClearMsg()))])
        {
            await Load.WithinAsync(() =>
            {
                using var message = MsgReaderGateway.Open(new MemoryStream(msg.Build()));
                message.SignatureIsValid.Should().BeNull();
                return Task.FromResult(true);
            });
        }

        await Task.Delay(Settle);
        listener.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task Remote_content_is_not_fetchedAsync()
    {
        using var listener = new LoopbackListener();
        var url = listener.BaseUrl;
        var html = $"<html><head><link rel=stylesheet href=\"{url}/a.css\"><base href=\"{url}/\"><style>@import url({url}/b.css)</style></head>"
            + $"<body background=\"{url}/c.png\"><img src=\"{url}/d.png\"><iframe src=\"{url}/e\"></iframe><script src=\"{url}/f.js\"></script><object data=\"{url}/g\"></object>"
            + $"<div style=\"background:url({url}/h)\">x</div><a href=\"{url}/i\">y</a></body></html>";
        var external = $"Content-Type: message/external-body; access-type=URL; URL=\"{url}/x.pdf\"\r\n\r\nContent-Type: application/pdf\r\n\r\n";
        var rtf = @"{\rtf1\ansi{\field{\*\fldinst INCLUDEPICTURE """ + url + @"/r.png""}{\fldrslt x}}{\*\template " + url + "/t.dotx}}";
        var unc = $@"\\127.0.0.1@{new Uri(url).Port}\share\a.pdf";

        await Load.EmlAsync(Eml.Message(Eml.Multipart("mixed", Eml.Html(html), external, $"Content-Type: application/pdf\r\nContent-Location: {url}/l.pdf\r\nContent-Base: {url}\r\n\r\nx")));
        await Load.MsgAsync(Msg.Mail().Html(html).Build());
        await Load.MsgAsync(Msg.Mail().Rtf(rtf).Build());
        var reference = await Load.MsgAsync(Msg.Mail().Body("x").Attach(new Msg().Number(0x3705, 2).Text(0x3707, "a.pdf").Text(0x3708, unc).Text(0x370D, unc)).Build());

        reference.Skipped.Should().ContainSingle().Which.ReasonCode.Should().Be("external");
        await Task.Delay(Settle);
        listener.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task Nothing_is_written_to_the_temp_folderAsync()
    {
        var before = Directory.EnumerateFiles(Path.GetTempPath(), "tmp*").ToHashSet();
        var mail = await Load.MsgAsync(Msg.Standard().Html("<p>x").File("a.pdf", new byte[200_000]).Attached(Msg.Mail().Body("in")).Build());
        Load.ReadEverything(mail);

        // OpenMcdf's transacted mode, which the loader does not use, writes files with this pattern.
        Directory.EnumerateFiles(Path.GetTempPath(), "tmp*").Where(file => !before.Contains(file) && Owned(file)).Should().BeEmpty();
    }

    private static bool Protection(MailDocument mail) => (mail.TypedMetadata.Flags & (MailFlags.Signed | MailFlags.OpaqueSigned)) != 0;

    private static bool Owned(string file)
    {
        // Other programs use the same folder; a compound file is what this loader's libraries would write.
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = new byte[8];
            return stream.ReadAtLeast(start, 8, throwOnEndOfStream: false) == 8 && BitConverter.ToUInt64(start) == 0xE11AB1A1E011CFD0;
        }
        catch (IOException)
        {
            return true;
        }
    }
}
