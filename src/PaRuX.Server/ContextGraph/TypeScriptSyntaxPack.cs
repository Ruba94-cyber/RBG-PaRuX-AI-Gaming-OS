using System.Security.Cryptography;

namespace PaRuX.Server.ContextGraph;

/// <summary>Retains read leases on the exact runtime, parser and compiler bytes.
/// Only the app-owned package location is admitted in production; this is not
/// an OS sandbox or protection against a compromised installation directory.</summary>
internal sealed class TypeScriptSyntaxPack : IDisposable
{
    internal const string RelativeDirectory = "typescript-syntax";
    private const int NodeLength = 91081032, WorkerLength = 10579, CompilerLength = 9144216;
    private const string NodeHash = "48d1892809ac34d21aed7b21b3fbf6d6a4273b34a6637215e02f2d8fcefcb38e";
    private const string WorkerHash = "e53f339fce6ca5c77f0dc0964465a6299213f50d760c4cd5260417d960d74062";
    private const string CompilerHash = "569177652966bd528c319171c7dd22860dbf72bde116cbc4f644f1d02bb12e39";

    // Bind reviewed syntax receipts to the pinned runtime, worker and compiler as one package.
    internal const string ReceiptIdentity = TypeScriptSyntaxProtocol.ProviderIdentity + ":" + NodeHash + ":" + WorkerHash + ":" + CompilerHash;

    private readonly FileStream _node;
    private readonly FileStream _worker;
    private readonly FileStream _compiler;
    internal string Root { get; }
    internal string NodePath => _node.Name;
    internal string WorkerPath => _worker.Name;

    private TypeScriptSyntaxPack(string root, FileStream node, FileStream worker, FileStream compiler)
        => (Root, _node, _worker, _compiler) = (root, node, worker, compiler);

    private static string AppPackPath => Path.Combine(AppContext.BaseDirectory, RelativeDirectory);
    private static bool SupportsAppPack => OperatingSystem.IsWindows() &&
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
        System.Runtime.InteropServices.Architecture.X64;
    internal static bool AppPackMayBePresent => SupportsAppPack && Directory.Exists(AppPackPath);

    internal static TypeScriptSyntaxPack? TryOpenAppPack(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return SupportsAppPack ? TryOpenDirectory(AppPackPath, cancellationToken) : null;
    }

    /// <summary>Verifies publisher bytes without executing anything. Only callable by trusted code;
    /// arbitrary repository paths cannot be supplied by an endpoint or configuration.</summary>
    internal static TypeScriptSyntaxPack? TryOpenDirectory(string root, CancellationToken cancellationToken)
    {
        FileStream? node = null, worker = null, compiler = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = NormalizeOrdinaryLocalRoot(root);
            RequireExactEntries(path, "node.exe", "worker.mjs", "LICENSE", "node_modules");
            string deps = Path.Combine(path, "node_modules");
            RequireExactEntries(deps, "typescript");
            string ts = Path.Combine(deps, "typescript");
            RequireExactEntries(ts, "lib", "LICENSE.txt", "ThirdPartyNoticeText.txt");
            string lib = Path.Combine(ts, "lib");
            RequireExactEntries(lib, "typescript.js");
            RequireOrdinaryFile(Path.Combine(path, "LICENSE"));
            RequireOrdinaryFile(Path.Combine(ts, "LICENSE.txt"));
            RequireOrdinaryFile(Path.Combine(ts, "ThirdPartyNoticeText.txt"));
            worker = OpenPinned(Path.Combine(path, "worker.mjs"), WorkerLength, WorkerHash, cancellationToken);
            compiler = OpenPinned(Path.Combine(lib, "typescript.js"), CompilerLength, CompilerHash, cancellationToken);
            node = OpenPinned(Path.Combine(path, "node.exe"), NodeLength, NodeHash, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var pack = new TypeScriptSyntaxPack(path, node, worker, compiler);
            node = worker = compiler = null;
            return pack;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or System.Security.SecurityException or NotSupportedException or ArgumentException)
        {
            return null;
        }
        finally
        {
            node?.Dispose();
            worker?.Dispose();
            compiler?.Dispose();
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
        _compiler.Dispose();
        _worker.Dispose();
        _node.Dispose();
    }
}
