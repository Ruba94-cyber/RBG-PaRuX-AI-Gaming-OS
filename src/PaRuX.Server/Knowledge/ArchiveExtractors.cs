using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Readers;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace PaRuX.Server.Knowledge;

/// <summary>
/// Archive containers (zip, tar, tar.gz/tgz, gz, 7z): lists entries and indexes text-like / supported entries under
/// virtual paths "archive.zip!inner/path". Nothing is written to disk. The limits govern PaRuX's member reads and
/// output; they do not cap a decoder's internal allocations or 7z encoded-header parsing.
/// </summary>
internal sealed class ArchiveExtractor : StreamExtractor
{
    private static readonly IReadOnlySet<string> Exts = Set(".zip", ".tar", ".gz", ".tgz", ".7z");
    private const int MaxDepth = 2;
    private const int MaxEntries = 20_000;
    private const int MaxListed = 5_000;
    private const int MaxRatio = 200;
    private const int MaxPdfPages = 256;

    internal const string LegacyName = "archive";
    internal const string VisibilityOnlyName = "archive-visible-workbook-v2";
    internal const string TypedMembersName = "archive-typed-members-v3";
    internal const string VisibleSlidesName = "archive-visible-presentation-v4";
    internal const string VisibleShapesName = "archive-visible-shapes-v5";
    internal const string PriorAttachmentName = "archive-visible-attachments-v6";
    internal const string PriorMiniLegacySlidesName = "archive-visible-legacy-slides-v7";
    internal const string PriorRegularLegacySlidesName = "archive-visible-legacy-regular-v8";
    // These versions keep their additive legacy-slide eligibility when no older
    // Word body passages are present (see KnowledgeIndex).
    internal const string PriorSafeStoredLegacyName = "archive-visible-legacy-mail-v9";
    internal const string PriorSafeDeflatedLegacyName = "archive-visible-legacy-deflate-v10";
    internal const string PriorSafeExpandedLegacyName = "archive-visible-legacy-root-names-v11";
    internal const string PriorSafeUtf8LegacyName = "archive-visible-legacy-utf8-root-v12";
    internal const string PriorDosLegacyName = "archive-visible-legacy-dos-root-v13";
    internal const string PriorWordRunsName = "archive-visible-word-runs-v14";
    internal const string CurrentName = "archive-unique-open-document-root-v15";
    public override string Name => CurrentName;
    internal static bool IsArchivePath(string path) => Exts.Contains(Path.GetExtension(path));

    protected override IReadOnlySet<string> Extensions => Exts;

    internal static bool NeedsContentRefresh(string path, string storedExtractor) =>
        IsWithheldVersion(storedExtractor) && Exts.Contains(Path.GetExtension(path));

    internal static bool IsWithheldVersion(string? storedExtractor) =>
        storedExtractor is LegacyName or VisibilityOnlyName or TypedMembersName or VisibleSlidesName or VisibleShapesName
            or PriorAttachmentName or PriorMiniLegacySlidesName or PriorRegularLegacySlidesName;

    internal sealed record Item(string Name, long Size, long CompressedSize, bool IsDirectory, bool IsLink,
        Func<Stream> Open, Action? CancelBeforeDrain = null, bool IndependentSevenZipMember = false);

    /// <summary>Normalises an entry name; null when it is rooted, drive-qualified, contains "..", control characters or is too long.</summary>
    internal static string? Normalize(string name)
    {
        name = name.Replace('\\', '/');
        if (name.Length == 0 || name.Length > 1024 || name.StartsWith('/') || name.Contains(':') || name.Any(char.IsControl)) return null;
        var parts = new List<string>();
        foreach (string p in name.Split('/'))
        {
            if (p == "..") return null;
            if (p.Length == 0 || p == ".") continue;
            parts.Add(p);
        }
        return parts.Count == 0 ? null : string.Join("/", parts);
    }

