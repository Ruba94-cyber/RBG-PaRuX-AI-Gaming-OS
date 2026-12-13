using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;

/// <summary>Where a resolved mapping came from.</summary>
public enum PadMappingSource { None, GameProfile, DeviceMapping }

public sealed record ResolvedPadMapping(PadMapping? Mapping, PadMappingSource Source, string? Error);

/// <summary>
/// Per-game controller mappings keyed by (game id, physical-device hash). Both ids are stored only as SHA-256, the same
/// privacy rule as <see cref="RawPadMappingStore"/>. A corrupt file is preserved, never overwritten. Selection falls back
/// to the per-device mapping when a game has no profile (<see cref="Resolve"/>).
/// </summary>
public sealed class GamePadProfileStore
{
    private const int Version = 1;
    private const long MaxProfileBytes = 16 * 1024;
    private readonly string _directory;
    private readonly RawPadMappingStore _deviceStore;
    private sealed record Stored(int Version, string GameHash, string DeviceHash, PadMapping Mapping);

    public GamePadProfileStore(RawPadMappingStore deviceStore)
        : this(Path.Combine(PaRuXDataRoot.Path, "gaming", "raw-pad-game-profiles"), deviceStore) { }

    internal GamePadProfileStore(string directory, RawPadMappingStore deviceStore)
    {
        _directory = directory;
        _deviceStore = deviceStore;
    }

    private static string? Hash(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 300 || value.Any(char.IsControl)) return null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private string FileFor(string gameHash, string deviceHash) => Path.Combine(_directory, gameHash + "_" + deviceHash + ".json");

    public PadMapping? Load(string gameId, string deviceId, out string? error)
    {
        error = null;
        string? g = Hash(gameId), d = Hash(deviceId);
        if (g is null || d is null) { error = "Select a valid game and physical gamepad."; return null; }
        string path = FileFor(g, d);
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            { error = "The saved game profile is not a valid regular file."; return null; }

            // Bound the bytes on the opened handle. A pre-open length alone
            // cannot bound a later ReadAllText if the file grows or is replaced.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            if (length is <= 0 or > MaxProfileBytes)
            { error = "The saved game profile is not a valid regular file."; return null; }
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
            { error = "The saved game profile is not a valid regular file."; return null; }

            // Keep the existing BOM-aware read behavior, but never let default
            // dictionary/object deserialization choose the last repeated value.
            using var reader = new StreamReader(new MemoryStream(bytes));
            using var document = JsonDocument.Parse(reader.ReadToEnd());
            JsonElement root = document.RootElement;
            if (!HasUnambiguousMapping(root))
            { error = "The saved game profile is invalid; it was preserved without changes."; return null; }
            Stored? data = root.Deserialize<Stored>();
            if (data is null || data.Version != Version || data.GameHash != g || data.DeviceHash != d ||
                data.Mapping is null || data.Mapping.Validate() is not null)
            { error = "The saved game profile is invalid; it was preserved without changes."; return null; }
            return data.Mapping;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        { error = "The saved game profile cannot be read; it was preserved without changes."; return null; }
    }

    private static bool HasUnambiguousMapping(JsonElement root)
    {
        if (!HasUniqueNames(root) || !root.TryGetProperty(nameof(Stored.Mapping), out JsonElement mapping)
            || !HasUniqueNames(mapping)) return false;
        if (!mapping.TryGetProperty(nameof(PadMapping.Buttons), out JsonElement buttons)) return true;
        if (buttons.ValueKind != JsonValueKind.Object) return false;

        // Integer dictionary converters may accept spellings such as 0 and 00
        // for the same source button. They cannot represent independent choices.
        var indices = new HashSet<int>();
        foreach (var button in buttons.EnumerateObject())
        {
            if (!int.TryParse(button.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)
                || !indices.Add(index)) return false;
        }
        return true;
    }

    private static bool HasUniqueNames(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in obj.EnumerateObject())
            if (!names.Add(field.Name)) return false;
        return true;
    }

    public bool Save(string gameId, string deviceId, PadMapping mapping, out string? error)
    {
        error = null;
        string? g = Hash(gameId), d = Hash(deviceId);
        if (g is null || d is null) { error = "Select a valid game and physical gamepad."; return false; }
        if (mapping is null) { error = "Choose a mapping."; return false; }
        if (mapping.Validate() is { } problem) { error = problem; return false; }
        string target = FileFor(g, d);
        string? temp = null;
        try
        {
            Directory.CreateDirectory(_directory);
            _ = Load(gameId, deviceId, out string? existing);
            if (existing is not null) { error = existing; return false; }
            temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(new Stored(Version, g, d, mapping));
            if (json.Length > MaxProfileBytes) { error = "The mapping is too large."; return false; }
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, target, overwrite: true);
            temp = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        { error = "The game profile could not be saved."; return false; }
        finally
        {
            if (temp is not null)
                try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public bool Delete(string gameId, string deviceId)
    {
        string? g = Hash(gameId), d = Hash(deviceId);
        if (g is null || d is null) return false;
        try { File.Delete(FileFor(g, d)); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Game profile first (when a game is known), otherwise the per-device mapping. A damaged game profile is
    /// reported and the device mapping is used instead, so a broken file can never leave the pad unmapped.</summary>
    public ResolvedPadMapping Resolve(string deviceId, string? gameId)
    {
        string? error = null;
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            PadMapping? game = Load(gameId, deviceId, out error);
            if (game is not null) return new(game, PadMappingSource.GameProfile, null);
        }
        PadMapping? device = _deviceStore.Load(deviceId, out string? deviceError);
        if (device is not null) return new(device, PadMappingSource.DeviceMapping, error);
        return new(null, PadMappingSource.None, error ?? deviceError);
    }
}
