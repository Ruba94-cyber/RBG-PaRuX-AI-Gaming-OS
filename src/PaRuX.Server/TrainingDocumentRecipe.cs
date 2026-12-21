using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using UglyToad.PdfPig;

namespace PaRuX.Server;

/// <summary>
/// Turns a local PDF / DOCX / text document into a continued-pretraining dataset (<c>{"text": ...}</c> rows) with a
/// preview before anything is written. It teaches a model the document's wording and facts; it does NOT invent
/// question/answer pairs (that needs a model and human review, which PaRuX does not claim here). Scanned PDFs have no
/// text layer and are refused rather than OCR-guessed. Output goes only under PaRuX-managed data, never beside the
/// source.
/// </summary>
public static class TrainingDocumentRecipe
{
    internal const int MaxPdfPages = 400;
    internal const int MaxPdfCharacters = 1_000_000;
    internal const long MaxSourceBytes = 64L * 1024 * 1024;
    internal const int MaxRows = 20_000;
    internal const int MinimumCharacters = 200;
    private const int PreviewRows = 5;
    private const int PreviewChars = 400;

    public static async Task<TrainingDocumentRecipePreview> BuildAsync(
        TrainingDocumentRecipeRequest request, string? outputRoot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if ((!request.PreviewOnly && request.ExpectedPreviewSha256 is null)
            || (request.ExpectedPreviewSha256 is { } expected && !VerifiedDownload.IsValidSha256(expected)))
            throw new InvalidDataException("A valid preview SHA-256 is required to save a reviewed document recipe.");
        if (string.IsNullOrWhiteSpace(request.SourcePath) || !File.Exists(request.SourcePath))
            throw new FileNotFoundException("Select a real local document first.", request.SourcePath);
        string path = Path.GetFullPath(request.SourcePath);
        if (new FileInfo(path).Length > MaxSourceBytes)
            throw new InvalidDataException("Document recipe inputs are limited to 64 MiB.");
        if (request.ChunkCharacters is < 500 or > 8000) throw new InvalidDataException("chunkCharacters must be between 500 and 8000.");
        if (request.OverlapCharacters < 0 || request.OverlapCharacters > request.ChunkCharacters / 2)
            throw new InvalidDataException("overlapCharacters must be between 0 and half of chunkCharacters.");

        string extension = Path.GetExtension(path).ToLowerInvariant();
        bool truncated = false;
        string text = await Task.Run(() =>
        {
            if (extension == ".pdf") return ExtractPdf(path, ct, out truncated);
            if (!DocumentTextExtractor.CanExtract(path) || extension is ".xlsx" or ".xlsm" or ".xls" or ".xlsb" or ".pptx")
                throw new InvalidDataException("Document recipes accept PDF, DOCX, TXT, MD, CSV and JSON documents.");
            string extracted = DocumentTextExtractor.Extract(path, ct);
            truncated = extracted.EndsWith("[Document truncated at 120,000 characters]", StringComparison.Ordinal);
            return extracted;
        }, ct).ConfigureAwait(false);

        return await WriteReviewedRowsAsync(request, outputRoot, extension, text, truncated, null, ct).ConfigureAwait(false);
    }

