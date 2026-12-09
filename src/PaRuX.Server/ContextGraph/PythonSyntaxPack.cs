using System.Security.Cryptography;

namespace PaRuX.Server.ContextGraph;

/// <summary>Admits only the exact reviewed Python AST pack, keeping read-only leases on
/// the executable, native dependencies, import path, standard library and worker.
/// Pack integrity is not operating-system confinement. This verifier never launches a process.</summary>
internal sealed class PythonSyntaxPack : IDisposable
{
    internal const string RelativeDirectory = "python-syntax";
    private static readonly (string Name, int Bytes, string Sha256)[] Files =
    [
        ("LICENSE.txt", 35407, "935cf13e19f8c31b497d20b05d73623431a226b230c3599bc30fa3348979bc68"),
        ("python.exe", 105696, "ea34f2b17bafae58479d70d99d55cb01df65400ded3a9465ba7f1c6637adf8bc"),
        ("python315._pth", 15, "bbb93469d0ede527c47ddd010932d2d037924b17cf6f92a37500ad70120ff581"),
        ("python315.dll", 7886048, "62507168f11f1a9bb6c6982322e0320477cf703a7382bdbe608a124a457126b1"),
        ("python315.zip", 4738239, "9f8f1c055fca8ddb32aa6d789866c11d4639be9cb0b3e4597a20a90ead580a91"),
        ("vcruntime140.dll", 178616, "d1f4225df2cd877dbf130d5668a021dce3f94118455ff5ec952061c30afc9ce7"),
        ("worker.py", 4349, "895c2e98023d247a6dfb0bc7e6945c9bf33ccbd43d855d2c3df11a38e13bd614"),
    ];

    private readonly List<FileStream> _files;
    internal string Root { get; }
    internal string Executable => Path.Combine(Root, "python.exe");
    internal string Worker => Path.Combine(Root, "worker.py");

    private PythonSyntaxPack(string root, List<FileStream> files) => (Root, _files) = (root, files);

    private static string AppPackPath => Path.Combine(AppContext.BaseDirectory, RelativeDirectory);
    private static bool SupportsAppPack => OperatingSystem.IsWindows() &&
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
        System.Runtime.InteropServices.Architecture.X64;
    internal static bool AppPackMayBePresent => SupportsAppPack && Directory.Exists(AppPackPath);

    internal static PythonSyntaxPack? TryOpenAppPack(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return SupportsAppPack ? TryOpenDirectory(AppPackPath, cancellationToken) : null;
    }

    // Internal verifier for known package locations. No endpoint or workspace can configure this path.
    internal static PythonSyntaxPack? TryOpenDirectory(string root, CancellationToken cancellationToken)
    {
        List<FileStream>? files = new(Files.Length);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = NormalizeOrdinaryLocalRoot(root);
            RequireExactEntries(path, Files.Select(file => file.Name).ToArray());
            foreach (var (name, bytes, sha256) in Files)
                files.Add(OpenPinned(Path.Combine(path, name), bytes, sha256, cancellationToken));
            RequireExactEntries(path, Files.Select(file => file.Name).ToArray());
            cancellationToken.ThrowIfCancellationRequested();
            var pack = new PythonSyntaxPack(path, files);
            files = null;
            return pack;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or System.Security.SecurityException or NotSupportedException or ArgumentException)
        {
            return null;
        }
        finally
        {
            if (files is not null)
                foreach (FileStream open in files) open.Dispose();
        }
    }

    private static string NormalizeOrdinaryLocalRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("A local syntax package is required.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (new DriveInfo(Path.GetPathRoot(full)!).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory)
            throw new InvalidDataException("A local syntax package is required.");
        for (DirectoryInfo? part = new(full); part != null; part = part.Parent)
            RequireOrdinaryDirectory(part.FullName);
        return full;
    }

    private static void RequireExactEntries(string path, params string[] expected)
    {
        RequireOrdinaryDirectory(path);
        var names = new HashSet<string>(expected, StringComparer.Ordinal);
        // Reject unexpected entries as soon as possible instead of reading an unbounded inventory.
        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
            if (!names.Remove(Path.GetFileName(entry)))
                throw new InvalidDataException("Unexpected optional syntax package contents.");
        if (names.Count != 0) throw new InvalidDataException("Incomplete optional syntax package.");
    }

    private static void RequireOrdinaryDirectory(string path)
    {
        FileAttributes flags = File.GetAttributes(path);
        if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException("An ordinary syntax package directory is required.");
    }

    private static void RequireOrdinaryFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("An ordinary syntax package file is required.");
    }

    private static FileStream OpenPinned(string path, int length, string digest, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireOrdinaryFile(path);
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        try
        {
            if (file.Length != length) throw new InvalidDataException("Invalid syntax package file length.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[65536];
            int remaining = length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = file.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                if (read == 0) throw new InvalidDataException("Truncated syntax package file.");
                hash.AppendData(buffer, 0, read);
                remaining -= read;
            }
            if (file.ReadByte() != -1 || !string.Equals(
                Convert.ToHexStringLower(hash.GetHashAndReset()), digest, StringComparison.Ordinal))
                throw new InvalidDataException("Invalid syntax package file digest.");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (FileStream file in _files) file.Dispose();
    }
}
