using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ExcelDataReader;
using PaRuX.Documents;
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
        return IsTextDocument(path) || extension is ".docx" or ".xlsx" or ".xlsm" or ".xls" or ".xlsb" or ".pptx";
    }

    // RAG reads the existing current-content Word projection, not the VBA part.
    // Other callers retain their existing document-format admission.
    internal static bool CanExtractForRag(string path) => CanExtract(path)
        || Path.GetExtension(path).Equals(".docm", StringComparison.OrdinalIgnoreCase);

    internal static Task<string> ExtractForRagAsync(string path, CancellationToken ct) =>
        Task.Run(() => Extract(path, ct, allowMacroWord: true), ct);

    public static Task<string> ExtractAsync(string path, CancellationToken ct) =>
        Task.Run(() => Extract(path, ct), ct);

    /// <summary>
    /// The synchronous body, exposed because callers that are already on a background thread - the
    /// desktop-integration readers walking a folder of documents - would otherwise wrap a Task.Run
    /// only to block on it immediately.
    /// </summary>
    public static string Extract(string path, CancellationToken ct) => Extract(path, ct, allowMacroWord: false);

    private static string Extract(string path, CancellationToken ct, bool allowMacroWord)
    {
        ct.ThrowIfCancellationRequested();
        string extension = Path.GetExtension(path).ToLowerInvariant();
        string text;
        if (IsTextDocument(path)) text = ReadTextCapped(path);
        else if (extension == ".docx" || (allowMacroWord && extension == ".docm")) text = ExtractWord(path, ct);
        else if (extension == ".pptx") text = PresentationSdkText.ExtractWithoutNotes(path, MaximumCharacters, ct);
        else if (extension is ".xls" or ".xlsx" or ".xlsm" or ".xlsb") text = ExtractWorkbook(path, ct);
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

    private static string ExtractWord(string path, CancellationToken ct)
    {
        using WordprocessingDocument document = WordprocessingDocument.Open(path, false);
        var builder = new StringBuilder();
        if (document.MainDocumentPart?.Document?.Body is not { } body) return string.Empty;
        foreach (Paragraph paragraph in WordCurrentText.CurrentSubtree(body, ct).OfType<Paragraph>())
        {
            string value = WordCurrentText.Read(paragraph, ct).Trim();
            if (!string.IsNullOrWhiteSpace(value)) builder.AppendLine(value);
        }
        return builder.ToString();
    }

    private static string ExtractWorkbook(string path, CancellationToken ct)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using IExcelDataReader reader = ExcelReaderFactory.CreateReader(stream);
        var builder = new StringBuilder();
        // Read the cell data only. Macro-enabled OOXML follows the same visibility policy;
        // the stream parser never opens Excel or runs workbook code.
        bool visibleSheetsOnly = Path.GetExtension(path).ToLowerInvariant() is ".xlsx" or ".xlsm";
        do
        {
            ct.ThrowIfCancellationRequested();
            if (visibleSheetsOnly && reader.VisibleState is not (null or "visible")) continue;
            builder.AppendLine("[Sheet: " + reader.Name + "]");
            int rows = 0;
            bool[]? visibleColumns = null;
            while (rows++ < 1000 && reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (visibleSheetsOnly && !(reader.RowHeight > 0)) continue;
                int fields = Math.Min(reader.FieldCount, 100);
                if (visibleSheetsOnly && (visibleColumns is null || visibleColumns.Length != fields))
                {
                    visibleColumns = new bool[fields];
                    for (int i = 0; i < fields; i++) visibleColumns[i] = reader.GetColumnWidth(i) > 0;
                }
                string[] values = new string[fields];
                for (int i = 0; i < fields; i++)
                    values[i] = visibleColumns is null || visibleColumns[i] ? reader.GetValue(i)?.ToString() ?? string.Empty : string.Empty;
                builder.AppendLine(string.Join("\t", values));
                if (builder.Length >= MaximumCharacters) return builder.ToString();
            }
        } while (reader.NextResult());
        return builder.ToString();
    }
}
