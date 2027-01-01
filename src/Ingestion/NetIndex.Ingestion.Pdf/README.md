# NetIndex.Ingestion.Pdf

PDF document loader for NetIndex using PdfPig. Extracts text page-by-page from `.pdf` files and surfaces them as `IDocument` instances ready for chunking and embedding.

```bash
dotnet add package NetIndex.Ingestion.Pdf
```

```csharp
services.AddNetIndex(builder => builder
    .UsePdfDocumentLoader()
    .Build());
```

Pictures and colours are not read. A PDF in which only a picture or a colour is damaged still gives its text; any other damage fails the load.

## Limits

Most of a PDF is compressed, so a small file can unpack to a very large one. All limits are in `PdfDocumentLoaderOptions`; a value below 1 fails when the loader is constructed.

| Limit | Default |
|---|---|
| `MaxInputSizeBytes`: the file itself | 100 MiB |
| `MaxStreamBytes`: one unpacked stream | 64 MiB |
| `MaxTotalStreamBytes`: all unpacked streams that are read | 256 MiB |
| `MaxPageContentBytes`: the drawing instructions of one page, or of one form on it | 2 MiB |
| `MaxTextCharacters`: the extracted text | 20,000,000 characters |
| `MaxSavedGraphicsStates`: saved graphics states open at the same time | 10,000 |
| `MaxDeclaredCount`: a number, size or range that the file only declares | 1,000,000 |

A file over a limit fails with `NetIndexDocumentLoadException`, reason `TooLarge`, and the message names the option. It is refused before or while it is unpacked and never cut short.

`MaxPageContentBytes` is low on purpose: while a page is read, its instructions take up to eighty times their size in memory. A page full of text needs 5 to 50 KB. Raise it if you load large technical drawings or maps.

Fixed bounds behind them, without an option, also fail with `TooLarge`: parts that contain themselves or are nested too deep, and files that make the loader read the same parts over and over.

**The OCR route is not bounded by these limits**, apart from `MaxInputSizeBytes`. A PDF with almost no text goes to the registered `IVisionExtractor`, which reads the file by itself.

[Full documentation and source →](https://github.com/M-Sahin/NetIndex#readme)
