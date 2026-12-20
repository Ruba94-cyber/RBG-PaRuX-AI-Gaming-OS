using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

internal enum GameControllerProfileRemoval { Removed, NotFound, StorageRefused }

/// <summary>
/// Controller profiles that belong to one game (dead zones, inversion, A/B swap, slot), the per-game profiles Steam Input and
/// Playnite's fullscreen mode offer. A game without its own profile uses the global one. Stored atomically in one small file;
/// an incomplete or unreadable snapshot is never used to authorize a write.
/// </summary>
public sealed class GameControllerProfileStore
{
    internal const int MaximumProfiles = 500;
    internal const int MaximumKeyLength = 128;
    private const long MaxFileBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions StrictSchema = new(JsonOptions)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, GamingControllerProfile> _profiles = new(StringComparer.Ordinal);

    private bool _writeEligible;
    // Null denotes an observed missing file only when _writeEligible is true.
    private byte[]? _loadedHash;
    private long _editGeneration;

    public GameControllerProfileStore() : this(PaRuXDataRoot.Combine("server", "game-controller-profiles.json")) { }

    public GameControllerProfileStore(string path)
    {
        _path = path;
        Load();
    }

    /// <summary>Null when the key is acceptable, otherwise the reason. Keys are the library's title keys, so they are short printable text.</summary>
    public static string? ValidateKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "A game key is required.";
        if (key.Length > MaximumKeyLength) return "The game key is too long.";
        if (key.Any(char.IsControl)) return "The game key contains control characters.";
        // JSON serialization replaces lone UTF-16 surrogates with U+FFFD. A game
        // key must retain its exact identity across an atomic save and reopen.
        try { StrictUtf8.GetByteCount(key); }
        catch (System.Text.EncoderFallbackException) { return "The game key contains invalid Unicode."; }
        return null;
    }

    public GamingControllerProfile? Get(string titleKey)
    {
        lock (_gate) return _profiles.TryGetValue(titleKey, out GamingControllerProfile? p) ? Detach(p) : null;
    }

    public int Count { get { lock (_gate) return _profiles.Count; } }

    internal enum ReviewedEdit { Applied, Changed, Invalid, Unavailable }

    internal bool TryReadReviewed(string titleKey, out long generation, out GamingControllerProfile? own)
    {
        lock (_gate)
        {
            generation = _editGeneration;
            own = null;
            if (!_writeEligible || !MatchesLoadedSnapshot()) return false;
            if (_profiles.TryGetValue(titleKey, out var saved)) own = Detach(saved);
            return true;
        }
    }

    internal ReviewedEdit ApplyReviewed(string titleKey, long generation, ReviewedGameControllerFeelEdit edit,
        Func<bool> stillCurrent, out GamingControllerProfile? applied)
    {
        lock (_gate)
        {
            applied = null;
            if (generation != _editGeneration || !stillCurrent()) return ReviewedEdit.Changed;
            if (!_writeEligible || !MatchesLoadedSnapshot()) return ReviewedEdit.Unavailable;
            var next = new Dictionary<string, GamingControllerProfile>(_profiles, StringComparer.Ordinal);
            if (edit.Action == ReviewedGameControllerFeelEdit.Remove)
            {
                if (!next.Remove(titleKey)) return ReviewedEdit.Changed;
            }
            else
            {
                if (edit.Values?.ApplyTo(next.GetValueOrDefault(titleKey)) is not { } replacement) return ReviewedEdit.Invalid;
                if (!next.ContainsKey(titleKey) && next.Count >= MaximumProfiles) return ReviewedEdit.Unavailable;
                applied = replacement;
                next[titleKey] = replacement;
            }
            if (!Persist(next, stillCurrent)) return ReviewedEdit.Unavailable;
            if (applied is not null) applied = Detach(applied);
            return ReviewedEdit.Applied;
        }
    }

    /// <returns>Null on success, otherwise the reason. Nothing is stored on failure.</returns>
    public string? Save(string titleKey, GamingControllerProfile profile)
    {
        string? keyError = ValidateKey(titleKey);
        if (keyError != null) return keyError;
        // The record is immutable except for its dictionary. Only the detached map
        // is admitted, written, and retained by the store.
        if (profile.ButtonRemap is null) return "Button remap is missing.";
        if (profile.ButtonRemap.Count > GamingControllerProfile.RemappableButtons.Count)
            return "Too many button remaps.";
        GamingControllerProfile snapshot = Detach(profile);
        string? error = snapshot.Validate();
        if (error != null) return error;
        lock (_gate)
        {
            if (!_writeEligible) return "The stored controller profiles could not be verified. Reopen PaRuX after recovering the file.";
            if (!_profiles.ContainsKey(titleKey) && _profiles.Count >= MaximumProfiles)
                return "At most " + MaximumProfiles + " games can have their own controller profile.";
            var next = new Dictionary<string, GamingControllerProfile>(_profiles, StringComparer.Ordinal) { [titleKey] = snapshot };
            return Persist(next) ? null : "The controller profile could not be saved.";
        }
    }

    internal GameControllerProfileRemoval Remove(string titleKey)
    {
        lock (_gate)
        {
            if (!_writeEligible) return GameControllerProfileRemoval.StorageRefused;
            if (!_profiles.ContainsKey(titleKey))
                return MatchesLoadedSnapshot() ? GameControllerProfileRemoval.NotFound : GameControllerProfileRemoval.StorageRefused;
            var next = new Dictionary<string, GamingControllerProfile>(_profiles, StringComparer.Ordinal);
            next.Remove(titleKey);
            return Persist(next) ? GameControllerProfileRemoval.Removed : GameControllerProfileRemoval.StorageRefused;
        }
    }

    private static GamingControllerProfile Detach(GamingControllerProfile source) =>
        source with { ButtonRemap = new Dictionary<ushort, ushort>(source.ButtonRemap) };

    private bool Persist(Dictionary<string, GamingControllerProfile> next, Func<bool>? stillCurrent = null)
    {
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool ownsTemp = false;
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(next, JsonOptions);
            if (bytes.LongLength > MaxFileBytes) return false;
            byte[] writtenHash = SHA256.HashData(bytes);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                stream.Write(bytes);
            }
            // Recheck after staging to avoid publishing from an observed stale base.
            // This is not a cross-process compare-and-swap.
            if (!MatchesLoadedSnapshot() || stillCurrent?.Invoke() == false) return false;
            File.Move(temp, _path, overwrite: _loadedHash is not null);
            ownsTemp = false;
            _profiles = next;
            _loadedHash = writtenHash;
            _editGeneration++;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            if (ownsTemp)
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private bool MatchesLoadedSnapshot() =>
        TryReadSnapshot(out byte[]? current) &&
        (current is null ? _loadedHash is null : _loadedHash is not null &&
            SHA256.HashData(current).AsSpan().SequenceEqual(_loadedHash));

    // Do not use File.Exists: Windows can return false for unreadable paths.
    // Read a bounded snapshot from one handle, and detect growth during the read.
    private bool TryReadSnapshot(out byte[]? bytes)
    {
        bytes = null;
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long size = stream.Length;
            if (size > MaxFileBytes) return false;
            var snapshot = new byte[(int)size];
            stream.ReadExactly(snapshot);
            if (stream.ReadByte() != -1) return false;
            bytes = snapshot;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private void Load()
    {
        if (!TryReadSnapshot(out byte[]? bytes)) return;
        if (bytes is null)
        {
            _writeEligible = true;
            return;
        }

        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes));
            string text = reader.ReadToEnd();
            var loaded = JsonSerializer.Deserialize<Dictionary<string, GamingControllerProfile>>(text, JsonOptions);
            if (loaded is null) return;
            // The existing read-only behavior keeps valid entries from a mixed snapshot.
            _profiles = loaded.Where(kv => ValidateKey(kv.Key) is null && kv.Value is not null && kv.Value.Validate() is null)
                .Take(MaximumProfiles).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            if (_profiles.Count != loaded.Count) return;

            // Maps silently collapse repeated keys and serializers ignore new fields by default.
            // Neither snapshot can be replaced without potentially dropping data.
            using var document = JsonDocument.Parse(text);
            if (HasRepeatedFields(document.RootElement, StringComparer.Ordinal)) return;
            foreach (var game in document.RootElement.EnumerateObject())
            {
                if (HasRepeatedFields(game.Value, StringComparer.OrdinalIgnoreCase)) return;
                if (game.Value.Deserialize<GamingControllerProfile>(StrictSchema) is null) return;
                foreach (var field in game.Value.EnumerateObject())
                {
                    if (field.Name.Equals(nameof(GamingControllerProfile.ButtonRemap), StringComparison.OrdinalIgnoreCase)
                        && HasRepeatedFields(field.Value, StringComparer.Ordinal, mapButton: true)) return;
                }
            }
            _loadedHash = SHA256.HashData(bytes);
            _writeEligible = true;
        }
        catch (JsonException) { }
    }

    private static bool HasRepeatedFields(JsonElement map, StringComparer comparer, bool mapButton = false)
    {
        var names = new HashSet<string>(comparer);
        var buttons = new HashSet<ushort>();
        foreach (var pair in map.EnumerateObject())
        {
            if (mapButton ? !pair.Name.All(char.IsAsciiDigit) ||
                !ushort.TryParse(pair.Name, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out ushort bit) || !buttons.Add(bit)
                : !names.Add(pair.Name))
                return true;
        }
        return false;
    }
}
