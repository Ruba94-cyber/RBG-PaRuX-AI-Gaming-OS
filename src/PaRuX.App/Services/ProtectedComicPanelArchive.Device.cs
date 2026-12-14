using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace PaRuX.Services;

internal sealed partial class ProtectedComicPanelArchive
{
    // Deliberately outside PaRuXRoot, including portable PaRuXData. The ordinary
    // history/attachment archives, sync serializers and artifact roots never get this path.
    internal static ProtectedComicPanelArchive ForCurrentDevice() => new(OpenDeviceArchive,
        (bytes, identity) => ProtectedData.Protect(bytes, identity, DataProtectionScope.CurrentUser),
        (bytes, identity) => ProtectedData.Unprotect(bytes, identity, DataProtectionScope.CurrentUser));

    private static SqliteConnection? OpenDeviceArchive(bool create)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(AppPaths.LocalAppData)
            || !Path.IsPathFullyQualified(AppPaths.PaRuXRoot)) return null;
        string local = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.LocalAppData));
        string desktop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.PaRuXRoot));
        string? volume = Path.GetPathRoot(local);
        if (volume is not { Length: 3 } || volume[1] != ':' || new DriveInfo(volume).DriveType != DriveType.Fixed
            || !WalkDirectory(local, create: false)) return null;

        string workspace = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(desktop.ToUpperInvariant())));
        string archive = Path.Combine(local, "PaRuX.Private", "comic-panels-v1", workspace);
        if (Under(archive, desktop) || Under(desktop, archive) || !WalkDirectory(archive, create)) return null;
        string file = Path.Combine(archive, "panels.sqlite");
        if (!OrdinaryFileOrAbsent(file, allowMissing: create)) return null;
        // Never allow SQLite to follow a redirected sidecar during open/recovery.
        foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
            if (!OrdinaryFileOrAbsent(file + suffix, allowMissing: true)) return null;

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
            Pooling = false, DefaultTimeout = 3,
        }.ToString());
        try
        {
            connection.Open();
            if (create)
            {
                using var require = connection.CreateCommand();
                require.CommandText = "PRAGMA synchronous=FULL;";
                require.ExecuteNonQuery();
            }
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static bool WalkDirectory(string path, bool create)
    {
        string? root = Path.GetPathRoot(path);
        if (root is null || !OrdinaryPath(root, directory: true)) return false;
        string current = root;
        foreach (string segment in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (create && !Directory.Exists(current)) Directory.CreateDirectory(current);
            if (!OrdinaryPath(current, directory: true)) return false;
        }
        return true;
    }

    private static bool OrdinaryFileOrAbsent(string path, bool allowMissing)
    {
        try { return OrdinaryPath(path, directory: false); }
        catch (FileNotFoundException) when (allowMissing) { return true; }
    }

    private static bool OrdinaryPath(string path, bool directory)
    {
        const FileAttributes recall = (FileAttributes)0x00440000;
        FileAttributes value = File.GetAttributes(path);
        return (value & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline | recall)) == 0
            && value.HasFlag(FileAttributes.Directory) == directory;
    }

    private static bool Under(string path, string folder) => path.Equals(folder, StringComparison.OrdinalIgnoreCase)
        || Path.GetRelativePath(folder, path) is string relative && !Path.IsPathRooted(relative)
            && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
