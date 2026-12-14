using System.Text.Json;

namespace PaRuX.Server.Orchestration.Gaming;

internal enum DisplayChangeKind { Resolution, RefreshRate, Hdr }

/// <summary>One display change PaRuX applied and must be able to undo. PreviousValue is an opaque, kind-specific token.</summary>
internal sealed record DisplayJournalEntry(string Id, DisplayChangeKind Kind, string DisplayId,
    string PreviousValue, string AppliedValue, DateTime CreatedUtc, string Owner, string? StableId = null, string? ExpectedAppliedMode = null, bool AppliedModeObserved = false);

internal enum RestoreOutcome { Restored, NotApplicable, Failed }

/// <summary>Puts one journaled display value back. NotApplicable means the target no longer exists (monitor gone).</summary>
internal interface IDisplayChangeRestorer
{
    RestoreOutcome Restore(DisplayJournalEntry entry);
}

internal sealed record DisplayRecoveryReport(int Restored, int Discarded, int Failed, bool JournalWasCorrupt)
{
    public static readonly DisplayRecoveryReport Empty = new(0, 0, 0, false);
    public bool Clean => Failed == 0 && !JournalWasCorrupt;
}

/// <summary>
/// Persisted write-ahead journal of display changes. An entry is written BEFORE a change is applied and removed only after
/// it was restored (or confirmed unneeded), so a crash at any point leaves a restore point for the next start.
/// Bounded in count and size; a corrupt file is quarantined, never silently trusted or silently dropped.
/// </summary>
internal sealed class DisplayChangeJournal
{
    internal const int MaxEntries = 32;
    internal const long MaxFileBytes = 64 * 1024;
    private readonly string _path;
    private readonly object _gate = new();

    public DisplayChangeJournal(string path) => _path = path;

    /// <summary>Persists the restore point. Throws when it cannot be saved: the caller must then not change the display.</summary>
    public void Begin(DisplayJournalEntry entry)
    {
        lock (_gate)
        {
            List<DisplayJournalEntry> list = Load(out bool corrupt);
            if (corrupt) throw new InvalidOperationException("The previous display journal is unreadable; review recovery before changing displays.");
            if (!ValidEntry(entry) || list.Any(e => e.Id == entry.Id))
                throw new InvalidOperationException("Invalid or duplicate display restore point.");
            if (list.Count >= MaxEntries)
                throw new InvalidOperationException("Too many unrestored display changes are recorded; restore them first.");
            list.Add(entry);
            Save(list);
        }
    }

    public bool IsNewestExact(DisplayJournalEntry expected)
    {
        lock (_gate)
        {
            List<DisplayJournalEntry> list = Load(out bool corrupt);
            return !corrupt && ReceiptMatches(expected, list.FindLast(entry => entry.Owner == expected.Owner));
        }
    }

    /// <summary>Seal only the prepared receipt whose exact mode was read back after apply.</summary>
    internal bool ConfirmObservedMode(DisplayJournalEntry expected)
    {
        if (expected.ExpectedAppliedMode is null || expected.AppliedModeObserved) return false;
        lock (_gate)
        {
            List<DisplayJournalEntry> list = Load(out bool corrupt);
            if (corrupt) return false;
            int index = list.FindLastIndex(entry => entry.Owner == expected.Owner);
            if (index < 0 || !ReceiptMatches(expected, list[index])) return false;
            list[index] = expected with { AppliedModeObserved = true };
            return TrySave(list);
        }
    }

    /// <summary>Retire only the exact newest receipt for its owner. A replaced, missing or reordered receipt is not confirmation.</summary>
    public bool CompleteNewestExact(DisplayJournalEntry expected)
    {
        lock (_gate)
        {
            List<DisplayJournalEntry> list = Load(out bool corrupt);
            if (corrupt) return false;
            int index = list.FindLastIndex(entry => entry.Owner == expected.Owner);
            if (index < 0 || !ReceiptMatches(expected, list[index])) return false;
            list.RemoveAt(index);
            return TrySave(list);
        }
    }

    internal static bool ReceiptMatches(DisplayJournalEntry expected, DisplayJournalEntry? observed) =>
        observed == expected && observed.CreatedUtc.Kind == expected.CreatedUtc.Kind;

