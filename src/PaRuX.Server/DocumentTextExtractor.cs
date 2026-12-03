using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ExcelDataReader;
using Ppt = DocumentFormat.OpenXml.Presentation;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

/// <summary>
/// Server-side document text extraction. The desktop attachment extractor is separate.
/// The classic RAG cache versions presentation output with this server parser's semantics.
/// </summary>
public static class DocumentTextExtractor
{
    public const int MaximumCharacters = 120000;

    public static bool IsTextDocument(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".txt" or ".md" or ".csv" or ".tsv"
            or ".json" or ".xml" or ".yaml" or ".yml"
            or ".log" or ".cs" or ".js" or ".ts"
            or ".tsx" or ".jsx" or ".py" or ".ps1"
            or ".sql" or ".html" or ".css";
    }

    public static bool CanExtract(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return IsTextDocument(path) || extension is ".docx" or ".xlsx" or ".xls" or ".xlsb" or ".pptx";
    }

    public static Task<string> ExtractAsync(string path, CancellationToken ct) =>
        Task.Run(() => Extract(path, ct), ct);

    /// <summary>
    /// The synchronous body, exposed because callers that are already on a background thread - the
    /// desktop-integration readers walking a folder of documents - would otherwise wrap a Task.Run
    /// only to block on it immediately.
    /// </summary>
    public static string Extract(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string extension = Path.GetExtension(path).ToLowerInvariant();
        string text;
        if (IsTextDocument(path)) text = ReadTextCapped(path);
        else if (extension == ".docx") text = ExtractWord(path);
        else if (extension == ".pptx") text = ExtractPresentation(path, ct);
        else if (extension is ".xls" or ".xlsx" or ".xlsb") text = ExtractWorkbook(path, ct);
        else throw new InvalidDataException("This document format is not supported.");
        if (text.Length > MaximumCharacters)
            text = text[..MaximumCharacters] + "\n[Document truncated at 120,000 characters]";
        return text;
    }

    private static string ReadTextCapped(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, true);
        char[] buffer = new char[MaximumCharacters + 1];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = reader.Read(buffer, total, buffer.Length - total);
            if (read == 0) break;
            total += read;
        }
        return new string(buffer, 0, total);
    }

    private static string ExtractWord(string path)
    {
        using WordprocessingDocument document = WordprocessingDocument.Open(path, false);
        var builder = new StringBuilder();
        foreach (Paragraph paragraph in document.MainDocumentPart?.Document?.Body?.Descendants<Paragraph>() ?? Enumerable.Empty<Paragraph>())
        {
            string value = paragraph.InnerText.Trim();
            if (!string.IsNullOrWhiteSpace(value)) builder.AppendLine(value);
        }
        return builder.ToString();
    }

    private static string ExtractPresentation(string path, CancellationToken ct)
    {
        using PresentationDocument document = PresentationDocument.Open(path, false);
        var deck = document.PresentationPart;
        var presentation = deck?.Presentation;
        if (deck == null || presentation == null) throw new InvalidDataException("This presentation has no slide manifest.");
        var lists = presentation.Elements<Ppt.SlideIdList>().Take(2).ToArray();
        if (lists.Length == 0) return string.Empty;
        if (lists.Length != 1) throw new InvalidDataException("This presentation has more than one slide list.");

        // Resolve the complete ordered live list before reading any slide text. A slide
        // relationship that is not listed here is not a current slide. Do not read notes.
        var live = new List<SlidePart>();
        var seen = new HashSet<Uri>();
        var ids = new HashSet<uint>();
        foreach (var item in lists[0].Elements<Ppt.SlideId>())
        {
            ct.ThrowIfCancellationRequested();
            string? id = item.RelationshipId?.Value;
            if (string.IsNullOrWhiteSpace(id) || item.Id?.Value is not uint slideId || !ids.Add(slideId) ||
                !deck.TryGetPartById(id, out var linked) || linked is not SlidePart part || !seen.Add(part.Uri))
                throw new InvalidDataException("This presentation has an unresolved or repeated slide.");
            live.Add(part);
        }

        var builder = new StringBuilder();
        for (int position = 0; position < live.Count; position++)
        {
            ct.ThrowIfCancellationRequested();
            var slide = live[position].Slide ?? throw new InvalidDataException("This presentation has an unreadable slide.");
            // Read only the unqualified XML Schema boolean, including both standard lexical forms.
            string? show = slide.GetAttributes().FirstOrDefault(attr => string.IsNullOrEmpty(attr.NamespaceUri) && attr.LocalName == "show").Value;
            if (show?.Trim() is not (null or "1" or "true")) continue;
            builder.AppendLine("[Slide " + (position + 1) + "]");
            bool truncated = false, unverifiedDrawing = false;
            PresentationExtractor.WriteOwnedDrawingText(slide, builder, MaximumCharacters,
                ref truncated, ref unverifiedDrawing, ct);
            if (builder.Length >= MaximumCharacters || truncated) break;
        }
        return builder.ToString();
    }

    private static string ExtractWorkbook(string path, CancellationToken ct)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using IExcelDataReader reader = ExcelReaderFactory.CreateReader(stream);
        var builder = new StringBuilder();
        do
        {
            builder.AppendLine("[Sheet: " + reader.Name + "]");
            int rows = 0;
            while (rows++ < 1000 && reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                int fields = Math.Min(reader.FieldCount, 100);
                string[] values = new string[fields];
                for (int i = 0; i < fields; i++) values[i] = reader.GetValue(i)?.ToString() ?? string.Empty;
                builder.AppendLine(string.Join("\t", values));
                if (builder.Length >= MaximumCharacters) return builder.ToString();
            }
        } while (reader.NextResult());
        return builder.ToString();
    }
}
