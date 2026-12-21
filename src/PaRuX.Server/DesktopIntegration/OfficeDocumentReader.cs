using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server.DesktopIntegration;

/// <summary>
/// Reads Word, Excel and PowerPoint documents out of a folder the user chose, so PaRuX can answer
/// from the reports, spreadsheets and decks they already have.
///
/// PPTX, PDF text layers and RTF use bounded managed projections on the held local file, without
/// Office, OCR or fallback. Other Office formats retain the existing standalone text extractor.
///
/// Temporary and lock files are skipped by name. Word and Excel leave "~$report.docx" beside an open
/// document - a tiny owner-metadata file, not a document - and reading it back to the user as an
/// empty untitled report is exactly the sort of noise that makes people distrust the whole feature.
/// </summary>
internal static class OfficeDocumentReader
{
    private static readonly string[] Extensions =
        { ".docx", ".xlsx", ".xls", ".xlsb", ".pptx", ".pdf", ".rtf" };

    private const int MaximumPdfTextPages = 128;
    internal delegate DesktopItem? HeldOfficeRead(string root, string path, int maximumBytes, CancellationToken ct,
        Func<Stream, DateTimeOffset, DesktopItem?> projection);

    internal static IEnumerable<DesktopItem> Read(string sourceId, string root, DesktopReadLimits limits,
        CancellationToken ct = default, HeldOfficeRead? heldRead = null)
    {
        var items = new List<DesktopItem>();
        if (!Directory.Exists(root)) return items;

        int scanned = 0;
        foreach (var (path, eligible) in EnumerateDocuments(root, ct))
        {
            if (++scanned > limits.MaxFilesScanned) break;
            if (items.Count >= limits.MaxItems) break;
            ct.ThrowIfCancellationRequested();
            // Count the same legacy candidates even when they cannot be opened
            // as held documents; denied aliases must not sidestep the scan cap.
            if (!eligible) continue;

            DesktopItem? item = ReadFile(sourceId, root, path, limits, ct, heldRead);
            if (item != null) items.Add(item);
        }
        return items;
    }