    public IReadOnlyList<DisplayJournalEntry> Pending(string? owner = null)
    {
        lock (_gate)
            return Load(out _).Where(e => owner is null || e.Owner == owner).ToArray();
    }

    /// <summary>Startup recovery restores newest-first. An unconfirmed entry and all earlier entries stay on disk.</summary>
    public DisplayRecoveryReport RecoverAfterCrash(IDisplayChangeRestorer restorer, string? owner = null)
    {
        lock (_gate)
        {
            List<DisplayJournalEntry> list = Load(out bool corrupt);
            int restored = 0, discarded = 0, failed = 0;
            foreach (DisplayJournalEntry e in list.Where(e => owner is null || e.Owner == owner).Reverse().ToArray())
            {
                RestoreOutcome outcome;
                try { outcome = restorer.Restore(e); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
                    or System.ComponentModel.Win32Exception) { outcome = RestoreOutcome.Failed; }
                if (outcome is not (RestoreOutcome.Restored or RestoreOutcome.NotApplicable))
                {
                    // Older states may be prerequisites of the value still owned by
                    // this receipt. Do not write past an unresolved newer restore.
                    failed++;
                    break;
                }
                if (outcome == RestoreOutcome.Restored) restored++;
                else discarded++;
                list.Remove(e);
            }
            if (!corrupt && (restored > 0 || discarded > 0) && !TrySave(list)) failed++;
            return new DisplayRecoveryReport(restored, discarded, failed, corrupt);
        }
    }

    private List<DisplayJournalEntry> Load(out bool corrupt)
    {
        corrupt = false;
        try
        {
            if (!File.Exists(_path)) return new();
            if (new FileInfo(_path).Length > MaxFileBytes) throw new JsonException("journal too large");
            var list = JsonSerializer.Deserialize<List<DisplayJournalEntry>>(File.ReadAllText(_path),
                new JsonSerializerOptions { AllowDuplicateProperties = false }) ?? throw new JsonException("null");
            if (list.Count > MaxEntries || list.Any(e => e is null || !ValidEntry(e)) ||
                list.Select(e => e.Id).Distinct(StringComparer.Ordinal).Count() != list.Count)
                throw new JsonException("bad entry");
            return list;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            corrupt = true;
            try { File.Move(_path, _path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"), overwrite: true); } catch { }
            return new();
        }
    }

    private static bool ValidEntry(DisplayJournalEntry e) =>
        !string.IsNullOrWhiteSpace(e.Id) && e.Id.Length <= 128 &&
        !string.IsNullOrWhiteSpace(e.DisplayId) && e.DisplayId.Length <= 128 &&
        !string.IsNullOrWhiteSpace(e.Owner) && e.Owner.Length <= 128 &&
        Enum.IsDefined(e.Kind) && e.PreviousValue is { Length: > 0 and <= 512 } &&
        e.AppliedValue is { Length: > 0 and <= 512 } &&
        (e.StableId is null || e.StableId is { Length: > 0 and <= 128 }) &&
        (!e.AppliedModeObserved || e.ExpectedAppliedMode is not null) &&
        (e.ExpectedAppliedMode is null || (e.Owner == StreamingModeService.JournalOwner && (e.Kind switch
        {
            DisplayChangeKind.Resolution or DisplayChangeKind.RefreshRate => e.ExpectedAppliedMode.Length is > 0 and <= 128,
            DisplayChangeKind.Hdr => e.StableId is not null && e.PreviousValue is ("on" or "off")
                && e.AppliedValue is ("on" or "off") && e.ExpectedAppliedMode == e.AppliedValue,
            _ => false
        })));

    private void Save(List<DisplayJournalEntry> list)
    {
        try
        {
            if (list.Count == 0) { File.Delete(_path); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(list);
            if (data.Length > MaxFileBytes) throw new InvalidOperationException("The display restore journal is too large.");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.WriteThrough))
                {
                    stream.Write(data);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, _path, overwrite: true);
            }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The display restore point could not be saved; nothing was changed.");
        }
    }

    private bool TrySave(List<DisplayJournalEntry> list)
    {
        try { Save(list); return true; }
        catch (InvalidOperationException) { return false; }
    }
}
