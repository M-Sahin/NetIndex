using System.Text;

namespace NetIndex.Ingestion.Mail.Tests.Support;

/// <summary>Writes <c>.eml</c> text by hand.</summary>
internal static class Eml
{
    public const string Headers =
        "From: Ada Example <ada@example.test>\r\n" +
        "To: Bob Example <bob@example.test>, carol@example.test\r\n" +
        "Cc: Dan Example <dan@example.test>\r\n" +
        "Bcc: Secret Person <secret@example.test>\r\n" +
        "Subject: Quarterly plan\r\n" +
        "Date: Tue, 01 Dec 2026 10:15:00 +0100\r\n" +
        "Message-ID: <one@example.test>\r\n" +
        "In-Reply-To: <zero@example.test>\r\n" +
        "MIME-Version: 1.0\r\n";

    public static string Message(string entity) => Headers + entity;

    public static string Text(string body, string type = "text/plain; charset=utf-8", string more = "")
        => $"Content-Type: {type}\r\n{more}\r\n{body}\r\n";

    public static string Html(string body) => Text(body, "text/html; charset=utf-8");

    public static string Multipart(string subtype, params string[] parts) => MultipartNamed(subtype, "b" + Guid.NewGuid().ToString("N"), parts);

    public static string MultipartNamed(string subtype, string boundary, params string[] parts)
    {
        var text = new StringBuilder($"Content-Type: multipart/{subtype}; boundary=\"{boundary}\"\r\n\r\n");
        foreach (var part in parts)
        {
            text.Append("--").Append(boundary).Append("\r\n").Append(part).Append("\r\n");
        }

        return text.Append("--").Append(boundary).Append("--\r\n").ToString();
    }

    public static string File(string name, string type, byte[] bytes, string disposition = "attachment")
        => $"Content-Type: {type}\r\nContent-Disposition: {disposition}; filename=\"{name}\"\r\nContent-Transfer-Encoding: base64\r\n\r\n"
            + Convert.ToBase64String(bytes, Base64FormattingOptions.InsertLineBreaks) + "\r\n";

    public static string Pdf(string name = "report.pdf") => File(name, "application/pdf", "%PDF-1.4 test"u8.ToArray());

    public static string Attached(string message, string? name = null)
        => "Content-Type: message/rfc822\r\n" + (name is null ? "" : $"Content-Disposition: attachment; filename=\"{name}\"\r\n") + "\r\n" + message;

    /// <summary>A message with <paramref name="levels"/> messages inside each other; level 1 is the file.</summary>
    public static string Nested(int levels)
    {
        var message = $"From: a@example.test\r\nSubject: level {levels}\r\n" + Text($"body {levels}");
        for (var level = levels - 1; level >= 1; level--)
        {
            message = $"From: a@example.test\r\nSubject: level {level}\r\nMIME-Version: 1.0\r\n" + Multipart("mixed", Text($"body {level}"), Attached(message));
        }

        return message;
    }

    /// <summary>Multiparts nested <paramref name="levels"/> deep around one text part.</summary>
    public static string DeepMultipart(int levels)
    {
        var text = new StringBuilder("From: a@example.test\r\nSubject: deep\r\n");
        for (var i = 0; i < levels; i++)
        {
            text.Append($"Content-Type: multipart/mixed; boundary=b{i}\r\n\r\n--b{i}\r\n");
        }

        text.Append("Content-Type: text/plain\r\n\r\ndeepest\r\n");
        for (var i = levels - 1; i >= 0; i--)
        {
            text.Append($"--b{i}--\r\n");
        }

        return text.ToString();
    }
}
