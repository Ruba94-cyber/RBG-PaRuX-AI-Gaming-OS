using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using X = DocumentFormat.OpenXml.Spreadsheet;
using PaRuX.Contracts;

namespace PaRuX.Server.DesktopIntegration;

/// <summary>Bounded, ephemeral, owner-reviewed workbook candidates. Model tools can propose only.</summary>
public sealed class WorkbookEditProposalService
{
    private const int MaxWorkbookBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(30);
    private readonly DocumentWriteService _documents;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _proposalAdmission = new(1, 1);
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private sealed record Pending(string Folder, string SourcePath, byte[] SourceHash,
        byte[] Candidate, WorkbookEditProposal Preview, long CreatedTimestamp, string TurnId, bool Ready);

    public WorkbookEditProposalService(DocumentWriteService documents, TimeProvider? clock = null)
    {
        _documents = documents;
        _clock = clock ?? TimeProvider.System;
    }
    public static bool ValidConversation([NotNullWhen(true)] string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl);

    public WorkbookEditProposal Propose(string conversation, string sourceName, string outputName, WorkbookContent patch, CancellationToken ct, string? turnId = null)
    {
        if (!ValidConversation(conversation)) throw new InvalidDataException("A valid conversation is required.");
        lock (_gate) { Prune(); if (_pending.ContainsKey(conversation)) throw new InvalidOperationException("Review or discard the existing workbook proposal first."); }
        if (!_proposalAdmission.Wait(0, ct)) throw new InvalidOperationException("Another workbook proposal is being prepared.");
        try { return ProposeCore(conversation, sourceName, outputName, patch, ct, turnId); }
        finally { _proposalAdmission.Release(); }
    }

