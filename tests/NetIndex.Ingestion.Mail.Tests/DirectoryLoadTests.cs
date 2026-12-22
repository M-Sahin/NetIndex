using System.Text;

namespace NetIndex.Ingestion.Mail.Tests;

public class DirectoryLoadTests
{
    [Fact]
    public async Task Each_loader_yields_its_own_files_and_a_bad_file_fails_aloneAsync()
    {
        using var folder = new TempFolder();
        folder.Write("1.eml", Encoding.ASCII.GetBytes("Subject: one\r\n\r\nx"));
        var bad = folder.Write("2.eml", [1, 2, 3]);
        folder.Write("sub/3.EML", Encoding.ASCII.GetBytes("Subject: three\r\n\r\nx"));
        folder.Write("4.msg", Msg.Mail(subject: "four").Body("x").Build());
        folder.Write("5.txt", "Subject: five\r\n\r\nx"u8.ToArray());
        var failed = new List<(string Path, Exception Error)>();
        var options = new MailLoaderOptions { OnDirectoryFileFailed = (path, error) => failed.Add((path, error)) };

        (await SubjectsAsync(Load.EmlLoader(options).LoadDirectoryAsync(folder.FullPath))).Should().BeEquivalentTo("one", "three");
        (await SubjectsAsync(Load.MsgLoader(options).LoadDirectoryAsync(folder.FullPath))).Should().Equal("four");
        (await SubjectsAsync(Load.EmlLoader(options).LoadDirectoryAsync(folder.FullPath, recursive: false))).Should().Equal("one");

        failed.Should().HaveCount(2).And.OnlyContain(f => f.Path == bad && f.Error is NetIndexDocumentLoadException);
    }

    [Fact]
    public async Task Sub_folder_that_cannot_be_listed_is_reported_and_the_rest_is_readAsync()
    {
        using var folder = new TempFolder();
        string[] names = ["a", "b", "c"];
        foreach (var name in names)
        {
            folder.Write($"{name}/1.eml", Encoding.ASCII.GetBytes($"Subject: {name}\r\n\r\nx"));
        }

        // Gone by the time the loader gets there, which fails in the same way as a folder without the right to list it.
        // Which folder comes first differs per file system, so the one to delete is picked after the first mail is read.
        string? gone = null;
        var failed = new List<string>();
        var subjects = new List<string?>();
        await foreach (var document in Load.EmlLoader(new MailLoaderOptions { OnDirectoryFileFailed = (path, _) => failed.Add(path) }).LoadDirectoryAsync(folder.FullPath))
        {
            subjects.Add(((MailDocument)document).TypedMetadata.Subject);
            if (gone is null)
            {
                gone = names.First(name => name != subjects[0]);
                Directory.Delete(Path.Combine(folder.FullPath, gone), recursive: true);
            }
        }

        subjects.Should().BeEquivalentTo(names.Where(name => name != gone));
        failed.Should().Equal(Path.Combine(folder.FullPath, gone!));
    }

    [Fact]
    public async Task Bad_file_without_a_callback_is_left_outAsync()
    {
        using var folder = new TempFolder();
        folder.Write("1.eml", [1]);
        folder.Write("2.eml", Encoding.ASCII.GetBytes("Subject: two\r\n\r\nx"));

        (await SubjectsAsync(Load.EmlLoader().LoadDirectoryAsync(folder.FullPath))).Should().Equal("two");
    }

    [Fact]
    public async Task Cancellation_ends_the_directory_loadAsync()
    {
        using var folder = new TempFolder();
        folder.Write("1.eml", Encoding.ASCII.GetBytes("Subject: one\r\n\r\nx"));
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await FluentActions.Awaiting(() => SubjectsAsync(Load.EmlLoader().LoadDirectoryAsync(folder.FullPath, cancellationToken: source.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private static async Task<List<string?>> SubjectsAsync(IAsyncEnumerable<IDocument> documents)
    {
        var subjects = new List<string?>();
        await foreach (var document in documents)
        {
            subjects.Add(((MailDocument)document).TypedMetadata.Subject);
        }

        return subjects;
    }
}
