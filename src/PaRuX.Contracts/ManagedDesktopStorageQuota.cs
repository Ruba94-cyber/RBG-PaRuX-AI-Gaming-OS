using System.Text.Json;

namespace PaRuX.Contracts;

/// <summary>PaRuX-owned output inventory and persisted owner limit for Core's staged 3D publication.</summary>
internal static class ManagedDesktopStorageQuota
{
    internal const int MaximumGigabytes = 400;
    internal const int DefaultGigabytes = 350;
    internal const int MinimumGigabytes = 10;
    internal const int MaximumSettingsBytes = 1024 * 1024;

    private const long Gigabyte = 1024L * 1024 * 1024;
    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static (string Name, string Path)[] Categories(string root) =>
    [
        ("Conversation history", Path.Combine(root, "history")),
        ("Attachments", Path.Combine(root, "attachments")),
        ("Generated images", Path.Combine(root, "generated", "images")),
        ("Generated videos", Path.Combine(root, "generated", "videos")),
        ("Generated audio", Path.Combine(root, "generated", "audio")),
        ("Generated 3D", MeshRoot(root)),
        ("Backups", Path.Combine(root, "backups"))
    ];

    private static string MeshRoot(string root) => Path.Combine(root, "generated", "3d");

    internal static long ReadOwnerLimit(string root)
    {
        try
        {
            RequireOrdinaryDirectory(root);
            string path = Path.Combine(root, "settings.json");
            var attrs = ReadAttributes(path);
            if (attrs is null)
            {
                if (ReadAttributes(path + ".bak") is not null || ReadAttributes(path + ".tmp") is not null)
                    throw InvalidOwnerSetting();
                return DefaultGigabytes * Gigabyte;
            }
            if ((attrs.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw InvalidOwnerSetting();
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long length = input.Length;
            if (length <= 0 || length > MaximumSettingsBytes) throw InvalidOwnerSetting();
            byte[] bytes = new byte[(int)length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw InvalidOwnerSetting();
            ReadOnlyMemory<byte> json = bytes;
            if (bytes.AsSpan().StartsWith("\uFEFF"u8)) json = json[3..];
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = 64,
                AllowDuplicateProperties = false
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw InvalidOwnerSetting();
            int? quota = null;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (!property.Name.Equals("StorageQuotaGigabytes", StringComparison.OrdinalIgnoreCase)) continue;
                if (!property.NameEquals("StorageQuotaGigabytes") || quota.HasValue
                    || property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int value)
                    || value is < MinimumGigabytes or > MaximumGigabytes)
                    throw InvalidOwnerSetting();
                quota = value;
            }
            return (quota ?? DefaultGigabytes) * Gigabyte;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            throw InvalidOwnerSetting();
        }

        static InvalidDataException InvalidOwnerSetting() =>
            new("PaRuX could not verify the saved storage quota. Open Settings and save a valid quota before exporting 3D files.");
    }

    /// <summary>
    /// Samples the post-publication footprint. The completed staging file already contributes
    /// its bytes; only an exact observed destination can stop contributing on explicit replacement.
    /// This is not a reservation or a guarantee about concurrent filesystem changes.
    /// </summary>
    internal static void Require3dPublication(string root, string stagingPath, string destinationPath,
        bool replaceDestination, long expectedStagingBytes, CancellationToken ct, Action? afterScanForTests = null)
    {
        ct.ThrowIfCancellationRequested();
        long limit = ReadOwnerLimit(root);
        long projected = SampleProjected3dBytes(root, stagingPath, destinationPath, replaceDestination, expectedStagingBytes, ct);
        afterScanForTests?.Invoke();
        ct.ThrowIfCancellationRequested();
        long confirmed = ReadOwnerLimit(root);
        ct.ThrowIfCancellationRequested();
        if (confirmed != limit)
            throw new InvalidDataException("The saved PaRuX storage quota changed while the 3D output was being checked. Try again.");
        if (projected > confirmed)
            throw new InvalidDataException("PaRuX's managed storage quota would be exceeded. Increase it in Settings or remove local media/history.");
    }

    internal static long SampleProjected3dBytes(string root, string stagingPath, string destinationPath,
        bool replaceDestination, long expectedStagingBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            string meshRoot = MeshRoot(root);
            stagingPath = Path.GetFullPath(stagingPath);
            destinationPath = Path.GetFullPath(destinationPath);
            if (expectedStagingBytes <= 0 || !string.Equals(Path.GetDirectoryName(stagingPath), meshRoot, PathComparison)
                || !string.Equals(Path.GetDirectoryName(destinationPath), meshRoot, PathComparison)
                || string.Equals(stagingPath, destinationPath, PathComparison))
                throw InvalidInventory();
            RequireOrdinaryDirectory(root);
            RequireOrdinaryDirectory(Path.Combine(root, "generated"));
            RequireOrdinaryDirectory(meshRoot);

            long total = 0;
            bool stageFound = false;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var category in Categories(root))
            {
                ct.ThrowIfCancellationRequested();
                if (ReadAttributes(category.Path) is null) continue;
                RequireOrdinaryDirectory(category.Path);
                foreach (string file in Directory.EnumerateFiles(category.Path, "*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    var info = new FileInfo(file);
                    if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        throw InvalidInventory();
                    long length = info.Length;
                    if (string.Equals(file, stagingPath, StringComparison.Ordinal))
                    {
                        if (stageFound || length != expectedStagingBytes) throw InvalidInventory();
                        stageFound = true;
                    }
                    // Exact enumerated spelling only. A case alias, short name, or other
                    // hard-link path never earns credit; at worst we conservatively overcount.
                    if (replaceDestination && string.Equals(file, destinationPath, StringComparison.Ordinal)) continue;
                    total = checked(total + length);
                }
            }

            ct.ThrowIfCancellationRequested();
            if (!stageFound) throw InvalidInventory();
            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            throw InvalidInventory();
        }

        static InvalidDataException InvalidInventory() =>
            new("PaRuX could not verify the managed storage needed for the 3D output.");
    }

    private static void RequireOrdinaryDirectory(string path)
    {
        if (ReadAttributes(path) is not { } attrs || (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException("PaRuX could not verify the managed storage needed for the 3D output.");
    }

    private static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
