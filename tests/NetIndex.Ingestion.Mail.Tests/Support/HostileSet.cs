using System.Text;

namespace NetIndex.Ingestion.Mail.Tests.Support;

/// <summary>One file of every hostile kind that the tests know, each with a listener's address wherever a reader could follow it.</summary>
internal static class HostileSet
{
    public static IEnumerable<byte[]> Files(string url)
    {
        var signed = new SignedMail(url);
        var link = $"<img src=\"{url}/a.png\"><a href=\"{url}/b\">x</a><link rel=stylesheet href=\"{url}/c.css\">";
        var external = $"Content-Type: message/external-body; access-type=URL; URL=\"{url}/x.pdf\"\r\n\r\nContent-Type: application/pdf\r\n\r\n";
        var clear = signed.ClearMsg().Build();
        var opaque = signed.OpaqueMsg().Build();
        var eml = Text(Eml.Message(Eml.Multipart("mixed", signed.ClearEntity(), Eml.Html(link), external, Eml.File("in.msg", "application/vnd.ms-outlook", opaque), Eml.Pdf())));

        // Nested too deep, too many, not mail, a directory that goes in circles.
        yield return Text(Eml.Nested(200));
        yield return Msg.Nested(20).Attached(signed.ClearMsg()).Build();
        yield return Text(Eml.DeepMultipart(1_000));
        yield return Text(Eml.Message(Eml.Multipart("mixed", [.. Enumerable.Repeat(external, 2_000), .. Enumerable.Repeat(Eml.Pdf(), 2_000)])));
        yield return Load.Resource("sample.pdf");
        yield return RawCompoundFile.Chain(5_000, nested: true, loop: true);

        // Text that floods the reducers.
        foreach (var unit in (string[])[link, $"<a href={url}/x>", $"<div style=\"background:url({url}/y)\">", $"<!--{url}", $"<base href=\"{url}/\"><img src=z>"])
        {
            yield return Text("Subject: x\r\n" + Eml.Html(Repeat(unit)));
            yield return Msg.Mail().Html(Repeat(unit)).Build();
        }

        foreach (var unit in (string[])[@"{\field{\*\fldinst INCLUDEPICTURE """ + url + @"/r.png""}{\fldrslt x}}", @"{\*\template " + url + "/t.dotx}", @"{\*\htmltag " + link + "}"])
        {
            yield return Msg.Mail().Rtf(@"{\rtf1\ansi\fromhtml1 " + Repeat(unit)).Build();
        }

        // Cut short and damaged, signatures and certificates included.
        foreach (var file in (byte[][])[eml, clear, opaque])
        {
            for (var i = 1; i < 25; i++)
            {
                yield return file[..(file.Length * i / 25)];
            }

            var random = new Random(file.Length);
            for (var i = 0; i < 100; i++)
            {
                var copy = (byte[])file.Clone();
                for (var j = random.Next(1, 6); j > 0; j--)
                {
                    copy[random.Next(copy.Length)] = (byte)random.Next(256);
                }

                yield return copy;
            }

            yield return file;
        }
    }

    private static string Repeat(string unit) => new StringBuilder().Insert(0, unit, 300_000 / unit.Length).ToString();

    private static byte[] Text(string text) => Encoding.Latin1.GetBytes(text);
}