    private WorkbookEditProposal ProposeCore(string conversation, string sourceName, string outputName, WorkbookContent patch, CancellationToken ct, string? turnId)
    {
        if (!ValidConversation(conversation)) throw new InvalidDataException("A valid conversation is required.");
        if (!PaRuXPathSafety.IsSimpleFileName(sourceName) || !sourceName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)
            || !PaRuXPathSafety.IsSimpleFileName(outputName) || !outputName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Source and output must be plain .xlsx filenames.");
        if (patch.Sheets.Count is < 1 or > 10 || patch.Sheets.Any(s => s.Rows.Count != 0 || s.Charts.Count != 0 || s.StructuredCells.Count == 0))
            throw new InvalidDataException("Only explicit cell edits are supported in a reviewable proposal.");
        var cells = patch.Sheets.SelectMany(s => s.StructuredCells.Select(c => (Sheet: s.Name, Cell: c))).ToList();
        if (cells.Count is < 1 or > 100 || cells.Any(x => string.IsNullOrWhiteSpace(x.Sheet) || x.Sheet.Length > 31
            || !Regex.IsMatch(x.Cell.Reference ?? "", "^[A-Za-z]{1,3}[1-9][0-9]{0,6}$")
            || x.Cell.Style != null || (x.Cell.Value == null || x.Cell.Formula != null) ||
            !new[] { "auto", "string", "number", "boolean", "date" }.Contains(x.Cell.DataType, StringComparer.OrdinalIgnoreCase) || (x.Cell.Value?.Length ?? 0) > 4096 || (x.Cell.Formula?.Length ?? 0) > 4096
            || (x.Cell.Value != null && x.Cell.Formula != null))
            || cells.Select(x => (x.Sheet.ToUpperInvariant(), x.Cell.Reference.ToUpperInvariant())).Distinct().Count() != cells.Count)
            throw new InvalidDataException("Invalid, duplicated, styled or oversized cell edit.");
        string folder = Path.GetFullPath(_documents.OutputFolder);
        if (new Uri(folder).IsUnc || new DriveInfo(Path.GetPathRoot(folder)!).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
            throw new InvalidDataException("Network or unavailable workbook folders are not supported.");
        string sourcePath = Path.Combine(folder, sourceName);
        RejectReparse(folder); RejectReparse(sourcePath);
        using var sourceFile = OpenSource(sourcePath);
        byte[] source = ReadSource(sourceFile, ct);
        ValidateArchive(source, ct);
        ct.ThrowIfCancellationRequested();
        var before = ReadCells(source, cells, ct, requireWrittenCells: false);
        StructuredWorkbookResult result = StructuredWorkbookWriter.Patch(source, patch);
        result = WorkbookPatchStylePreserver.Apply(source, result, patch);
        if (result.Bytes.Length > MaxWorkbookBytes) throw new InvalidDataException("Candidate workbook is too large.");
        var after = ReadCells(result.Bytes, cells, ct, requireWrittenCells: true);
        if (before.Any(x => x.Length > 4096) || after.Any(x => x.Length > 4096))
            throw new InvalidDataException("A reviewed cell is too large to display safely.");
        ct.ThrowIfCancellationRequested();
        var preview = new WorkbookEditProposal { Id = Guid.NewGuid().ToString("N"), SourceFileName = sourceName,
            OutputFileName = outputName, CalculationStatus = result.CalculationStatus, OpenXmlValidated = result.Validated,
            ValidationWarnings = result.ValidationWarnings.ToList(), Cells = cells.Select((x, i) => new WorkbookEditCellPreview
            { Sheet = x.Sheet, Cell = x.Cell.Reference.ToUpperInvariant(), Before = before[i], After = after[i] }).ToList() };
        lock (_gate)
        {
            Prune();
            if (_pending.ContainsKey(conversation)) throw new InvalidOperationException("Review or discard the existing workbook proposal first.");
            if (_pending.Count >= 4) throw new InvalidOperationException("Too many pending workbook proposals.");
            _pending[conversation] = new(folder, sourcePath, SHA256.HashData(source), result.Bytes, preview, _clock.GetTimestamp(), turnId ?? "", turnId == null);
        }
        return preview;
    }

    public IReadOnlyList<WorkbookEditProposal> List(string conversation)
    {
        lock (_gate) { Prune(); return ValidConversation(conversation) && _pending.TryGetValue(conversation, out var p) && p.Ready ? new[] { p.Preview } : Array.Empty<WorkbookEditProposal>(); }
    }
    public bool Delete(string conversation, string id)
    {
        lock (_gate) { Prune(); return ValidConversation(conversation) && _pending.TryGetValue(conversation, out var p) && p.Preview.Id == id && p.Ready && _pending.Remove(conversation); }
    }
    public DocumentWriteResult Save(string conversation, string id)
    {
        lock (_gate)
        {
            Prune();
            if (!ValidConversation(conversation) || !_pending.TryGetValue(conversation, out var p) || p.Preview.Id != id || !p.Ready) throw new KeyNotFoundException();
            if (!string.Equals(Path.GetFullPath(_documents.OutputFolder), p.Folder, PaRuXPathSafety.PathComparison)) throw new InvalidOperationException("Output folder changed; propose again.");
            RejectReparse(p.Folder); RejectReparse(p.SourcePath);
            using var sourceFile = OpenSource(p.SourcePath);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(ReadSource(sourceFile, CancellationToken.None)), p.SourceHash))
                throw new InvalidOperationException("Source workbook changed; propose again.");
            string baseName = Path.GetFileNameWithoutExtension(p.Preview.OutputFileName);
            DocumentWriteResult result = _documents.PublishNew(baseName, ".xlsx", p.Candidate, p.Folder);
            _pending.Remove(conversation);
            result.SourceWorkbookPreserved = true;
            result.CalculationStatus = p.Preview.CalculationStatus;
            result.OpenXmlValidated = p.Preview.OpenXmlValidated;
            result.ValidationWarnings = p.Preview.ValidationWarnings.ToList();
            return result;
        }
    }
    public void CompleteTurn(string turnId, bool success)
    {
        lock (_gate)
        {
            Prune();
            foreach (var pair in _pending.Where(x => x.Value.TurnId == turnId).ToArray())
                if (success) _pending[pair.Key] = pair.Value with { Ready = true };
                else _pending.Remove(pair.Key);
        }
    }
    private static FileStream OpenSource(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > MaxWorkbookBytes) { file.Dispose(); throw new InvalidDataException("Workbook is too large."); }
        return file;
    }
    private static byte[] ReadSource(FileStream file, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var block = new byte[81920];
        int count;
        while ((count = file.Read(block)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            if (buffer.Length + count > MaxWorkbookBytes) throw new InvalidDataException("Workbook is too large.");
            buffer.Write(block, 0, count);
        }
        return buffer.ToArray();
    }
    private static void ValidateArchive(byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, false);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        if (zip.Entries.Count > 1024) throw new InvalidDataException("Workbook has too many parts.");
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            expanded = checked(expanded + entry.Length);
            if (entry.Length > 16 * 1024 * 1024 || expanded > 64 * 1024 * 1024)
                throw new InvalidDataException("Workbook expands beyond the review limit.");
        }
    }
    private void Prune()
    {
        if (_pending.Count == 0) return;
        long now = _clock.GetTimestamp();
        foreach (string key in _pending
            .Where(x => _clock.GetElapsedTime(x.Value.CreatedTimestamp, now) >= PendingLifetime)
            .Select(x => x.Key).ToArray())
            _pending.Remove(key);
    }
    private static void RejectReparse(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Reparse paths are not supported for workbook review.");
    }
    private static List<string> ReadCells(byte[] bytes, List<(string Sheet, WorkbookCell Cell)> cells,
        CancellationToken ct, bool requireWrittenCells)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var document = SpreadsheetDocument.Open(stream, false);
        var part = document.WorkbookPart ?? throw new InvalidDataException("Workbook has no workbook part.");
        var workbook = part.Workbook ?? throw new InvalidDataException("Workbook has no workbook content.");
        var sheets = workbook.Sheets?.Elements<X.Sheet>().ToList() ?? new();
        var values = new List<string>();
        var indexes = new Dictionary<string, Dictionary<string, X.Cell>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in cells)
        {
            ct.ThrowIfCancellationRequested();
            string requestedCell = WorkbookFormulaEvaluator.NormalizeCellReference(item.Cell.Reference);
            if (!indexes.TryGetValue(item.Sheet, out var index))
            {
                var matches = sheets.Where(s => string.Equals(s.Name?.Value, item.Sheet, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (matches.Length == 0) throw new InvalidDataException("Every edited sheet must already exist.");
                if (matches.Length > 1) throw new InvalidDataException("An edited sheet name is ambiguous.");
                // The normal writer may sanitize a proposed name. In reviewed mode
                // that must not redirect an edit to a sibling or create a new sheet.
                if (!string.Equals(item.Sheet, OfficeDocumentWriter.SafeSheetName(item.Sheet, 1),
                    StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The edited sheet name would change during workbook writing.");
                var relationship = matches[0].Id?.Value;
                if (string.IsNullOrWhiteSpace(relationship) || !part.TryGetPartById(relationship, out var relatedPart)
                    || relatedPart is not WorksheetPart ws)
                    throw new InvalidDataException("An edited sheet is not linked to a worksheet.");
                if (sheets.Any(sheet => !ReferenceEquals(sheet, matches[0]) && sheet.Id?.Value is { } sibling
                    && part.TryGetPartById(sibling, out var siblingPart) && siblingPart.Uri.Equals(ws.Uri)))
                    throw new InvalidDataException("The edited worksheet is shared by more than one sheet name.");
                var worksheet = ws.Worksheet ?? throw new InvalidDataException("An edited worksheet has no content.");
                var wanted = cells.Where(c => string.Equals(c.Sheet, item.Sheet, StringComparison.OrdinalIgnoreCase))
                    .Select(c => WorkbookFormulaEvaluator.NormalizeCellReference(c.Cell.Reference))
                    .ToDictionary(reference => reference, RowOf, StringComparer.OrdinalIgnoreCase);
                index = IndexReviewedCells(worksheet, wanted, ct);
                indexes.Add(item.Sheet, index);
            }
            index.TryGetValue(requestedCell, out var cell);
            if (cell == null)
            {
                if (requireWrittenCells) throw new InvalidDataException("The edited cell is missing from the proposed copy.");
                values.Add("(empty)");
                continue;
            }
            if (cell.CellFormula != null) { values.Add("=" + cell.CellFormula.Text); continue; }
            string value = cell.DataType?.Value == X.CellValues.InlineString ? cell.InlineString?.InnerText ?? "" : cell.CellValue?.Text ?? "";
            if (cell.DataType?.Value == X.CellValues.SharedString && int.TryParse(value, out int sharedIndex))
                value = part.SharedStringTablePart?.SharedStringTable?.Elements<X.SharedStringItem>().ElementAtOrDefault(sharedIndex)?.InnerText ?? throw new InvalidDataException("Invalid shared string.");
            values.Add((cell.DataType?.Value.ToString() ?? "Number") + ": " + value);
        }
        return values;
    }

    private static uint RowOf(string normalizedReference)
    {
        int start = 0;
        while (char.IsAsciiLetter(normalizedReference[start])) start++;
        return uint.Parse(normalizedReference.AsSpan(start), NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, X.Cell> IndexReviewedCells(X.Worksheet worksheet,
        Dictionary<string, uint> wanted, CancellationToken ct)
    {
        var dataParts = worksheet.Elements<X.SheetData>().Take(2).ToArray();
        if (dataParts.Length != 1) throw new InvalidDataException("The edited worksheet has no unambiguous sheet data.");
        var wantedRows = wanted.Values.ToHashSet();
        var seenRows = new HashSet<uint>();
        var indexed = new Dictionary<string, X.Cell>(StringComparer.OrdinalIgnoreCase);
        uint? previousRow = 0;
        foreach (X.Row row in dataParts[0].Elements<X.Row>())
        {
            ct.ThrowIfCancellationRequested();
            string? rowText = row.RowIndex?.InnerText;
            uint? explicitRow = uint.TryParse(rowText, NumberStyles.None, CultureInfo.InvariantCulture, out uint number)
                && number is > 0 and <= 1_048_576 ? number : null;
            bool implicitRow = rowText is null;
            uint? physicalRow = explicitRow ?? (implicitRow && previousRow is < 1_048_576 ? previousRow + 1U : null);
            previousRow = physicalRow;
            bool relevant = physicalRow is uint index && wantedRows.Contains(index);
            if ((implicitRow && physicalRow is null) || (relevant && (explicitRow is null || !seenRows.Add(explicitRow.Value))))
                throw new InvalidDataException("An edited worksheet row is ambiguous.");

            foreach (X.Cell cell in row.Elements<X.Cell>())
            {
                ct.ThrowIfCancellationRequested();
                string? reference = cell.CellReference?.Value;
                if (string.IsNullOrWhiteSpace(reference))
                {
                    if (relevant) throw new InvalidDataException("An edited row contains an unaddressed cell.");
                    continue;
                }

                // Malformed aliases of the exact review address are equivalent
                // to an ambiguous occurrence, not evidence that the cell is empty.
                string normalized = reference.Trim().Replace("$", string.Empty, StringComparison.Ordinal);
                if (!wanted.TryGetValue(normalized, out uint expectedRow)) continue;
                if (reference != normalized || explicitRow != expectedRow)
                    throw new InvalidDataException("An edited cell is not in its declared worksheet row.");
                if (!indexed.TryAdd(normalized, cell))
                    throw new InvalidDataException("An edited cell address occurs more than once.");
            }
        }
        return indexed;
    }

}
