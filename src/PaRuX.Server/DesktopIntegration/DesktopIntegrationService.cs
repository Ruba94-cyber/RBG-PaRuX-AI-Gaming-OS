using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.DesktopIntegration;

/// <summary>
/// Lets PaRuX read the apps already on this PC - notes, mail, calendar, bookmarks - and answer from
/// them.
///
/// The rules this class exists to enforce, in the order they matter:
///
/// <list type="number">
/// <item><b>Nothing is connected until the user connects it.</b> Detection finds candidates; it
/// never enables anything. A newly installed app does not silently become readable.</item>
/// <item><b>Read-only, always.</b> No writer in this namespace. Files are opened read-shared because
/// the app that owns them is usually running, and a lock taken by an AI assistant would be a bug in
/// the user's mail client from their point of view.</item>
/// <item><b>Scoped to one path.</b> A connected source reads under exactly the directory or file it
/// was given, verified with the same containment rule as the rest of PaRuX. "Connect my notes" must
/// not become "read my home directory".</item>
/// <item><b>Provenance survives.</b> Every item carries the file it came from, so an answer built on
/// a mail can say which mail.</item>
/// </list>
///
/// Local by construction: every reader parses a file on this machine. Connecting a source adds no
/// network egress of any kind.
/// </summary>
public sealed class DesktopIntegrationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _stateDirectory;
    private readonly OfficeDocumentReader.HeldOfficeRead? _officeDocumentRead;
    private readonly object _gate = new();
    private Dictionary<string, ConnectedSource>? _cache;
    private readonly Dictionary<string, Guid> _absentRevisions = new(StringComparer.Ordinal);
    private bool _reviewableState;

    public DesktopIntegrationService() : this(ServerState.StateDirectory) { }

    public DesktopIntegrationService(string stateDirectory) : this(stateDirectory, null) { }

    internal DesktopIntegrationService(string stateDirectory, OfficeDocumentReader.HeldOfficeRead? officeDocumentRead)
    {
        _stateDirectory = stateDirectory;
        _officeDocumentRead = officeDocumentRead;
    }

    private string StorePath => Path.Combine(_stateDirectory, "desktop-integrations.json");

    // A paused selection keeps its path under an inactive key in the same store.
    // Older Core builds look up only the exact active catalogue ID, so a normal
    // downgrade does not interpret a newer pause flag as an active selection.
    internal static string PausedKey(string id) => "paused:" + id;

    /// <summary>Saved source selections only, without exposing, probing or verifying paths.</summary>
    internal IReadOnlySet<string> ConfiguredSourceIds()
    {
        lock (_gate)
        {
            Dictionary<string, ConnectedSource> connected = LoadUnsafe();
            return DesktopIntegrationCatalog.All.Where(definition =>
                    GetSelection(connected, definition.Id, out _) is { Path.Length: > 0 })
                .Select(definition => definition.Id).ToHashSet(connected.Comparer);
        }
    }

    /// <summary>Every app PaRuX can read, whether it was found on this machine, and whether the user
    /// has connected it. Detection alone changes nothing.</summary>
    public List<DesktopIntegrationStatus> GetStatuses() => GetStatusesWithDetection(DesktopIntegrationCatalog.DetectPath);

    internal List<DesktopIntegrationStatus> GetStatusesWithDetection(Func<DesktopSourceDefinition, string?> detect)
    {
        Dictionary<string, ConnectedSource> connected;
        var preconditions = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (_gate)
        {
            var retained = LoadUnsafe();
            connected = new Dictionary<string, ConnectedSource>(retained, _reviewableState
                ? StringComparer.OrdinalIgnoreCase : retained.Comparer);
            if (_reviewableState)
            {
                foreach (DesktopSourceDefinition definition in DesktopIntegrationCatalog.All)
                {
                    var selected = GetSelection(connected, definition.Id, out _);
                    if (selected is not null)
                        preconditions.Add(definition.Id, new LocalSourceConnectPrecondition(false, selected.Revision).Encode());
                    else
                    {
                        if (!_absentRevisions.TryGetValue(definition.Id, out Guid stamp))
                            _absentRevisions.Add(definition.Id, stamp = Guid.NewGuid());
                        preconditions.Add(definition.Id, new LocalSourceConnectPrecondition(true, stamp).Encode());
                    }
                }
            }
        }
        var results = new List<DesktopIntegrationStatus>();

        foreach (DesktopSourceDefinition definition in DesktopIntegrationCatalog.All)
        {
            ConnectedSource? state = GetSelection(connected, definition.Id, out bool paused);
            string? detected = detect(definition);

            results.Add(new DesktopIntegrationStatus
            {
                Id = definition.Id,
                DisplayName = definition.DisplayName,
                Kind = definition.Kind,
                WhatItReads = definition.WhatItReads,
                Detected = detected != null,
                DetectedPath = detected,
                RequiresExplicitPath = definition.ProbePaths.Count == 0,
                Connected = state != null,
                ConnectedPath = state?.Path,
                ReadsPaused = paused,
                SelectionRevision = state?.Revision,
                ReviewedConnectPrecondition = preconditions.GetValueOrDefault(definition.Id),
                LastReadUtc = state?.LastReadUtc,
                LastItemCount = state?.LastItemCount ?? 0,
                LastError = state?.LastError
            });
        }
        return results;
    }

    /// <summary>
    /// Connects one source to one path. The path must exist and must be a directory or file the
    /// reader can actually use; a source that would read nothing is refused here rather than
    /// appearing connected and silently returning no results forever.
    /// </summary>
    public DesktopIntegrationStatus Connect(string id, string? path)
    {
        DesktopSourceDefinition definition = DesktopIntegrationCatalog.Find(id)
            ?? throw new InvalidDataException("Unknown desktop integration \"" + id + "\".");

        string resolved = ResolveSourcePath(definition, path);
        lock (_gate)
        {
            Dictionary<string, ConnectedSource> retained = LoadUnsafe();
            var connected = new Dictionary<string, ConnectedSource>(retained, retained.Comparer);
            connected.Remove(PausedKey(definition.Id));
            connected[definition.Id] = new ConnectedSource { Path = resolved };
            SaveUnsafe(connected);
        }

        return GetStatuses().First(s => s.Id == definition.Id);
    }

    internal DesktopIntegrationStatus? ConnectReviewedSelection(string id, string? explicitPath,
        LocalSourceConnectPrecondition expected, Func<DesktopSourceDefinition, string, string>? validatePath = null)
    {
        if (DesktopIntegrationCatalog.Find(id) is not { } definition || definition.Id != id)
            throw new InvalidDataException("Unknown local source.");
        if (string.IsNullOrWhiteSpace(explicitPath) || !string.Equals(explicitPath, explicitPath.Trim(), StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(explicitPath))
            throw new InvalidDataException("An exact local source path is required.");

        lock (_gate)
            if (!MatchesConnectPrecondition(LoadUnsafe(), id, expected)) return null;

        string resolved = validatePath is null ? ResolveSourcePath(definition, explicitPath) : validatePath(definition, explicitPath);
        lock (_gate)
        {
            var retained = LoadUnsafe();
            if (!MatchesConnectPrecondition(retained, id, expected)) return null;
            var next = new Dictionary<string, ConnectedSource>(retained, retained.Comparer);
            var selected = new ConnectedSource { Path = resolved };
            next.Remove(PausedKey(id));
            next[id] = selected;
            SaveUnsafe(next);
            return new DesktopIntegrationStatus
            {
                Id = id, DisplayName = definition.DisplayName, Kind = definition.Kind, WhatItReads = definition.WhatItReads,
                Connected = true, ConnectedPath = selected.Path, SelectionRevision = selected.Revision,
                ReviewedConnectPrecondition = new LocalSourceConnectPrecondition(false, selected.Revision).Encode()
            };
        }
    }

    private bool MatchesConnectPrecondition(Dictionary<string, ConnectedSource> retained, string id,
        LocalSourceConnectPrecondition expected)
    {
        if (!_reviewableState || expected.Revision == Guid.Empty) return false;
        ConnectedSource? current = GetSelection(retained, id, out _);
        return expected.RequiresAbsence
            ? current is null && _absentRevisions.GetValueOrDefault(id) == expected.Revision
            : current is not null && current.Revision == expected.Revision;
    }

    private static string ResolveSourcePath(DesktopSourceDefinition definition, string? path)
    {
        string resolved = (path ?? string.Empty).Trim();
        if (resolved.Length == 0)
        {
            resolved = DesktopIntegrationCatalog.DetectPath(definition)
                ?? throw new InvalidDataException(
                    definition.DisplayName + " was not found automatically. Choose the folder or file to read.");
        }

        resolved = Path.GetFullPath(resolved);
        bool isFile = File.Exists(resolved);
        bool isDirectory = Directory.Exists(resolved);
        if (!isFile && !isDirectory)
            throw new InvalidDataException("That path does not exist: " + resolved);

        if (definition.Reader == DesktopSourceReader.ChromiumBookmarks && !isFile)
            throw new InvalidDataException("Point this at the browser's \"Bookmarks\" file, not a folder.");
        if (definition.Reader is DesktopSourceReader.MarkdownVault or DesktopSourceReader.EmlFolder
                or DesktopSourceReader.MboxFolder or DesktopSourceReader.OfficeDocuments && !isDirectory)
            throw new InvalidDataException(definition.DisplayName + " reads a folder, not a single file.");

        return resolved;
    }

    /// <summary>Disconnects a source. Nothing was copied anywhere, so there is nothing to delete
    /// beyond the fact that it was connected.</summary>
    public void Disconnect(string id)
    {
        lock (_gate)
        {
            Dictionary<string, ConnectedSource> retained = LoadUnsafe();
            var connected = new Dictionary<string, ConnectedSource>(retained, retained.Comparer);
            bool active = connected.Remove(id);
            bool paused = connected.Remove(PausedKey(id));
            if (active || paused) SaveUnsafe(connected);
        }
    }

    internal LocalSourceRemovalReceipt? RemoveReviewedSelection(string id, Guid expected)
    {
        if (DesktopIntegrationCatalog.Find(id) is not { } definition || definition.Id != id) return null;
        lock (_gate)
            return RemoveCurrentSelection(LoadUnsafe(), definition.Id, expected, SaveUnsafe);
    }

    internal static LocalSourceRemovalReceipt? RemoveCurrentSelection(
        Dictionary<string, ConnectedSource> retained, string id, Guid expected,
        Action<Dictionary<string, ConnectedSource>> persist)
    {
        if (expected == Guid.Empty || GetSelection(retained, id, out _) is not { } selected
            || selected.Revision != expected) return null;

        var next = new Dictionary<string, ConnectedSource>(retained, retained.Comparer);
        // A retained pause takes precedence over any legacy active shadow. If
        // removal left the shadow behind it would silently start reading again.
        next.Remove(id);
        next.Remove(PausedKey(id));
        persist(next);
        return new(id, expected);
    }

    internal LocalSourceReadPolicyResult? SetReadsPaused(string id, Guid expected, bool paused)
    {
        if (DesktopIntegrationCatalog.Find(id) is not { } definition) return null;
        lock (_gate)
            return ChangeCurrentReadPolicy(LoadUnsafe(), definition.Id, expected, paused, SaveUnsafe);
    }

    // Only the already reviewed local selection is eligible. A pause/resume
    // replaces the in-memory identity after durable save; a reader admitted by
    // the previous object can neither publish its result nor update history.
    internal static LocalSourceReadPolicyResult? ChangeCurrentReadPolicy(
        Dictionary<string, ConnectedSource> retained, string id, Guid expected, bool pause,
        Action<Dictionary<string, ConnectedSource>> persist)
    {
        ConnectedSource? prior = GetSelection(retained, id, out bool paused);
        if (prior is null || expected == Guid.Empty || prior.Revision != expected) return null;
        if (pause == paused) return new(id, prior.Revision, paused);

        var next = new Dictionary<string, ConnectedSource>(retained, retained.Comparer);
        next.Remove(id);
        next.Remove(PausedKey(id));
        var selected = new ConnectedSource
        {
            Path = prior.Path, LastReadUtc = prior.LastReadUtc, LastItemCount = prior.LastItemCount, LastError = prior.LastError
        };
        next.Add(pause ? PausedKey(id) : id, selected);
        persist(next);
        return new(id, selected.Revision, pause);
    }

    internal static ConnectedSource? GetSelection(Dictionary<string, ConnectedSource> connected, string id, out bool paused)
    {
        // If both records exist (e.g. a legacy caller also picked the source),
        // do not let an active row override a retained explicit pause.
        paused = connected.TryGetValue(PausedKey(id), out ConnectedSource? selected);
        return paused ? selected : connected.GetValueOrDefault(id);
    }

    /// <summary>
    /// Reads everything a connected source currently holds, bounded by <paramref name="limits"/>.
    /// Read fresh each time rather than from an index: these files change constantly, and an answer
    /// from a stale copy of someone's inbox is worse than no answer.
    /// </summary>
    public List<DesktopItem> Read(string id, DesktopReadLimits? limits = null)
        => ReadCore(id, limits, expectedRevision: null);

    internal List<DesktopItem> ReadReviewedSelection(string id, Guid expectedRevision, DesktopReadLimits limits,
        CancellationToken ct = default)
        => ReadCore(id, limits, expectedRevision, ct);

    private List<DesktopItem> ReadCore(string id, DesktopReadLimits? limits, Guid? expectedRevision,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        limits ??= DesktopReadLimits.Default;
        DesktopSourceDefinition definition = DesktopIntegrationCatalog.Find(id)
            ?? throw new InvalidDataException("Unknown desktop integration \"" + id + "\".");

        ConnectedSource state;
        lock (_gate)
        {
            ConnectedSource? found = GetSelection(LoadUnsafe(), definition.Id, out bool paused);
            if (expectedRevision is Guid reviewed && (reviewed == Guid.Empty || found?.Revision != reviewed
                    || !string.Equals(definition.Id, id, StringComparison.Ordinal)))
                throw new InvalidOperationException("The local source selection changed. Refresh before trying again.");
            if (paused) throw new InvalidOperationException("Reads are paused for this local source.");
            if (found is null) throw new InvalidOperationException(definition.DisplayName + " is not connected.");
            state = found;
        }

        return ReadSelected(definition, state, limits, (current, path, budget) => ReadFrom(current, path, budget, ct), ct);
    }

    private List<DesktopItem> ReadSelected(DesktopSourceDefinition definition, ConnectedSource state,
        DesktopReadLimits limits, Func<DesktopSourceDefinition, string, DesktopReadLimits, List<DesktopItem>> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        List<DesktopItem> items;
        try
        {
            items = read(definition, state.Path, limits).Take(limits.MaxItems).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!TryRecord(definition.Id, state, 0, ex.Message))
                throw new InvalidOperationException("The local source selection changed during this read. Try again.");
            throw;
        }

        ct.ThrowIfCancellationRequested();
        if (!TryRecord(definition.Id, state, items.Count, null))
            throw new InvalidOperationException("The local source selection changed during this read. Try again.");
        return items;
    }

    /// <summary>Everything connected, in one list. Used by the model-facing search tool.</summary>
    public List<DesktopItem> ReadAllConnected(string? kind = null, DesktopReadLimits? limits = null) =>
        ReadAllConnectedForRequest(kind, default, limits);

    internal List<DesktopItem> ReadAllConnectedForRequest(string? kind, CancellationToken ct, DesktopReadLimits? limits = null) =>
        ReadAllConnected(kind, limits ?? DesktopReadLimits.Default,
            (definition, path, budget) => ReadFrom(definition, path, budget, ct), ct);

    internal List<DesktopItem> ReadAllConnected(string? kind, DesktopReadLimits limits,
        Func<DesktopSourceDefinition, string, DesktopReadLimits, List<DesktopItem>> read, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var admitted = new List<(DesktopSourceDefinition Definition, ConnectedSource State)>();
        lock (_gate)
        {
            var connected = LoadUnsafe();
            foreach (DesktopSourceDefinition definition in DesktopIntegrationCatalog.All)
            {
                if (!string.IsNullOrWhiteSpace(kind)
                    && !string.Equals(definition.Kind, kind, StringComparison.OrdinalIgnoreCase)) continue;
                if (GetSelection(connected, definition.Id, out bool paused) is { } state && !paused)
                    admitted.Add((definition, state));
            }
        }

        int collected = 0;
        var completed = new List<(DesktopSourceDefinition Definition, ConnectedSource State, List<DesktopItem> Items)>();
        foreach (var (definition, state) in admitted)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (!SelectionIsCurrent(LoadUnsafe(), definition.Id, state)) continue;
            }

            try
            {
                var items = ReadSelected(definition, state, limits, read, ct);
                completed.Add((definition, state, items));
                collected += items.Count;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // One unreadable or retired source does not take down the others.
            }
            if (collected >= limits.MaxItems) break;
        }

        ct.ThrowIfCancellationRequested();
        // A later read can outlive an earlier source's consent. Publish only items
        // still backed by that exact admitted selection, not one with the same path.
        lock (_gate)
        {
            var connected = LoadUnsafe();
            return completed.Where(group => SelectionIsCurrent(connected, group.Definition.Id, group.State))
                .SelectMany(group => group.Items).ToList();
        }
    }

    private static bool SelectionIsCurrent(Dictionary<string, ConnectedSource> connected, string id, ConnectedSource state) =>
        ReferenceEquals(GetSelection(connected, id, out bool paused), state) && !paused;

    private List<DesktopItem> ReadFrom(
        DesktopSourceDefinition definition, string path, DesktopReadLimits limits, CancellationToken ct)
    {
        switch (definition.Reader)
        {
            case DesktopSourceReader.MarkdownVault:
                return MarkdownNoteReader.Read(definition.Id, path, limits).ToList();

            case DesktopSourceReader.OfficeDocuments:
                return OfficeDocumentReader.Read(definition.Id, path, limits, ct, _officeDocumentRead).ToList();

            case DesktopSourceReader.ChromiumBookmarks:
                return BrowserBookmarkReader.Read(definition.Id, path, limits).ToList();

            case DesktopSourceReader.IcsCalendar:
                if (File.Exists(path)) return IcsCalendarReader.Read(definition.Id, path, limits).ToList();
                return EnumerateFiles(path, limits, ".ics")
                    .SelectMany(file => IcsCalendarReader.Read(definition.Id, file, limits))
                    .Take(limits.MaxItems)
                    .ToList();

            case DesktopSourceReader.EmlFolder:
                return EnumerateFiles(path, limits, ".eml")
                    .Select(file => MailMessageReader.ReadEmlFile(definition.Id, file, limits))
                    .Where(item => item != null)
                    .Select(item => item!)
                    .Take(limits.MaxItems)
                    .ToList();

            case DesktopSourceReader.MboxFolder:
                return EnumerateMboxFiles(path, limits)
                    .SelectMany(file => MailMessageReader.ReadMbox(definition.Id, file, limits))
                    .Take(limits.MaxItems)
                    .ToList();

            default:
                return new List<DesktopItem>();
        }
    }

    private static IEnumerable<string> EnumerateFiles(string root, DesktopReadLimits limits, string extension)
    {
        int scanned = 0;
        IEnumerator<string> enumerator;
        try { enumerator = Directory.EnumerateFiles(root, "*" + extension, SearchOption.AllDirectories).GetEnumerator(); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        using (enumerator)
        {
            while (true)
            {
                string current;
                try { if (!enumerator.MoveNext()) break; current = enumerator.Current; }
                catch (IOException) { break; }
                catch (UnauthorizedAccessException) { continue; }

                if (++scanned > limits.MaxFilesScanned) break;
                yield return current;
            }
        }
    }

    /// <summary>
    /// Thunderbird stores each folder as an extensionless mbox file beside a same-named .msf index
    /// and a .sbd directory of sub-folders. So "the mail files" are the extensionless ones, and the
    /// index files must be skipped or every folder is read twice - once as mail, once as binary.
    /// </summary>
    private static IEnumerable<string> EnumerateMboxFiles(string root, DesktopReadLimits limits)
    {
        foreach (string file in EnumerateFiles(root, limits, string.Empty))
        {
            string extension = Path.GetExtension(file);
            if (!string.IsNullOrEmpty(extension)
                && !string.Equals(extension, ".mbox", StringComparison.OrdinalIgnoreCase)) continue;
            yield return file;
        }
    }

    private bool TryRecord(string id, ConnectedSource admitted, int itemCount, string? error)
    {
        lock (_gate)
        {
            Dictionary<string, ConnectedSource> connected = LoadUnsafe();
            if (!TryRecordCurrentSelection(connected, id, admitted, itemCount, error, DateTime.UtcNow))
                return false;
            SaveUnsafe(connected);
            return true;
        }
    }

    // Called under the same lock as Connect/Disconnect. Identity, not path or
    // provider ID alone, distinguishes an explicit re-selection of the same path.
    internal static bool TryRecordCurrentSelection(Dictionary<string, ConnectedSource> connected,
        string id, ConnectedSource admitted, int itemCount, string? error, DateTime observedUtc)
    {
        if (!ReferenceEquals(GetSelection(connected, id, out bool paused), admitted) || paused)
            return false;
        admitted.LastReadUtc = observedUtc;
        admitted.LastItemCount = itemCount;
        admitted.LastError = error;
        return true;
    }

    private Dictionary<string, ConnectedSource> LoadUnsafe()
    {
        if (_cache != null) return _cache;
        try
        {
            string text = File.ReadAllText(StorePath);
            _cache = JsonSerializer.Deserialize<Dictionary<string, ConnectedSource>>(text, JsonOptions);
            if (_cache is not null)
            {
                using JsonDocument document = JsonDocument.Parse(text);
                _reviewableState = document.RootElement.ValueKind == JsonValueKind.Object
                    && UniqueProperties(document.RootElement)
                    && document.RootElement.EnumerateObject().All(entry =>
                        entry.Value.ValueKind == JsonValueKind.Object && UniqueProperties(entry.Value)
                        && entry.Value.EnumerateObject().All(field => IsKnownSelectionField(field.Name)))
                    && IsReviewableState(_cache);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Unlike a corrupt or inaccessible file, positive absence permits a
            // new reviewed selection. Keep the existing legacy fail-soft behavior.
            _reviewableState = true;
        }
        catch { /* a corrupt file means nothing is connected; it is not reviewed absence */ }
        return _cache ??= new Dictionary<string, ConnectedSource>(StringComparer.OrdinalIgnoreCase);
    }

    private static bool UniqueProperties(JsonElement value)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return value.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static bool IsKnownSelectionField(string name) =>
        string.Equals(name, "path", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "lastReadUtc", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "lastItemCount", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "lastError", StringComparison.OrdinalIgnoreCase);

    private static bool IsReviewableState(Dictionary<string, ConnectedSource> sources) =>
        sources.All(pair => pair.Value is { Path.Length: > 0 }
            && Path.IsPathFullyQualified(pair.Value.Path)
            && DesktopIntegrationCatalog.All.Any(definition =>
                pair.Key == definition.Id || pair.Key == PausedKey(definition.Id)));

    private void SaveUnsafe(Dictionary<string, ConnectedSource> connected)
    {
        Directory.CreateDirectory(_stateDirectory);
        string temporary = Path.Combine(_stateDirectory, ".desktop-integrations-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(stream, connected, JsonOptions);
            }
            if (File.Exists(StorePath))
                File.Replace(temporary, StorePath, destinationBackupFileName: null, ignoreMetadataErrors: false);
            else
                File.Move(temporary, StorePath);
            // Changing another slot or writing read diagnostics must not retire
            // an exact review. A real selection, pause or removal does retire it.
            if (_cache is { } previous)
                foreach (var definition in DesktopIntegrationCatalog.All)
                    if (!ReferenceEquals(GetSelection(previous, definition.Id, out _),
                            GetSelection(connected, definition.Id, out _)))
                        _absentRevisions.Remove(definition.Id);
            _cache = connected;
            _reviewableState = IsReviewableState(connected);
        }
        finally
        {
            if (created)
                try { File.Delete(temporary); } catch { /* best effort cleanup */ }
        }
    }

    internal sealed class ConnectedSource
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid Revision { get; } = Guid.NewGuid();
        public string Path { get; set; } = string.Empty;
        public DateTime? LastReadUtc { get; set; }
        public int LastItemCount { get; set; }
        public string? LastError { get; set; }
    }
}
