# NetIndex.Ingestion.Docx

Word document (.docx) loader for NetIndex using Open XML SDK. Extracts paragraph text from `.docx` files and surfaces them as `IDocument` instances ready for chunking and embedding.

```bash
dotnet add package NetIndex.Ingestion.Docx
```

```csharp
services.AddNetIndex(builder => builder
    .UseWordDocumentLoader()
    .Build());
```

## Limits

A `.docx` is a compressed package, so a small file can unpack to a very large one. All limits are in `WordDocumentLoaderOptions`; a value below 1 fails when the loader is constructed.

| Limit | Default |
|---|---|
| `MaxInputSizeBytes`: the file itself | 100 MiB |
| `MaxPartCharacters`: one unpacked part that is read, where each element counts for three more | 100,000,000 characters |
| `MaxTotalPartCharacters`: all unpacked parts that are read | 100,000,000 characters |
| `MaxTextCharacters`: the extracted text | 20,000,000 characters |
| `MaxNestingDepth`: elements inside elements | 1,000 levels |
| `MaxPackageListBytes`: the package's content types and relationships, where each file in the package counts for 1,000 more | 10,000,000 bytes |

A file over a limit fails with `NetIndexDocumentLoadException`, reason `TooLarge`, and the message names the option. It is refused while it is unpacked and never cut short. Parts that hold no text of the document, such as pictures and styles, are not unpacked and don't count.

This loader has no OCR route: text inside pictures is not read, and these limits don't apply to an OCR engine that you run yourself.

Fixed bounds behind them, each far from what a word processor writes: 100,000 different names in one part, 1,000 attributes on one element, and 100,000 elements and attributes inside an element that should be empty.

[Full documentation and source →](https://github.com/M-Sahin/NetIndex#readme)
