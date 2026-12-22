
namespace NetIndex.Ingestion.Mail.Tests.Support;

/// <summary>Loads test files, each under its own time limit, so that nothing can hang the run.</summary>
internal static class Load
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    public static Task<MailDocument> EmlAsync(string text, MailLoaderOptions? options = null)
        => EmlAsync(System.Text.Encoding.Latin1.GetBytes(text), options);

    public static async Task<MailDocument> EmlAsync(byte[] file, MailLoaderOptions? options = null)
        => (MailDocument)await WithinAsync(() => EmlLoader(options).LoadAsync(new MemoryStream(file)));

    public static async Task<MailDocument> MsgAsync(byte[] file, MailLoaderOptions? options = null)
        => (MailDocument)await WithinAsync(() => MsgLoader(options).LoadAsync(new MemoryStream(file)));

    public static EmlDocumentLoader EmlLoader(MailLoaderOptions? options = null) => new(Microsoft.Extensions.Options.Options.Create(options ?? new MailLoaderOptions()));

    public static MsgDocumentLoader MsgLoader(MailLoaderOptions? options = null) => new(Microsoft.Extensions.Options.Options.Create(options ?? new MailLoaderOptions()));

    public static Task<T> WithinAsync<T>(Func<Task<T>> load) => Task.Run(load).WaitAsync(Limit);

    public static async Task<DocumentLoadFailureReason> FailureAsync(Func<Task<MailDocument>> load)
        => (await load.Should().ThrowExactlyAsync<NetIndexDocumentLoadException>()).Which.Reason;

    /// <summary>Loads a hostile file: a document or the typed error is fine, anything else fails the test.</summary>
    public static Task<MailDocument?> TolerateAsync(IDocumentLoader<EmlFormat> loader, byte[] file)
        => TolerateAsync(() => loader.LoadAsync(new MemoryStream(file)));

    public static Task<MailDocument?> TolerateAsync(IDocumentLoader<MsgFormat> loader, byte[] file)
        => TolerateAsync(() => loader.LoadAsync(new MemoryStream(file)));

    private static async Task<MailDocument?> TolerateAsync(Func<Task<IDocument>> load)
    {
        try
        {
            var mail = (MailDocument)await load();
            ReadEverything(mail);
            return mail;
        }
        catch (NetIndexDocumentLoadException)
        {
            return null;
        }
    }

    public static void ReadEverything(MailDocument mail)
    {
        foreach (var attachment in mail.Attachments)
        {
            using var stream = attachment.OpenRead();
            stream.Length.Should().Be(attachment.Size);
        }

        foreach (var nested in mail.AttachedMessages)
        {
            ReadEverything(nested);
        }
    }

    public static byte[] Resource(string name)
    {
        using var stream = typeof(Load).Assembly.GetManifestResourceStream(name)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
