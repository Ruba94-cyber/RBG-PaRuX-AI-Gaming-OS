using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One advice computation's bounded held observation. It never chooses or
/// runs a package, and neither its paths nor its file identities leave Core.</summary>
internal sealed class RuntimeStarterPackageConsensus : IDisposable
{
    private const int MinimumCoreBytes = 64 * 1024;
    private const int MaximumCoreBytes = 64 * 1024 * 1024;
    private const long MaximumScanBytes = 96L * 1024 * 1024;
    // Cooperative between-read bound; an in-flight local OS metadata/read
    // operation cannot be interrupted. This scan runs on Core, not in UI.
    private const long DeadlineMilliseconds = 700;
    private const int MaximumDistinctFamilies = 24;
    private const FileAttributes NonOrdinary = FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath;

    private static int _scopeBusy;

    private readonly Func<FileStream, string, ExactCandidateFileId?> _readId;
    private readonly Func<long> _readTicks;
    private readonly long _started;
    private readonly List<HeldPackage> _packages = [];
    private readonly Dictionary<string, bool> _listings = new(StringComparer.Ordinal);
    private long _remaining = MaximumScanBytes;
    private bool _retired;
    private bool _disposed;

    private RuntimeStarterPackageConsensus(Func<FileStream, string, ExactCandidateFileId?> readId, Func<long> readTicks)
    {
        _readId = readId;
        _readTicks = readTicks;
        _started = readTicks();
    }

    private sealed record HeldFile(string Path, FileStream Stream, ExactCandidateFileId Id) : IDisposable
    {
        public void Dispose() => Stream.Dispose();
    }

    private sealed record HeldPackage(string Directory, HeldFile Server, HeldFile Core) : IDisposable
    {
        public void Dispose() { Core.Dispose(); Server.Dispose(); }
    }

    internal static RuntimeStarterPackageConsensus? Capture(IReadOnlyList<string>? executables,
        Func<FileStream, string, ExactCandidateFileId?>? readId = null, Func<long>? readTicks = null)
    {
        if (executables is not { Count: >= 2 and <= 3 }
            || readId is null && !OperatingSystem.IsWindows()) return null;
        if (Interlocked.CompareExchange(ref _scopeBusy, 1, 0) != 0) return null;

        RuntimeStarterPackageConsensus? result = null;
        bool complete = false;
        try
        {
            result = new RuntimeStarterPackageConsensus(readId ?? ExactCandidateFileCustody.Read,
                readTicks ?? (static () => Environment.TickCount64));
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ids = new HashSet<ExactCandidateFileId>();
            foreach (string executable in executables)
            {
                if (!result.InTime() || CorporateModelImportPolicy.GetApprovedLocalPath(executable) is not { } server
                    || !string.Equals(Path.GetFileName(server), "llama-server.exe", StringComparison.OrdinalIgnoreCase)
                    || Path.GetDirectoryName(server) is not { } directory || !directories.Add(directory)
                    || CorporatePackagePathObservation.InspectDirectoryChain(directory) != DirectoryObservation.Ordinary)
                    return null;
                HeldFile? process = null, core = null;
                try
                {
                    if ((process = result.Open(server)) is null
                        || (core = result.Open(Path.Combine(directory, "llama.dll"))) is null
                        || core.Stream.Length is < MinimumCoreBytes or > MaximumCoreBytes
                        || !HasExecutableHeader(process.Stream) || !HasExecutableHeader(core.Stream)
                        || !ids.Add(process.Id) || !ids.Add(core.Id))
                        return null;
                    result._packages.Add(new(directory, process, core));
                    process = core = null; // Ownership moves to the advice scope.
                }
                finally { core?.Dispose(); process?.Dispose(); }
            }

            complete = result.Current();
            return complete ? result : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.SecurityException or NotSupportedException)
        { return null; }
        finally
        {
            if (result is null) Volatile.Write(ref _scopeBusy, 0);
            else if (!complete) result.Dispose();
        }
    }

    internal bool IsCurrent() => Current();

    internal bool AllList(string architecture)
    {
        if (!LlamaRuntimeArchitectureSupport.IsCanonicalArchitecture(architecture) || !Current()) return false;
        if (_listings.TryGetValue(architecture, out bool observed)) return observed;
        if (_listings.Count >= MaximumDistinctFamilies) return false;

        try
        {
            foreach (HeldPackage package in _packages)
            {
                bool? listed = LlamaRuntimeArchitectureSupport.ContainsHeldStarterFamily(package.Core.Stream,
                    architecture, AdmitRead);
                if (listed is null) return false;
                if (!listed.Value)
                {
                    if (Current()) _listings.Add(architecture, false);
                    return false;
                }
            }

            if (!Current()) return false;
            _listings.Add(architecture, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.SecurityException or NotSupportedException)
        {
            _retired = true;
            return false;
        }
    }

    private bool AdmitRead(int bytes)
    {
        if (!InTime()) return false;
        if (bytes > _remaining) { _retired = true; return false; }
        _remaining -= bytes;
        return true;
    }

    private bool InTime()
    {
        if (_retired) return false;
        long now = _readTicks();
        if (now >= _started && unchecked(now - _started) is >= 0 and <= DeadlineMilliseconds) return true;
        _retired = true;
        return false;
    }

    private bool Current()
    {
        if (!InTime()) return false;
        try
        {
            foreach (HeldPackage package in _packages)
                if (CorporatePackagePathObservation.InspectDirectoryChain(package.Directory) != DirectoryObservation.Ordinary
                    || !Matches(package.Server) || !Matches(package.Core) || !InTime())
                {
                    _retired = true;
                    return false;
                }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.SecurityException or NotSupportedException)
        {
            _retired = true;
            return false;
        }
    }

    private bool Matches(HeldFile expected)
    {
        using HeldFile? current = Open(expected.Path);
        return current is not null && ExactCandidateFileId.Same(expected.Id, current.Id)
            && ExactCandidateFileId.Same(expected.Id, _readId(expected.Stream, expected.Path));
    }

    // A package filename alone is not even executable-format evidence.
    // These two bytes are a necessary observation, never PE or DLL load proof.
    private static bool HasExecutableHeader(FileStream stream)
    {
        Span<byte> header = stackalloc byte[2];
        return RandomAccess.Read(stream.SafeFileHandle, header, 0) == header.Length
            && header[0] == (byte)'M' && header[1] == (byte)'Z';
    }

    private HeldFile? Open(string path)
    {
        if ((File.GetAttributes(path) & NonOrdinary) != 0) return null;
        FileStream? stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        try
        {
            ExactCandidateFileId? id = _readId(stream, path);
            if (!ExactCandidateFileId.Same(id, id)) return null;
            var held = new HeldFile(path, stream, id!.Value);
            stream = null;
            return held;
        }
        finally { stream?.Dispose(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _retired = true;
        try
        {
            foreach (HeldPackage package in _packages) package.Dispose();
            _packages.Clear();
            _listings.Clear();
        }
        finally { Volatile.Write(ref _scopeBusy, 0); }
    }
}