    private static DesktopItem? ReadFile(string sourceId, string root, string path, DesktopReadLimits limits,
        CancellationToken ct, HeldOfficeRead? heldRead)
    {
        if (IsTemporary(path)) return null;
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".pdf" or ".rtf" or ".pptx")
            return ReadHeldProjection(sourceId, root, path, extension, limits, ct,
                heldRead ?? LocalDepthPackStorage.ReadExactOfficeTextDocument<DesktopItem>);

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > limits.MaxFileBytes) return null;
            if (!DocumentTextExtractor.CanExtract(path)) return null;

            string text = DocumentTextExtractor.Extract(path, ct);
            if (string.IsNullOrWhiteSpace(text)) return null;

            return new DesktopItem(
                sourceId,
                DesktopItem.KindDocument,
                path,
                Path.GetFileNameWithoutExtension(path),
                DescribeKind(path),
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                text.Length <= limits.MaxBodyCharacters ? text.Trim() : text[..limits.MaxBodyCharacters].Trim() + "…",
                path);
        }
        catch (OperationCanceledException) { throw; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        // A corrupt or password-protected document is one document PaRuX cannot read, not a reason
        // to abandon the folder.
        catch (InvalidDataException) { return null; }
        catch (Exception ex) when (ex is FormatException or NotSupportedException) { return null; }
    }

    private static DesktopItem? ReadHeldProjection(string sourceId, string root, string path, string extension,
        DesktopReadLimits limits, CancellationToken ct, HeldOfficeRead hold)
    {
        if (limits.MaxFileBytes <= 0 || limits.MaxBodyCharacters <= 0) return null;
        int maximumBytes = Math.Min(limits.MaxFileBytes, DesktopReadLimits.Default.MaxFileBytes);
        int maximumBody = Math.Min(limits.MaxBodyCharacters, DesktopReadLimits.Default.MaxBodyCharacters);
        var extraction = new ExtractionLimits(MaxCharacters: maximumBody + 1, MaxStructuredFileBytes: maximumBytes);
        try
        {
            return hold(root, path, maximumBytes, ct, (stream, lastWrite) =>
            {
                ct.ThrowIfCancellationRequested();
                if (!stream.CanRead || !stream.CanSeek || stream.Position != 0 || stream.Length <= 0
                    || stream.Length > maximumBytes) return null;
                ExtractedDocument document;
                bool pdfPageLimitReached = false;
                if (extension == ".pdf")
                    document = new PdfExtractor().ReadHeldTextLayer(stream, path, extraction, MaximumPdfTextPages, ct,
                        out pdfPageLimitReached);
                else
                {
                    var sink = new ExtractionSink(extraction, ct);
                    if (extension == ".pptx")
                    {
                        if (!ArchivePresentationTextReader.ReadHeldOfficePresentation(stream, sink)) return null;
                        document = sink.Build(path, "desktop-held-pptx-slides-v1");
                    }
                    else
                    {
                        RtfExtractor.ReadHeldConnector(stream, sink);
                        document = sink.Build(path, RtfExtractor.CurrentName);
                    }
                }

                ct.ThrowIfCancellationRequested();
                if (document.Tier != DocumentTier.Structured) return null;
                string body = document.FullText.Trim();
                bool truncated = document.Truncated || body.Length > maximumBody;
                if (body.Length > maximumBody)
                    body = body[..maximumBody].TrimEnd();
                if (truncated && body.Length > 0 && char.IsHighSurrogate(body[^1]))
                    body = body[..^1].TrimEnd();
                if (string.IsNullOrWhiteSpace(body)) return null;
                if (truncated) body += "…";
                string kind = pdfPageLimitReached
                    ? $"PDF (text excerpt; up to {MaximumPdfTextPages} pages)"
                    : DescribeKind(path);
                return new DesktopItem(sourceId, DesktopItem.KindDocument, path, Path.GetFileNameWithoutExtension(path),
                    kind, lastWrite, body, path)
                {
                    CompletePresentationSlides = extension == ".pptx"
                        ? Array.AsReadOnly(document.Segments.Select(segment => segment.Text).ToArray())
                        : null
                };
            });
        }
        // Managed readers can throw format-specific errors. One unconfirmed
        // document never replaces the other results and no parser text is logged.
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    /// <summary>Word and Excel's "~$" owner files, and anything hidden, are bookkeeping rather than
    /// documents.</summary>
    internal static bool IsTemporary(string path)
    {
        string name = Path.GetFileName(path);
        return name.StartsWith("~$", StringComparison.Ordinal)
            || name.StartsWith('.')
            || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    private static string DescribeKind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".docx" => "Word document",
        ".xlsx" or ".xls" or ".xlsb" => "Excel workbook",
        ".pptx" => "PowerPoint presentation",
        ".pdf" => "PDF",
        ".rtf" => "Rich text document",
        _ => "Document"
    };

    private static IEnumerable<(string Path, bool Eligible)> EnumerateDocuments(string root, CancellationToken ct)
    {
        // Preserve the established classic reader's enumeration. The new
        // held formats are never yielded through an observed redirected or
        // deferred ancestor, even when that legacy walk sees such an alias.
        var pending = new Stack<(string Directory, bool OrdinaryForHeldRead)>();
        pending.Push((root, IsOrdinaryEntry(root, directory: true)));

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (directory, ordinaryForHeldRead) = pending.Pop();

            string[] subdirectories;
            try { subdirectories = Directory.GetDirectories(directory); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (string subdirectory in subdirectories)
            {
                string name = Path.GetFileName(subdirectory);
                if (name.StartsWith('.')) continue;
                pending.Push((subdirectory, ordinaryForHeldRead && IsOrdinaryEntry(subdirectory, directory: true)));
            }

            string[] files;
            try { files = Directory.GetFiles(directory); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (string file in files)
            {
                string extension = Path.GetExtension(file);
                if (!Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) continue;
                bool heldFormat = extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".rtf", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase);
                yield return (file, !heldFormat || ordinaryForHeldRead && IsOrdinaryEntry(file, directory: false));
            }
        }
    }
    private static bool IsOrdinaryEntry(string path, bool directory)
    {
        try { return LocalDepthPackStorage.IsOrdinaryOfficeEnumerationEntry(File.GetAttributes(path), directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }
}
