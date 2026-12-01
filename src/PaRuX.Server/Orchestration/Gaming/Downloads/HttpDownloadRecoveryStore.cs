using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PaRuX.Server.Orchestration.Gaming.Downloads;

/// <summary>
/// Owner-queued HTTP jobs recovered into a paused queue after restarting Core.
/// Full URLs (including signed query strings) and destinations are encrypted by
/// Windows DPAPI for the current user, never written to ordinary history or logs.
/// This is a separate, bounded sidecar with its own entropy; no startup transfer.
/// </summary>
internal sealed class HttpDownloadRecoveryStore
{
    internal sealed record Entry(
        string Id, string Target, string FileName, string Directory, string? ExpectedSha256,
        int Priority, DateTime CreatedUtc);

    private const int MaxItems = 200;
    private const int MaxEncryptedBytes = 1024 * 1024;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PaRuX.HttpDownloadRecovery.v1");
    private readonly string _path;

    internal HttpDownloadRecoveryStore(string path) => _path = Path.GetFullPath(path);

    internal void Save(IReadOnlyList<Entry> entries)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (entries.Count > MaxItems) throw new InvalidOperationException("Too many HTTP recovery jobs.");
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        if (!ManualGameLibrary.IsSafeDirectory(directory))
            throw new InvalidDataException("HTTP recovery directory is unsafe.");
        if (entries.Count == 0)
        {
            if (File.Exists(_path) && (File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("HTTP recovery file cannot be a link.");
            if (File.Exists(_path)) File.Delete(_path);
            return;
        }
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(entries);
        byte[] sealedBytes;
        try
        {
            if (plain.Length > MaxEncryptedBytes / 2)
                throw new InvalidDataException("Too much HTTP recovery metadata.");
            sealedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
        if (sealedBytes.Length > MaxEncryptedBytes)
            throw new InvalidDataException("Encrypted HTTP recovery data is too large.");
        string tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (File.Exists(_path) && (File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("HTTP recovery file cannot be a link.");
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       16 * 1024, FileOptions.WriteThrough))
            {
                file.Write(sealedBytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(tmp, _path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (IOException) { }
        }
    }

    internal IReadOnlyList<Entry> Load()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(_path)) return Array.Empty<Entry>();
        var info = new FileInfo(_path);
        if (!ManualGameLibrary.IsSafeDirectory(Path.GetDirectoryName(_path)!) ||
            info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
            info.Length is < 1 or > MaxEncryptedBytes)
            throw new InvalidDataException("HTTP recovery sidecar is linked or too large.");
        byte[] sealedBytes = File.ReadAllBytes(_path);
        byte[] plain;
        try { plain = ProtectedData.Unprotect(sealedBytes, Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("HTTP recovery sidecar cannot be opened by this Windows user.", ex);
        }
        try
        {
            if (plain.Length > MaxEncryptedBytes / 2)
                throw new InvalidDataException("HTTP recovery payload is too large.");
            Entry[] items = JsonSerializer.Deserialize<Entry[]>(plain) ?? Array.Empty<Entry>();
            if (items.Length > MaxItems || items.Any(item => item is null))
                throw new InvalidDataException("Stored HTTP jobs contain unsafe records.");
            return items;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("HTTP recovery data is malformed.", ex);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
