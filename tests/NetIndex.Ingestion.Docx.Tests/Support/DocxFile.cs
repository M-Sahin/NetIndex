using System.IO.Compression;
using System.Text;

namespace NetIndex.Ingestion.Docx.Tests.Support;

/// <summary>Builds small Word packages in memory, part by part.</summary>
internal sealed class DocxFile
{
    public const string Namespaces =
        "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:v=\"urn:schemas-microsoft-com:vml\"";

    private const string WordType = "application/vnd.openxmlformats-officedocument.wordprocessingml.";
    private const string OfficeRelationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";

    private readonly Dictionary<string, string> _parts = [];
    private readonly StringBuilder _types = new();
    private Encoding? _encoding;
    private readonly StringBuilder _relationships = new();
    private readonly StringBuilder _packageRelationships = new();

    public DocxFile(string body) => _parts["word/document.xml"] = $"<w:document {Namespaces}><w:body>{body}</w:body></w:document>";

    public static string Paragraph(string text) => $"<w:p><w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r></w:p>";

    public static string TextBox(string inner) =>
        $"<w:r><w:pict><v:shape><v:textbox><w:txbxContent>{inner}</w:txbxContent></v:textbox></v:shape></w:pict></w:r>";

    public DocxFile Header(string name, string inner) =>
        Part(name, "header", WordType + "header+xml", $"<w:hdr {Namespaces}>{inner}</w:hdr>");

    public DocxFile Footer(string name, string inner) =>
        Part(name, "footer", WordType + "footer+xml", $"<w:ftr {Namespaces}>{inner}</w:ftr>");

    /// <summary>Adds a part that the loader has no reason to read.</summary>
    public DocxFile Styles(string xml) => Part("styles.xml", "styles", WordType + "styles+xml", xml);

    public DocxFile Title(string title)
    {
        _parts["docProps/core.xml"] =
            "<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" "
            + $"xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title>{title}</dc:title></cp:coreProperties>";
        _types.Append("<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>");
        _packageRelationships.Append("<Relationship Id=\"core\" Target=\"docProps/core.xml\" "
            + "Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\"/>");
        return this;
    }

    /// <summary>Adds links to web pages, which live in the document's relationship list.</summary>
    public DocxFile Links(int count)
    {
        for (var i = 0; i < count; i++)
        {
            _relationships.Append($"<Relationship Id=\"l{i}\" Type=\"{OfficeRelationship}hyperlink\" Target=\"http://example.com/\" TargetMode=\"External\"/>");
        }

        return this;
    }

    public DocxFile ContentTypes(int count)
    {
        for (var i = 0; i < count; i++)
        {
            _types.Append($"<Override PartName=\"/unused{i}.xml\" ContentType=\"application/xml\"/>");
        }

        return this;
    }

    public DocxFile EmptyFiles(int count)
    {
        for (var i = 0; i < count; i++)
        {
            _parts[$"word/unused{i}.bin"] = string.Empty;
        }

        return this;
    }

    /// <summary>Writes the parts in another encoding than UTF-8.</summary>
    public DocxFile In(Encoding encoding)
    {
        _encoding = encoding;
        _parts["word/document.xml"] = $"<?xml version=\"1.0\" encoding=\"{encoding.WebName}\"?>" + _parts["word/document.xml"];
        return this;
    }

    public byte[] ToBytes()
    {
        using var file = new MemoryStream();
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "[Content_Types].xml",
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">"
                + "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>"
                + "<Default Extension=\"bin\" ContentType=\"application/octet-stream\"/>"
                + $"<Override PartName=\"/word/document.xml\" ContentType=\"{WordType}document.main+xml\"/>{_types}</Types>");
            Write(archive, "_rels/.rels", List($"<Relationship Id=\"doc\" Type=\"{OfficeRelationship}officeDocument\" Target=\"word/document.xml\"/>{_packageRelationships}"));
            Write(archive, "word/_rels/document.xml.rels", List(_relationships.ToString()));
            foreach (var (name, xml) in _parts)
            {
                Write(archive, name, xml, name == "word/document.xml" ? _encoding : null);
            }
        }

        return file.ToArray();
    }

    /// <summary>Builds the file and then makes one of its entries declare another unpacked size than it has.</summary>
    public byte[] ToBytesWithDeclaredSize(string entry, uint size)
    {
        var bytes = ToBytes();
        var name = Encoding.UTF8.GetBytes(entry);
        for (var i = 0; i < bytes.Length - 46; i++)
        {
            var header = bytes.AsSpan(i);
            if (header.StartsWith("PK\x01\x02"u8) && header[46..].StartsWith(name))
            {
                BitConverter.GetBytes(size).CopyTo(bytes, i + 24);
            }
            else if (header.StartsWith("PK\x03\x04"u8) && header[30..].StartsWith(name))
            {
                BitConverter.GetBytes(size).CopyTo(bytes, i + 22);
            }
        }

        return bytes;
    }

    private static string List(string relationships) =>
        $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{relationships}</Relationships>";

    private static void Write(ZipArchive archive, string name, string content, Encoding? encoding = null)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), encoding ?? new UTF8Encoding());
        writer.Write(content);
    }

    private DocxFile Part(string name, string relationship, string type, string xml)
    {
        _parts["word/" + name] = xml;
        _types.Append($"<Override PartName=\"/word/{name}\" ContentType=\"{type}\"/>");
        _relationships.Append($"<Relationship Id=\"{name}\" Type=\"{OfficeRelationship}{relationship}\" Target=\"{name}\"/>");
        return this;
    }
}