    internal static async Task<TrainingPdfPagesRecipePreview> BuildPdfPagesAsync(
        TrainingPdfPagesRecipeRequest request, string? outputRoot, CancellationToken ct,
        Func<string, CancellationToken, byte[]>? fixtureRead = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.FirstPage < 1 || request.LastPage < request.FirstPage
            || (long)request.LastPage - request.FirstPage + 1 > MaxPdfPages)
            throw new InvalidDataException("Choose a valid inclusive range of up to 400 physical PDF pages.");
        if (request.PreviewOnly ? request.ExpectedPreviewSha256 is not null || request.ExpectedSelectionSha256 is not null
            : !VerifiedDownload.IsValidSha256(request.ExpectedPreviewSha256) || !VerifiedDownload.IsValidSha256(request.ExpectedSelectionSha256))
            throw new InvalidDataException("The selected PDF pages require a new verified preview before saving.");
        if (request.SourcePath.Length > 1024 || !Path.IsPathFullyQualified(request.SourcePath)
            || !string.Equals(Path.GetFullPath(request.SourcePath), request.SourcePath, StringComparison.Ordinal)
            || !string.Equals(Path.GetExtension(request.SourcePath), ".pdf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose an exact ordinary local PDF.");
        if (fixtureRead is not null && outputRoot is null)
            throw new InvalidOperationException("Synthetic PDF recipe fixtures require separate managed storage.");

        int first = request.FirstPage;
        int last = request.LastPage;
        string path = request.SourcePath;
        bool previewOnly = request.PreviewOnly;
        string? expectedRows = request.ExpectedPreviewSha256;
        string? expectedScope = request.ExpectedSelectionSha256;
        _ = new UTF8Encoding(false, true).GetByteCount(path);
        var (text, pages, sourceDigest) = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            byte[] snapshot = fixtureRead is null ? SnapshotLocalPdf(path, ct) : fixtureRead(path, ct);
            if (snapshot.LongLength is < 1 or > MaxSourceBytes)
                throw new InvalidDataException("Choose a complete local PDF of at most 64 MiB.");
            ct.ThrowIfCancellationRequested();
            string heldDigest = Convert.ToHexString(SHA256.HashData(snapshot)).ToLowerInvariant();
            return ExtractPdfPages(snapshot, first, last, ct, heldDigest);
        }, ct).ConfigureAwait(false);

        string? scope = null;
        var documentRequest = new TrainingDocumentRecipeRequest
        {
            PreviewOnly = previewOnly, ExpectedPreviewSha256 = expectedRows
        };
        var recipe = await WriteReviewedRowsAsync(documentRequest, outputRoot, ".pdf", text, false, digest =>
        {
            // Fixed schema and strict range bind even two different page ranges with identical text.
            byte[] evidence = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = "local-pdf-pages-v1", path, first, last, pages, sourceDigest, rows = digest
            });
            scope = Convert.ToHexString(SHA256.HashData(evidence)).ToLowerInvariant();
            if (!previewOnly && !string.Equals(scope, expectedScope, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The PDF or selected physical pages changed after preview. Review the current selection before saving.");
        }, ct).ConfigureAwait(false);

        return new TrainingPdfPagesRecipePreview
        {
            FirstPage = first, LastPage = last, DocumentPageCount = pages, Recipe = recipe, SelectionSha256 = scope!
        };
    }

    private static byte[] SnapshotLocalPdf(string path, CancellationToken ct)
    {
        string? parent = Path.GetDirectoryName(path);
        if (parent is null || !OperatingSystem.IsWindows())
            throw new InvalidDataException("Exact local PDF selection requires Windows and an ordinary local folder.");
        return LocalDepthPackStorage.ReadExactOfficeTextDocument(parent, path, (int)MaxSourceBytes, ct, (stream, _) =>
        {
            long length = stream.Length;
            if (length is < 1 or > MaxSourceBytes) return null;
            byte[] bytes = new byte[(int)length];
            for (int offset = 0; offset < bytes.Length;)
            {
                ct.ThrowIfCancellationRequested();
                int read = stream.Read(bytes.AsSpan(offset, Math.Min(bytes.Length - offset, 64 * 1024)));
                if (read == 0) return null;
                offset += read;
            }
            return stream.ReadByte() == -1 ? bytes : null;
        }) ?? throw new InvalidDataException("The selected PDF is unavailable, changed, or is not an ordinary local file.");
    }

    private static (string Text, int Pages, string SourceDigest) ExtractPdfPages(byte[] snapshot,
        int first, int last, CancellationToken ct, string sourceDigest)
    {
        using PdfDocument pdf = Read(() => PdfDocument.Open(snapshot));
        int pages = Read(() => pdf.NumberOfPages);
        if (last > pages) throw new InvalidDataException("The selected range extends beyond the PDF's physical pages.");
        var text = new StringBuilder();
        for (int page = first; ; page++)
        {
            ct.ThrowIfCancellationRequested();
            string pageText = Read(() => pdf.GetPage(page).Text);
            if (pageText.Length > MaxPdfCharacters - text.Length - 2)
                throw new InvalidDataException("The selected PDF pages exceed the extraction limit. Review a smaller range.");
            text.Append(pageText).Append("\n\n");
            if (page == last) break;
        }
        return (text.ToString(), pages, sourceDigest);

        static T Read<T>(Func<T> read)
        {
            try { return read(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidDataException("The selected PDF pages could not be read (damaged or encrypted).");
            }
        }
    }

    private static async Task<TrainingDocumentRecipePreview> WriteReviewedRowsAsync(
        TrainingDocumentRecipeRequest request, string? outputRoot, string extension, string text, bool truncated,
        Action<string>? verifySelection, CancellationToken ct)
    {
        text = Normalize(text);
        if (text.Length < MinimumCharacters)
            throw new InvalidDataException(extension == ".pdf"
                ? "No usable text was found. A scanned PDF has no text layer; run OCR on it first. Nothing was written."
                : "The document has too little text to train on. Nothing was written.");

        List<string> chunks = Chunk(text, request.ChunkCharacters, request.OverlapCharacters);
        if (chunks.Count > MaxRows) throw new InvalidDataException("The document produces more than 20,000 rows. Split it first.");
        byte[] bytes = Encoding.UTF8.GetBytes(string.Join("\n", chunks.Select(c => JsonSerializer.Serialize(new { text = c }))) + "\n");
        ct.ThrowIfCancellationRequested();
        string digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (request.ExpectedPreviewSha256 is { } approved && !string.Equals(approved, digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The prepared document rows changed after preview. Review the current document before saving.");
        verifySelection?.Invoke(digest);
        ct.ThrowIfCancellationRequested();

        var result = new TrainingDocumentRecipePreview
        {
            SourceFormat = extension.TrimStart('.'),
            ExtractedCharacters = text.Length,
            Rows = chunks.Count,
            Truncated = truncated,
            PreviewSha256 = digest,
            Preview = chunks.Take(PreviewRows).Select(c => c.Length <= PreviewChars ? c : c[..PreviewChars] + "...").ToList(),
            Note = "Continued-pretraining rows only; no question/answer pairs were generated."
                + (truncated ? " The document exceeded the extraction limit. Split it before saving a training dataset." : string.Empty)
        };
        if (request.PreviewOnly) return result;
        if (truncated) throw new InvalidDataException("The document exceeded the extraction limit. Split it before saving a training dataset.");

        string root = outputRoot ?? Path.Combine(PaRuXDataRoot.Path, "datasets", "training-recipes");
        Directory.CreateDirectory(root);
        string destination = Path.Combine(root, Guid.NewGuid().ToString("N") + ".continued-pretraining.jsonl");
        string staging = destination + ".tmp";
        bool ownsStage = false;
        try
        {
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64 * 1024, useAsync: true))
            {
                ownsStage = true;
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            string actual;
            await using (FileStream stream = File.OpenRead(staging))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
            if (!string.Equals(actual, digest, StringComparison.Ordinal))
                throw new InvalidDataException("The staged document recipe did not match its verified preview.");
            ct.ThrowIfCancellationRequested();
            File.Move(staging, destination);
            result.TrainJsonlPath = destination;
            result.Sha256 = digest;
            return result;
        }
        finally
        {
            if (ownsStage)
                try { File.Delete(staging); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string ExtractPdf(string path, CancellationToken ct, out bool truncated)
    {
        truncated = false;
        var builder = new StringBuilder();
        try
        {
            using PdfDocument pdf = PdfDocument.Open(path);
            int pages = 0;
            foreach (var page in pdf.GetPages())
            {
                ct.ThrowIfCancellationRequested();
                if (++pages > MaxPdfPages) { truncated = true; break; }
                string pageText = page.Text;
                if (pageText.Length > MaxPdfCharacters - builder.Length - 2)
                {
                    truncated = true;
                    break;
                }
                builder.Append(pageText).Append("\n\n");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidDataException("The PDF could not be read (damaged or encrypted).");
        }
        return builder.ToString();
    }

    internal static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        int blank = 0;
        foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string line = new string(raw.Where(ch => !char.IsControl(ch) || ch == '\t').ToArray()).Trim();
            if (line.Length == 0) { if (++blank <= 1 && builder.Length > 0) builder.Append('\n'); continue; }
            blank = 0;
            builder.Append(line).Append('\n');
        }
        return builder.ToString().Trim();
    }

    /// <summary>Splits on paragraph, then sentence, then hard boundaries so a row ends on natural text when possible.</summary>
    internal static List<string> Chunk(string text, int size, int overlap)
    {
        var chunks = new List<string>();
        int start = 0;
        while (start < text.Length)
        {
            int end = Math.Min(text.Length, start + size);
            if (end < text.Length)
            {
                int window = Math.Max(start + size / 2, start + 1);
                int cut = text.LastIndexOf("\n\n", end - 1, end - window, StringComparison.Ordinal);
                if (cut < window) cut = text.LastIndexOf(". ", end - 1, end - window, StringComparison.Ordinal) + 1;
                if (cut >= window) end = Math.Min(text.Length, cut + 1);
            }
            string chunk = text[start..end].Trim();
            if (chunk.Length > 0) chunks.Add(chunk);
            if (end >= text.Length) break;
            start = Math.Max(end - overlap, start + 1);
        }
        return chunks;
    }
}