    private static bool IsSmallZipCandidate(string path, long length) =>
        length is > 0 and <= LegacyPptStoredZipMemberProof.MaximumZipBytes &&
        Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    internal static bool NeedsAdditiveLegacyRefresh(string? storedExtractor, string path, long length,
        ExtractionLimits limits, CancellationToken ct)
    {
        LegacyPptZipProjectionEpoch? epoch = storedExtractor switch
        {
            PriorSafeStoredLegacyName => LegacyPptZipProjectionEpoch.StoredAscii,
            PriorSafeDeflatedLegacyName => LegacyPptZipProjectionEpoch.DeflatedAscii,
            PriorSafeExpandedLegacyName => LegacyPptZipProjectionEpoch.ExpandedAscii,
            PriorSafeUtf8LegacyName => LegacyPptZipProjectionEpoch.WesternUtf8,
            _ => null
        };
        if (epoch is not { } previous || length > limits.MaxStructuredFileBytes ||
            !IsSmallZipCandidate(path, length)) return false;
        ct.ThrowIfCancellationRequested();
        try
        {
            // No streaming payload read here; only the metadata regions for the exact candidate.
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.RandomAccess);
            return LegacyPptStoredZipMemberProof.ReadRootMemberHeaders(input, length, ct) is { } headers &&
                headers.IsAdditiveCandidate(previous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // A hint failure does not change any previous row or search eligibility.
        }
    }

    private static readonly ArchiveWorkerSupervisor SolidSevenZipSupervisor = new();

    internal static ExtractedDocument ExtractSevenZipBytesInWorker(ReadOnlyMemory<byte> archiveBytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(archiveBytes.ToArray(), writable: false);
        var sink = new ExtractionSink(new ExtractionLimits(), ct);
        new ArchiveExtractor().ReadInternal(stream, "archive.7z", sink, inContainedWorker: true);
        return sink.Build("archive.7z", CurrentName);
    }

    public override void Read(Stream stream, string fileName, ExtractionSink sink) =>
        ReadInternal(stream, fileName, sink, inContainedWorker: false);

    internal override void ReadOwned(ArchiveSourceLifetime source, string fileName, ExtractionSink sink) =>
        ReadInternal(source.Stream, fileName, sink, inContainedWorker: false, owner: source);

