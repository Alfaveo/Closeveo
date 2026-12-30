namespace Closeveo;

public static class FileUtils
{

    public const int MaxCharsPerFile = 60_000;

    private static readonly string[] PlainTextExtensions =
        { ".txt", ".md", ".csv", ".json", ".xml", ".html", ".htm" };

    private const string DocxExtension = ".docx";

    private const bool DocxSupported = true;

    private static readonly string[] DocumentExtensionsWithoutReader = { ".doc", ".odt", ".rtf" };

    public static bool CanExtract(string fileName)
    {
        var ext = SafeExtension(fileName);
        return PlainTextExtensions.Contains(ext) || (DocxSupported && ext == DocxExtension);
    }

    public static string UnreadableReason(string fileName)
    {
        if (CanExtract(fileName))
            return null;
        var ext = SafeExtension(fileName);
        return DocumentExtensionsWithoutReader.Contains(ext)
            ? $"[{ext} attachment - its text cannot be read yet; upload it as .pdf, .docx, .txt, .md or .html to use its content]"
            : "[binary attachment — content is not extracted]";
    }

    public static string ExtractText(string fileName, byte[] content)
    {
        if (content == null || content.Length == 0)
            return null;

        var ext = SafeExtension(fileName);

        try
        {
            string text = null;

            if (PlainTextExtensions.Contains(ext))
                text = Encoding.UTF8.GetString(content);
            else if (ext == DocxExtension)
                text = ExtractDocx(content);

            if (string.IsNullOrWhiteSpace(text))
                return null;

            return text.Length <= MaxCharsPerFile
                ? text
                : text.Substring(0, MaxCharsPerFile) + "\n[… file continues, truncated at "
                    + MaxCharsPerFile + " characters]";
        }
        catch (Exception ex)
        {
            App.Log.Warning($"FileUtils: failed to extract text from file '{fileName}' ({ex.Message}).");
            return null;
        }
    }

    public static string AttachmentText(Attachment attachment)
    {
        if (attachment == null || !CanExtract(attachment.Name))
            return null;
        try
        {
            if (attachment.File?.HasAnyRevision() != true)
                return null;
            var revision = attachment.File.GetLatestRevision();
            return ExtractText(revision.FileName ?? attachment.Name, revision.Content);
        }
        catch (Exception ex)
        {
            App.Log.Warning($"FileUtils: the attachment '{attachment.Name}' could not be read ({ex.Message}).");
            return null;
        }
    }

    private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    internal static string ExtractDocx(byte[] content)
    {
        using var stream = new System.IO.MemoryStream(content);
        using var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read);
        var entry = zip.GetEntry("word/document.xml");
        if (entry == null)
            return null;

        var sb = new StringBuilder();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var tableDepth = 0;
        var inText = false;
        using var reader = System.Xml.XmlReader.Create(entry.Open(), new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
        while (reader.Read())
        {
            var target = tableDepth > 0 ? cell : sb;
            if (inText && (reader.NodeType == System.Xml.XmlNodeType.Text || reader.NodeType == System.Xml.XmlNodeType.SignificantWhitespace
                           || reader.NodeType == System.Xml.XmlNodeType.Whitespace))
            {
                target.Append(reader.Value);
                continue;
            }
            if (reader.NamespaceURI != WordNs)
                continue;
            if (reader.NodeType == System.Xml.XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "t":
                        inText = !reader.IsEmptyElement;
                        break;
                    case "tab": target.Append('\t'); break;
                    case "br":
                    case "cr": target.Append(tableDepth > 0 ? ' ' : '\n'); break;
                    case "tbl": if (!reader.IsEmptyElement) tableDepth++; break;
                }
            }
            else if (reader.NodeType == System.Xml.XmlNodeType.EndElement)
            {
                switch (reader.LocalName)
                {
                    case "t": inText = false; break;
                    case "p":
                        if (tableDepth > 0) cell.Append(' ');
                        else sb.Append('\n');
                        break;
                    case "tc":
                        cells.Add(cell.ToString().Trim());
                        cell.Clear();
                        break;
                    case "tr":
                        sb.Append(string.Join(" | ", cells)).Append('\n');
                        cells.Clear();
                        break;
                    case "tbl": tableDepth = Math.Max(0, tableDepth - 1); break;
                }
            }
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), "\n{3,}", "\n\n").Trim();
    }

    internal static string SafeExtension(string fileName)
    {
        try
        {
            return (System.IO.Path.GetExtension(fileName ?? "") ?? "").ToLowerInvariant();
        }
        catch (Exception)
        {
            return "";
        }
    }
}
