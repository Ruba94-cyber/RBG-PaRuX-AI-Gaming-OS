using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;
using Journal = PaRuX.Server.Orchestration.Gaming.Downloads.PortableGameInstallIntentJournal;

namespace PaRuX.Server.Tests;

/// <summary>Opt-in abrupt exit of an isolated test host, never an actual game or user process.</summary>
public sealed class PortableGameInstallProcessRestartTests
{
    private const string OptIn = "PARUX_RUN_PORTABLE_INSTALL_PROCESS_TESTS";
    private const string DotNetHostEnv = "PARUX_PORTABLE_INSTALL_TEST_DOTNET";
    private const string ChildRootEnv = "PARUX_PORTABLE_INSTALL_CHILD_ROOT";
    private const string ChildNonceEnv = "PARUX_PORTABLE_INSTALL_CHILD_NONCE";
    private const string TempPrefix = "parux-portable-process-";
    private const string JournalLeaf = ".parux-portable-intents";
    private const string RelativeExe = "bin/Game.exe";
    private const string BeforeAdd = "renamed-before-library-add";
    private const string AfterAdd = "library-added-before-marker";
    private const string PreparedSuffix = ".prepared.json";
    private const string CompletedSuffix = ".completed.json";
    private const string InertBody = "ordinary fixture bytes; not an executable";
    private static readonly TimeSpan ReadinessTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);

    private sealed record Launch(string Nonce, string Root, string Phase, string ZipSha256);
    private sealed record Ready(string Nonce, string Root, string Phase, string ZipSha256,
        string OperationId, int WorkerPid, string WorkerBirth);

    [PortableInstallProcessTheory]
    [InlineData(BeforeAdd)]
    [InlineData(AfterAdd)]
    public async Task Kill_owned_install_host_and_inspect_exact_restart_boundary_without_repair(string phase)
    {
        string root = Directory.CreateTempSubdirectory(TempPrefix).FullName;
        bool safeToClean = true;
        try
        {
            string managed = Directory.CreateDirectory(Managed(root)).FullName;
            string priorDir = Directory.CreateDirectory(Path.Combine(managed, "prior-owned-content")).FullName;
            string priorExe = Path.Combine(priorDir, "Prior.exe");
            File.WriteAllText(priorExe, "previous installed fixture remains");
            string priorHash = HashFile(priorExe);
            var seedLibrary = new ManualGameLibrary(LibraryFile(root));
            ManualGameDto prior = seedLibrary.Add(new AddManualGameRequest("Prior unrelated fixture", priorExe));
            string zip = Archive(root);
            using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry(RelativeExe).Open()))
                writer.Write(InertBody);

            string zipHash = HashFile(zip);
            var launch = new Launch(Guid.NewGuid().ToString("N"), root, phase, zipHash);
            WriteNewJson(Path.Combine(root, "launch.json"), launch);
            using Process launcher = StartExactChild(launch);
            safeToClean = false;
            // Drain both pipes so the launcher cannot block independently of the test's readiness.
            Task<string> stdout = launcher.StandardOutput.ReadToEndAsync();
            Task<string> stderr = launcher.StandardError.ReadToEndAsync();
            using var readiness = new CancellationTokenSource(ReadinessTimeout);
            Process? worker = null;
            try
            {
                Ready ready = await WaitForExactReadyAsync(launcher, stderr, launch, readiness.Token);
                worker = Process.GetProcessById(ready.WorkerPid);
                Assert.Equal(ready.WorkerBirth, BirthIdentity(worker));
                Assert.NotEqual(Environment.ProcessId, worker.Id);
                Assert.False(worker.HasExited);

                Guid id = Guid.ParseExact(ready.OperationId, "N");
                string staged = Path.Combine(managed, ".parux-portable-" + ready.OperationId + ".partial");
                string installed = Path.Combine(managed, "game-" + ready.OperationId);
                string exe = Path.Combine(installed, "bin", "Game.exe");
                string prepared = Path.Combine(managed, JournalLeaf, ready.OperationId + PreparedSuffix);
                string completed = Path.Combine(managed, JournalLeaf, ready.OperationId + CompletedSuffix);
                Assert.False(Directory.Exists(staged));
                Assert.Equal(InertBody, File.ReadAllText(exe));
                Assert.True(File.Exists(prepared));
                Assert.False(File.Exists(completed));
                byte[] preparedBytes = File.ReadAllBytes(prepared);
                using (JsonDocument intent = JsonDocument.Parse(preparedBytes))
                {
                    Assert.Equal(id, intent.RootElement.GetProperty("id").GetGuid());
                    Assert.Equal(zipHash, intent.RootElement.GetProperty("zipSha256").GetString());
                    Assert.Equal(RelativeExe, intent.RootElement.GetProperty("relativeExecutable").GetString());
                }
                string exeHash = HashFile(exe);
                string libraryHash = HashFile(LibraryFile(root));
                Assert.Equal(phase == AfterAdd, seedLibrary.List().Any(game => game.ExecutablePath == exe));

                await KillOwnLauncherAndReapAsync(launcher);
                await worker.WaitForExitAsync().WaitAsync(StopTimeout);
                safeToClean = true;
                Assert.NotEqual(0, launcher.ExitCode);
                await Task.WhenAll(stdout, stderr).WaitAsync(StopTimeout);

                // New independent persistence objects; the prior process cannot run finally or repair.
                var restarted = new ManualGameLibrary(LibraryFile(root));
                var expected = phase == AfterAdd
                    ? Journal.RecoveryState.ReferencedPreserve
                    : Journal.RecoveryState.PublishedUnregisteredOrMetadataRemovedPreserve;
                Assert.Equal(expected, Journal.Inspect(managed, id, restarted, CancellationToken.None));
                Assert.Equal(expected, Journal.Inspect(managed, id, restarted, CancellationToken.None));
                Assert.Contains(restarted.List(), game => game.Id == prior.Id);
                Assert.Equal(libraryHash, HashFile(LibraryFile(root)));
                Assert.Equal(zipHash, HashFile(zip));
                Assert.Equal(priorHash, HashFile(priorExe));
                Assert.Equal(exeHash, HashFile(exe));
                Assert.Equal(preparedBytes, File.ReadAllBytes(prepared));
                Assert.False(File.Exists(completed));
            }
            finally
            {
                await KillOwnLauncherAndReapAsync(launcher);
                if (worker is not null)
                {
                    using (worker) await worker.WaitForExitAsync().WaitAsync(StopTimeout);
                    safeToClean = true;
                }
            }
        }
        finally
        {
            // Leave the sandbox alone if exact child cleanup could not be confirmed.
            if (safeToClean) Directory.Delete(root, recursive: true);
        }
    }

    [PortableInstallChildFact]
    public async Task Install_child_for_exact_vstest_filter()
    {
        string root = Environment.GetEnvironmentVariable(ChildRootEnv)!;
        string nonce = Environment.GetEnvironmentVariable(ChildNonceEnv)!;
        Assert.True(Guid.TryParseExact(nonce, "N", out _));
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Path.GetDirectoryName(root));
        Assert.StartsWith(TempPrefix, Path.GetFileName(root), StringComparison.Ordinal);
        Assert.True(ManualGameLibrary.IsSafeDirectory(root));
        Launch launch = ReadSmallJson<Launch>(Path.Combine(root, "launch.json"));
        Assert.Equal(root, launch.Root);
        Assert.Equal(nonce, launch.Nonce);
        Assert.True(launch.Phase is BeforeAdd or AfterAdd);
        Assert.Equal(launch.ZipSha256, HashFile(Archive(root)));
        Assert.False(File.Exists(Path.Combine(root, "ready.json")));

        var library = new ManualGameLibrary(LibraryFile(root));
        var installer = new PortableGameInstallService(library, () =>
        {
            string directory = Path.Combine(Managed(root), JournalLeaf);
            if (!Directory.Exists(directory)) return false;
            var intents = Directory.GetFiles(directory, "*" + PreparedSuffix);
            if (intents.Length == 0) return false;
            string operation = Path.GetFileName(Assert.Single(intents))[..^PreparedSuffix.Length];
            Assert.True(Guid.TryParseExact(operation, "N", out _));
            string exe = Path.Combine(Managed(root), "game-" + operation, "bin", "Game.exe");
            if (!File.Exists(exe)) return false;
            bool committed = library.List().Any(game => game.ExecutablePath == exe);
            if (committed != (launch.Phase == AfterAdd)) return false;
            Assert.False(File.Exists(Path.Combine(directory, operation + CompletedSuffix)));
            using Process self = Process.GetCurrentProcess();
            var value = new Ready(launch.Nonce, root, launch.Phase, launch.ZipSha256, operation,
                self.Id, BirthIdentity(self));
            string pending = Path.Combine(root, "ready.pending");
            WriteNewJson(pending, value);
            File.Move(pending, Path.Combine(root, "ready.json"), overwrite: false);

            // Do not unwind the real transaction. The parent must terminate the spawned test host.
            using var watchdog = new ManualResetEventSlim();
            watchdog.Wait(TimeSpan.FromMinutes(2));
            throw new TimeoutException("The parent did not stop its owned test host.");
        }, () => CancellationToken.None, Managed(root));
        await installer.InstallAsync(Archive(root), launch.ZipSha256, RelativeExe, "Inert install fixture", CancellationToken.None);
        Assert.Fail("The fixture did not reach the requested abrupt-exit boundary.");
    }

    private static Process StartExactChild(Launch launch)
    {
        string? dotnet = Environment.GetEnvironmentVariable(DotNetHostEnv);
        if (string.IsNullOrWhiteSpace(dotnet) || !Path.IsPathFullyQualified(dotnet) || !File.Exists(dotnet))
            throw new InvalidOperationException($"Set {DotNetHostEnv} to the absolute path of the trusted .NET SDK host.");
        string assembly = typeof(PortableGameInstallProcessRestartTests).Assembly.Location;
        var start = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, WorkingDirectory = launch.Root
        };
        string[] inherited = ["SystemRoot", "WINDIR", "PATH", "TEMP", "TMP", "TMPDIR",
            "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_MULTILEVEL_LOOKUP"];
        start.Environment.Clear();
        foreach (string key in inherited)
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        start.Environment["PARUX_DATA_ROOT"] = Path.Combine(launch.Root, "data");
        start.Environment["PARUX_LOCALAI_STATE_DIR"] = Path.Combine(launch.Root, "local-ai");
        start.Environment["DOTNET_CLI_HOME"] = Path.Combine(launch.Root, "dotnet-home");
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        start.Environment[ChildRootEnv] = launch.Root;
        start.Environment[ChildNonceEnv] = launch.Nonce;

        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(assembly);
        start.ArgumentList.Add("/TestCaseFilter:FullyQualifiedName=" +
            typeof(PortableGameInstallProcessRestartTests).FullName + "." + nameof(Install_child_for_exact_vstest_filter));
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the exact child fixture.");
    }

    private static async Task<Ready> WaitForExactReadyAsync(Process launcher, Task<string> stderr, Launch launch, CancellationToken ct)
    {
        string path = Path.Combine(launch.Root, "ready.json");
        while (!File.Exists(path))
        {
            if (launcher.HasExited)
            {
                string error = await stderr.WaitAsync(TimeSpan.FromSeconds(2), ct);
                throw new InvalidOperationException("Isolated fixture exited before reaching readiness: " + error);
            }
            await Task.Delay(25, ct);
        }
        Assert.False(launcher.HasExited);
        Ready ready = ReadSmallJson<Ready>(path);
        Assert.Equal(launch.Nonce, ready.Nonce);
        Assert.Equal(launch.Root, ready.Root);
        Assert.Equal(launch.Phase, ready.Phase);
        Assert.Equal(launch.ZipSha256, ready.ZipSha256);
        Assert.True(Guid.TryParseExact(ready.OperationId, "N", out _));
        Assert.True(ready.WorkerPid > 0);
        return ready;
    }

    private static string BirthIdentity(Process process)
    {
        if (!OperatingSystem.IsLinux())
            return process.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // .NET reconstructs Linux StartTime from separately sampled boot/wall
        // clocks in each process. Compare the exact kernel generation instead.
        string stat = File.ReadAllText($"/proc/{process.Id}/stat");
        int commEnd = stat.LastIndexOf(')');
        if (commEnd < 0) throw new InvalidDataException("Missing test process identity.");
        string[] afterName = stat[(commEnd + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (afterName.Length < 20 || !ulong.TryParse(afterName[19], out _))
            throw new InvalidDataException("Missing test process birth tick.");
        return afterName[19]; // field 22 (the first token after name is field 3)
    }

    private static async Task KillOwnLauncherAndReapAsync(Process launcher)
    {
        if (!launcher.HasExited)
        {
            try { launcher.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (launcher.HasExited) { }
        }
        await launcher.WaitForExitAsync().WaitAsync(StopTimeout);
    }

    private static string Managed(string root) => Path.Combine(root, "managed");
    private static string Archive(string root) => Path.Combine(root, "ordinary.zip");
    private static string LibraryFile(string root) => Path.Combine(root, "library.json");
    private static string HashFile(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private static void WriteNewJson<T>(string path, T value)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, value);
        stream.Flush(flushToDisk: true);
    }

    private static T ReadSmallJson<T>(string path) where T : class
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.InRange(stream.Length, 1, 4096);
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("Fixture evidence missing.");
    }

    private sealed class PortableInstallProcessTheoryAttribute : TheoryAttribute
    {
        public PortableInstallProcessTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable(OptIn) != "1")
                Skip = $"Isolated process-kill acceptance is opt-in: set {OptIn}=1 and {DotNetHostEnv}.";
        }
    }

    private sealed class PortableInstallChildFactAttribute : FactAttribute
    {
        public PortableInstallChildFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ChildRootEnv)) ||
                !Guid.TryParseExact(Environment.GetEnvironmentVariable(ChildNonceEnv), "N", out _))
                Skip = "Child fixture can only run with an isolated root and nonce supplied by its owning parent.";
        }
    }
}