    private void ReadInternal(Stream stream, string fileName, ExtractionSink sink, bool inContainedWorker,
        ArchiveSourceLifetime? owner = null)
    {
        if (sink.ArchiveDepth == 0 && sink.Prefix == null && sink.ArchiveMemberPath.IsDefaultOrEmpty &&
            stream.CanSeek && IsSmallZipCandidate(fileName, stream.Length) && TryReadLegacySlides(stream, fileName, sink))
            return;
        if (!inContainedWorker && fileName.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) &&
            TryHandleSolidSevenZipInContainedWorker(stream, fileName, sink, owner))
            return;
        ReadMembers(fileName, sink, visit => Walk(stream, fileName, sink, visit));
    }

    private static bool TryHandleSolidSevenZipInContainedWorker(Stream stream, string fileName, ExtractionSink sink,
        ArchiveSourceLifetime? owner)
    {
        if (!stream.CanSeek) return false;
        long savedPos = stream.Position;
        bool isSolid = false;
        var headerEntries = new List<(string SafeName, long Size)>();
        try
        {
            stream.Position = 0;
            using IArchive archive = ArchiveFactory.OpenArchive(stream, new ReaderOptions { LeaveStreamOpen = true });
            if (archive is not SevenZipArchive || !archive.IsSolid)
            {
                stream.Position = savedPos;
                return false;
            }
            isSolid = true;
            foreach (IArchiveEntry entry in archive.Entries)
            {
                if (entry.IsDirectory) continue;
                string? safe = Normalize(entry.Key ?? "");
                if (safe == null) continue;
                if (headerEntries.Count < MaxListed)
                    headerEntries.Add((safe, entry.Size));
                else
                    break;
            }
        }
        catch (Exception)
        {
            stream.Position = savedPos;
            return false;
        }
        if (!isSolid) return false;

        if (!OperatingSystem.IsWindows())
        {
            sink.Truncated = true;
            sink.Note = Join(sink.Note, "Solid 7z archive requires Windows contained worker.");
            return true;
        }
        if (stream.Length <= 0 || stream.Length > ArchiveWorkerRequest.MaxCompressedBytes)
        {
            sink.Truncated = true;
            sink.Note = Join(sink.Note, "Solid 7z archive exceeds contained worker size limit.");
            return true;
        }

        if (owner is null)
        {
            sink.Truncated = true;
            sink.Note = Join(sink.Note, "Solid 7z contained worker requires an owned source stream.");
            return true;
        }

        string? savedPrefix = sink.Prefix;
        var savedMemberPath = sink.ArchiveMemberPath;
        try
        {
            stream.Position = 0;
            int length = checked((int)stream.Length);
            ArchiveWorkerSupervisorResult result = Task.Run(() =>
                SolidSevenZipSupervisor.RunFromSourceAsync(WindowsContainedArchiveWorkerLauncher.Shared, stream, length, sink.Ct))
                .GetAwaiter().GetResult();
            owner.DeferUntil(result.PendingSourceRead);
            if (result.Status == ArchiveWorkerSupervisorStatus.Published)
            {
                var extractedMembers = new HashSet<string>(StringComparer.Ordinal);
                foreach (ArchiveWorkerText record in result.Records)
                {
                    extractedMembers.Add(record.MemberPath.Member);
                    sink.ArchiveMemberPath = record.MemberPath.NestedMember is { } nested
                        ? [record.MemberPath.Member, nested]
                        : [record.MemberPath.Member];
                    sink.Prefix = record.MemberPath.NestedMember is { } n
                        ? fileName + "!" + record.MemberPath.Member + "!" + n
                        : fileName + "!" + record.MemberPath.Member;
                    sink.Line(record.Text);
                }
                sink.Section(null);

                bool truncated = result.WorkerStatus == ArchiveWorkerStatus.Truncated;
                if (truncated)
                {
                    sink.Truncated = true;
                    sink.Note = Join(sink.Note, "Archive: 7z reading stopped at a refused or partial member; later entries were not read.");
                }

                if (headerEntries.Count > 0)
                {
                    sink.ArchiveMemberPath = [];
                    sink.Prefix = savedPrefix ?? fileName;
                    sink.Section("contents");
                    foreach ((string safe, long size) in headerEntries)
                    {
                        bool legacyPpt = Path.GetExtension(safe).Equals(".ppt", StringComparison.OrdinalIgnoreCase);
                        sink.Line(legacyPpt || size < 0 ? safe : safe + " (" + size + " bytes)");
                        if (truncated && !extractedMembers.Contains(safe))
                            break;
                    }
                    sink.Section(null);
                }
            }
            else
            {
                sink.Truncated = true;
                sink.Note = Join(sink.Note, "Solid 7z archive could not be extracted in a contained worker.");
            }
        }
        finally
        {
            sink.Prefix = savedPrefix;
            sink.ArchiveMemberPath = savedMemberPath;
        }
        return true;
    }

    private static bool TryReadLegacySlides(Stream stream, string fileName, ExtractionSink sink)
    {
        sink.Ct.ThrowIfCancellationRequested();
        long length = stream.Length;
        if (length <= 0 || length > LegacyPptStoredZipMemberProof.MaximumZipBytes ||
            length > sink.Limits.MaxStructuredFileBytes)
            return false;

        // Only this whole, owned ZIP snapshot is proved. Do not query or open
        // a generic ZIP member: that cannot establish the exact small ZIP subset.
        stream.Position = 0;
        var bytes = new byte[(int)length];
        for (int read = 0; read < bytes.Length;)
        {
            sink.Ct.ThrowIfCancellationRequested();
            int copied = stream.Read(bytes, read, Math.Min(4096, bytes.Length - read));
            if (copied == 0) return false;
            read += copied;
        }
        if (stream.Length != length) return false;
        sink.Ct.ThrowIfCancellationRequested();
        var status = LegacyPptStoredZipTextProof.Read(bytes, LegacyPptStoredZipTextProof.MaximumSlides,
            LegacyPptStoredZipTextProof.MaximumAggregateCharacters, out var proof, sink.Ct);
        if (status != LegacyPptRevisionStatus.Proven || proof == null) return false;

        var slides = proof.Slides.Where(slide => !string.IsNullOrWhiteSpace(slide.Text)).ToArray();
        if (slides.Length == 0) return false;
        long cost = slides.Sum(slide => (long)slide.Text.Length + 1) + proof.MemberName.Length + 1;
        if (!sink.FitsWholeBatch(cost))
        {
            sink.Truncated = true;
            return false;
        }

        // Include the usual filename-only listing, but never let it inherit a
        // typed member or slide citation. A whole proven batch is published, or no body.
        try
        {
            sink.Prefix = fileName + "!" + proof.MemberName;
            sink.ArchiveMemberPath = [proof.MemberName];
            foreach (var slide in slides)
                sink.Block(slide.Text, slide: slide.Ordinal);
            sink.Prefix = fileName;
            sink.ArchiveMemberPath = [];
            sink.Section("contents");
            sink.Line(proof.MemberName);
            sink.Section(null);
            sink.Ct.ThrowIfCancellationRequested();
            sink.ProvenSnapshotSha256 = Convert.ToHexString(SHA256.HashData(bytes));
            return true;
        }
        finally
        {
            sink.Prefix = null;
            sink.ArchiveMemberPath = [];
        }
    }

    internal static void ReadMembers(string fileName, ExtractionSink sink, Action<Func<Item, bool>> walk)
    {
        if (sink.ArchiveDepth >= MaxDepth) return;
        string outerPrefix = sink.Prefix ?? fileName;
        string? savedPrefix = sink.Prefix;
        var savedMemberPath = sink.ArchiveMemberPath;
        sink.ArchiveDepth++;
        long totalBudget = Math.Clamp(sink.Limits.MaxCharacters * 2, 1L << 20, 512L << 20);
        long entryCap = Math.Clamp(sink.Limits.MaxCharacters, 64L << 10, 32L << 20);
        var listing = new List<string>();
        int seen = 0, unsafeNames = 0, links = 0, failed = 0, suspicious = 0, tooDeep = 0;
        int pdfSizeLimited = 0, pdfPageLimited = 0, pdfWithoutText = 0, docxLimited = 0, pptxLimited = 0, xlsxLimited = 0, msgLimited = 0, msgWithoutBody = 0, legacyDocLimited = 0, legacyDocUnsupported = 0;
        int legacyPptListed = 0;
        bool stopped = false, stoppedSevenZip = false;

        bool Visit(Item it)
        {
            // Some readers implicitly decompress a skipped or partially consumed member in order
            // to advance. For 7z, stop the walk rather than decoding bytes refused by this policy.
            bool isSevenZip = it.IndependentSevenZipMember || it.CancelBeforeDrain != null;
            bool StopIfSevenZip()
            {
                if (!isSevenZip) return true;
                it.CancelBeforeDrain?.Invoke();
                stoppedSevenZip = sink.Truncated = true;
                return false;
            }

            sink.Ct.ThrowIfCancellationRequested();
            if (++seen > MaxEntries) { sink.Truncated = true; stopped = true; return false; }
            if (it.IsLink) { links++; return StopIfSevenZip(); }
            string? safe = Normalize(it.Name);
            if (safe == null) { unsafeNames++; return it.IsDirectory || StopIfSevenZip(); }
            if (it.IsDirectory) return true;
            string extension = Path.GetExtension(safe);
            bool legacyPpt = extension.Equals(".ppt", StringComparison.OrdinalIgnoreCase);
            if (listing.Count < MaxListed)
                listing.Add(legacyPpt || it.Size < 0 ? safe : safe + " (" + it.Size + " bytes)");
            else sink.Truncated = true;

            // The generic container walk cannot prove legacy slide visibility or
            // STORED admission. Never call this legacy member's Open callback.
            if (legacyPpt)
            {
                legacyPptListed++;
                return it.IndependentSevenZipMember || StopIfSevenZip();
            }

            StreamExtractor? ex = GenericExtractors.Find(safe);
            bool plain = ex == null && SourceCodeExtractor.IsPlainText(safe);
            bool pdf = extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase);
            bool docx = extension.Equals(".docx", StringComparison.OrdinalIgnoreCase);
            bool pptx = extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase);
            bool xlsx = extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase);
            bool msg = extension.Equals(".msg", StringComparison.OrdinalIgnoreCase);
            bool legacyDoc = extension.Equals(".doc", StringComparison.OrdinalIgnoreCase);
            bool boundedBinary = pdf || docx || pptx || xlsx || msg || legacyDoc;
            if (ex == null && !plain && !boundedBinary)
                return it.IndependentSevenZipMember || StopIfSevenZip();
            void NoteBinaryLimit()
            {
                if (pdf) pdfSizeLimited++;
                else if (docx) docxLimited++;
                else if (pptx) pptxLimited++;
                else if (xlsx) xlsxLimited++;
                else if (msg) msgLimited++;
                else legacyDocLimited++;
            }
            if (ex is ArchiveExtractor && sink.ArchiveDepth >= MaxDepth) { tooDeep++; return StopIfSevenZip(); }
            if (sink.ExpandedBytes >= totalBudget) { sink.Truncated = true; stopped = true; return false; }
            if (it.Size > (1 << 20) && it.CompressedSize > 0 && it.Size / it.CompressedSize > MaxRatio) { suspicious++; sink.Truncated = true; return StopIfSevenZip(); }

            long cap = Math.Min(entryCap, totalBudget - sink.ExpandedBytes);
            if (boundedBinary)
            {
                cap = Math.Min(cap, sink.Limits.MaxStructuredFileBytes);
                if (msg || legacyDoc) cap = Math.Min(cap, CompoundFile.MaxArchiveCompoundBytes);
                if (cap <= 0 || it.Size > cap)
                {
                    NoteBinaryLimit();
                    sink.Truncated = true;
                    return StopIfSevenZip();
                }
            }
            using var memberSource = new ArchiveSourceLifetime(new MemoryStream());
            var ms = (MemoryStream)memberSource.Stream;
            bool more, continueAfterMember = true;
            using (Stream src = it.Open())
            {
                try
                {
                    byte[] buf = new byte[64 * 1024];
                    int n;
                    while (ms.Length < cap && (n = src.Read(buf, 0, (int)Math.Min(buf.Length, cap - ms.Length))) > 0)
                    {
                        ms.Write(buf, 0, n);
                        sink.Ct.ThrowIfCancellationRequested();
                    }
                    // If the 7z member is already known to be partial, do not probe it for more data.
                    more = ms.Length >= cap && ((isSevenZip && it.Size > cap) || src.ReadByte() >= 0);
                    if (more) continueAfterMember = StopIfSevenZip(); // Must precede source disposal.
                }
                catch
                {
                    it.CancelBeforeDrain?.Invoke(); // Do not drain on a read fault or user cancellation.
                    throw;
                }
            }
            sink.ExpandedBytes += ms.Length;
            if (more)
            {
                sink.Truncated = true;
                // These binary containers need a complete member, even when no size was declared.
                if (boundedBinary) { NoteBinaryLimit(); return continueAfterMember; }
            }
            ms.Position = 0;
            string virtualPath = outerPrefix + "!" + safe;
            string? before = sink.Prefix;
            sink.Section(null);
            sink.Prefix = virtualPath;
            sink.ArchiveMemberPath = savedMemberPath.Add(safe);
            try
            {
                if (pdf)
                {
                    var (hadText, exceededPageLimit) = ReadPdfText(ms, sink);
                    if (exceededPageLimit) { pdfPageLimited++; sink.Truncated = true; }
                    else if (!hadText) pdfWithoutText++;
                }
                else if (docx)
                {
                    if (!ArchiveWordTextReader.Read(ms, sink, totalBudget - sink.ExpandedBytes)) { docxLimited++; sink.Truncated = true; }
                }
                else if (pptx)
                {
                    if (!ArchivePresentationTextReader.Read(ms, sink, totalBudget - sink.ExpandedBytes)) { pptxLimited++; sink.Truncated = true; }
                }
                else if (xlsx)
                {
                    if (!ArchiveWorkbookTextReader.Read(ms, sink, totalBudget - sink.ExpandedBytes)) { xlsxLimited++; sink.Truncated = true; }
                }
                else if (msg)
                {
                    var (hasBody, withinLimits) = ArchiveMsgTextReader.Read(ms.ToArray(), sink);
                    if (!withinLimits) { msgLimited++; sink.Truncated = true; }
                    else if (!hasBody) msgWithoutBody++;
                }
                else if (legacyDoc)
                {
                    var (withinLimits, unsupported) = ArchiveLegacyWordTextReader.Read(ms.ToArray(), sink);
                    if (!withinLimits) { legacyDocLimited++; sink.Truncated = true; }
                    else if (unsupported) legacyDocUnsupported++;
                }
                else (ex ?? new SourceCodeExtractor()).ReadOwned(memberSource, Path.GetFileName(safe), sink);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { failed++; }
            finally
            {
                sink.Section(null);
                sink.Prefix = before;
                sink.ArchiveMemberPath = savedMemberPath;
                sink.LineRanges = false;
                sink.Slide = null;
            }
            return continueAfterMember && !sink.Exhausted;
        }

        try
        {
            sink.Prefix = outerPrefix;
            walk(Visit);
        }
        catch (InvalidDataException) { sink.Truncated = true; sink.Note = Join(sink.Note, "Archive expansion limit reached or archive is damaged; partial content only."); }
        finally { sink.ArchiveDepth--; }

        sink.Prefix = outerPrefix;
        // A synthesized listing has no individual accepted member identity.
        sink.ArchiveMemberPath = [];
        try
        {
            sink.Section("contents");
            foreach (string l in listing) sink.Line(l);
            sink.Section(null);
        }
        finally
        {
            sink.Prefix = savedPrefix;
            sink.ArchiveMemberPath = savedMemberPath;
        }

        var notes = new List<string>();
        if (unsafeNames > 0) notes.Add(unsafeNames + " entries with unsafe paths were skipped");
        if (links > 0) notes.Add(links + " link entries were skipped");
        if (suspicious > 0) notes.Add(suspicious + " entries skipped by the compression-ratio guard");
        if (failed > 0) notes.Add(failed + " entries could not be read");
        if (tooDeep > 0) notes.Add(tooDeep + " nested archives beyond depth " + MaxDepth + " were listed only");
        if (pdfSizeLimited > 0) notes.Add(pdfSizeLimited + " PDF entries exceeded the available size budget");
        if (docxLimited > 0) notes.Add(docxLimited + " DOCX entries exceeded the available package or document XML limits");
        if (pptxLimited > 0) notes.Add(pptxLimited + " PPTX entries exceeded the available package or slide XML limits");
        if (xlsxLimited > 0) notes.Add(xlsxLimited + " XLSX entries exceeded the available package, worksheet or shared-string limits");
        if (msgLimited > 0) notes.Add(msgLimited + " MSG entries exceeded the available message or Unicode text limits");
        if (msgWithoutBody > 0) notes.Add(msgWithoutBody + " MSG entries had no supported Unicode plain-text body");
        if (legacyDocLimited > 0) notes.Add(legacyDocLimited + " DOC entries exceeded the available compound file or main-text limits");
        if (legacyDocUnsupported > 0) notes.Add(legacyDocUnsupported + " DOC entries used encryption or an unsupported Word layout and were listed only");
        if (legacyPptListed > 0) notes.Add("Legacy PowerPoint (.ppt): "
            + (legacyPptListed == 1 ? "1 member was" : legacyPptListed + " members were")
            + " listed by name only. For slide text, index a separately verified .pptx copy containing only content you intend to make searchable");
        if (pdfPageLimited > 0) notes.Add(pdfPageLimited + " PDF entries exceeded the " + MaxPdfPages + "-page limit");
        if (pdfWithoutText > 0) notes.Add(pdfWithoutText + " PDF entries had no text layer (archive OCR is not used)");
        if (stopped) notes.Add("entry or size limit reached");
        if (stoppedSevenZip) notes.Add("7z reading stopped at a refused or partial member; later entries were not read");
        if (notes.Count > 0) sink.Note = Join(sink.Note, "Archive: " + string.Join("; ", notes) + ".");
    }

    // A seekable memory stream is already bounded by the archive reader. Only the text layer
    // is read: path-based OCR would require staging an untrusted archive member on disk.
    private static (bool HadText, bool ExceededPageLimit) ReadPdfText(Stream stream, ExtractionSink sink)
    {
        sink.Ct.ThrowIfCancellationRequested();
        using PdfDocument document = PdfDocument.Open(stream);
        int pageCount = Math.Min(document.NumberOfPages, MaxPdfPages);
        bool hadText = false;
        for (int pageNumber = 1; pageNumber <= pageCount && !sink.Exhausted; pageNumber++)
        {
            sink.Ct.ThrowIfCancellationRequested();
            var page = document.GetPage(pageNumber);
            string text;
            try { text = ContentOrderTextExtractor.GetText(page); }
            catch (Exception ex) when (ex is not OperationCanceledException) { text = page.Text; }
            sink.Ct.ThrowIfCancellationRequested();
            text = text.Trim();
            if (text.Length == 0) continue;
            hadText = true;
            sink.Block(text, page: pageNumber);
        }
        return (hadText, document.NumberOfPages > MaxPdfPages);
    }

    private static string Join(string? a, string b) => a == null ? b : a + " " + b;

    private static void Walk(Stream stream, string name, ExtractionSink sink, Func<Item, bool> visit)
    {
        string lower = name.ToLowerInvariant();
        stream.Position = 0;
        if (lower.EndsWith(".zip"))
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > 1_000_000) throw new InvalidDataException("Too many entries.");
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                bool link = ((e.ExternalAttributes >> 16) & 0xF000) == 0xA000;
                if (!visit(new Item(e.FullName, e.Length, e.CompressedLength, e.FullName.EndsWith('/'), link, e.Open))) return;
            }
        }
        else if (lower.EndsWith(".tar")) WalkTar(stream, sink, visit);
        else if (lower.EndsWith(".tgz") || lower.EndsWith(".tar.gz") || lower.EndsWith(".gz"))
        {
            long budget = Math.Clamp(sink.Limits.MaxCharacters * 8, 4L << 20, 2048L << 20);
            using var gz = new BoundedReadStream(new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true),
                budget, cancellationToken: sink.Ct);
            if (lower.EndsWith(".gz") && !lower.EndsWith(".tar.gz"))
            {
                string inner = name[..^3];
                visit(new Item(inner, -1, 0, false, false, () => gz));
            }
            else WalkTar(gz, sink, visit);
        }
        else if (lower.EndsWith(".7z"))
        {
            using IArchive archive = ArchiveFactory.OpenArchive(stream);
            // In SharpCompress 0.50.4, the concrete 7z IsSolid groups the files by
            // decoder folder. If false, each stream-bearing file is first in its own
            // folder, so direct OpenEntryStream cannot decode a skipped member.
            // Do not infer this from filename, per-entry flags, or another reader's IsSolid.
            if (archive is SevenZipArchive && !archive.IsSolid)
            {
                var entries = archive.Entries;
                foreach (IArchiveEntry entry in entries.Where(e => e.IsDirectory).Concat(entries.Where(e => !e.IsDirectory)))
                {
                    if (!visit(new Item(entry.Key ?? "", entry.Size, entry.CompressedSize, entry.IsDirectory, false,
                        entry.OpenEntryStream, IndependentSevenZipMember: true)))
                        return;
                }
                return;
            }

            using IReader reader = archive.ExtractAllEntries();
            try
            {
                while (reader.MoveToNextEntry())
                {
                    var entry = reader.Entry;
                    if (visit(new Item(entry.Key ?? "", entry.Size, entry.CompressedSize, entry.IsDirectory, false,
                        reader.OpenEntryStream, reader.Cancel)))
                        continue;
                    reader.Cancel();
                    return;
                }
            }
            catch
            {
                reader.Cancel();
                throw;
            }
        }
    }

    private static void WalkTar(Stream stream, ExtractionSink sink, Func<Item, bool> visit)
    {
        using var tar = new TarReader(stream, leaveOpen: true);
        TarEntry? e;
        while ((e = tar.GetNextEntry(copyData: false)) != null)
        {
            bool link = e.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink;
            bool dir = e.EntryType == TarEntryType.Directory;
            TarEntry current = e;
            if (!visit(new Item(e.Name, e.Length, 0, dir, link, () => current.DataStream ?? Stream.Null))) return;
        }
    }
}
