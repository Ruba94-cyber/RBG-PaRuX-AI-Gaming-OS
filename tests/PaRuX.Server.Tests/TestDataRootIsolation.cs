using System.Runtime.CompilerServices;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

// SQLite connection pooling is per-process, not per-test, and the suite drives the real stores
// through their production paths. Two consequences collide with parallel collections, and both
// were observed as real gate failures on the physical PC within four consecutive runs:
//
//   * SqliteConnection.ClearAllPools() - called by roughly seven production stores (AdapterStore,
//     AutoLabStore, BackupService, ...) and thirteen test classes to release native file handles -
//     disposes the pooled handles of EVERY database in the process. Fired while another collection
//     was mid-query, it produced
//     "PluginBundleServiceTests ... ObjectDisposedException: 'SQLitePCL.sqlite3'" inside
//     sqlite3_prepare_v2, on a class that passes 5/5 in isolation.
//   * The mirror image: a pooled handle still open when a backup/restore needs exclusive file
//     access produced "BackupServiceTests ... IOException: the process cannot access the file
//     'artifacts.db' because it is being used by another process".
//
// Neither is a product defect being papered over - they are races created by running these suites
// concurrently - but a release gate that fails half its runs cannot be the release authority it is
// supposed to be. Serializing collections removes both races at their shared root. Measured cost on
// this machine: 6m18s serial against 4m43s-6m05s parallel, i.e. at most about a minute and a half,
// which is cheap for a deterministic gate. The narrower alternative - converting each
// ClearAllPools() to ClearPool(connection) so one store stops clearing every other store's pool -
// is worth doing on its own merits (it is also a real production concern: backing up one store
// currently perturbs unrelated ones) but it touches ~20 files and would not, by itself, remove the
// exclusive-file-access race.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace PaRuX.Server.Tests;

/// <summary>
/// Points the whole test run at a throwaway data root before any test runs.
///
/// Several suites deliberately exercise the real stores through their production paths -
/// <c>ServerState.StateDirectory</c>, the persona and MCP-client files, the backup service. Those
/// paths resolve through <see cref="PaRuXDataRoot"/>, so without this the suite creates and mutates
/// files inside the developer's own installation: running the tests once was enough to populate
/// %LOCALAPPDATA%\PaRuX with stub databases, which is both pollution and, before the resolver
/// learned to fold the two roots together, a way to strand a real installation still sitting under
/// the pre-rename name.
///
/// A module initializer rather than a fixture, because it has to win the race against the first
/// static that reads a path - <see cref="PaRuXDataRoot.Path"/> caches its answer for the process.
/// </summary>
internal static class TestDataRootIsolation
{
    // Keeps every suite on an isolated LocalAI installation for the lifetime of this serialized
    // testhost. A missing test binary/model makes accidental runtime-start paths fail closed before
    // they can launch a developer's installed llama-server or edit its active-model state.
    private static IDisposable? _localAiRootScope;

    [ModuleInitializer]
    internal static void Redirect()
    {
        // A prefix and an age do not establish ownership of a directory in shared TEMP.
        // Each run (including a crash-harness child) gets a newly allocated, private root.
        string directory = Directory.CreateTempSubdirectory("parux-suite-").FullName;
        string ownership = Guid.NewGuid().ToString("N");
        using (var marker = new FileStream(Path.Combine(directory, OwnershipMarker), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            marker.Write(System.Text.Encoding.ASCII.GetBytes(ownership));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupOwnedDirectory(directory, ownership);

        PaRuXDataRoot.UseForTests(directory);
        Environment.SetEnvironmentVariable("PARUX_LOCALAI_STATE_DIR", Path.Combine(directory, "localai-state"));
        // Collection-level parallelism is disabled above because production stores share SQLite
        // pools. With the suite serialized, one process-lifetime root avoids both races and the
        // much more serious side effect of a validation endpoint loading a developer's real model.
        // Individual tests may still create nested root scopes; RootScope restores this baseline.
        _localAiRootScope = LocalAiPaths.UseRootForTests(Path.Combine(directory, "localai-root"));

    }

    private const string OwnershipMarker = ".parux-test-root";

    /// <summary>Best effort on normal exit; never enumerate shared TEMP or retry another run's files.</summary>
    internal static void CleanupOwnedDirectory(string directory, string ownership)
    {
        if (!Guid.TryParseExact(ownership, "N", out _)) return;
        try
        {
            if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                != FileAttributes.Directory) return;
            string marker = Path.Combine(directory, OwnershipMarker);
            if ((File.GetAttributes(marker) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                return;
            using (var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length != 32) return;
                Span<byte> receipt = stackalloc byte[32];
                stream.ReadExactly(receipt);
                if (stream.ReadByte() != -1 || !receipt.SequenceEqual(System.Text.Encoding.ASCII.GetBytes(ownership))) return;
            }

            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Held files or an already-disappeared root are left alone.
        }
    }
}
