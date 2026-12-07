using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// The local web search engine PaRuX can install for goal automations and research (PARUX_MANAGED): SearXNG (AGPL-3.0),
/// downloaded unmodified from its official repository at one pinned commit, run as a separate process in its own managed
/// Python environment and reached only over 127.0.0.1. Nothing is downloaded until the owner asks to install it, it runs
/// only after a search made while PaRuX's Internet switch is ON, and Gaming or the switch going OFF stop it.
/// A SearXNG address the owner typed in Settings is USER_MANAGED and always wins; PaRuX never touches that one.
/// </summary>
public sealed class ManagedSearxngService : IDisposable
{
    internal const string Commit = "41017942909eb759cf3f0ed820d7b8001582ef0a";
    internal const string ArchiveSha256 = "3d57d0f96b5e04f4b153bf2dee57abd295e1e62cfe6ad78117cca0760aa5a5e9";
    internal const string LockSetId = "searxng";
    private const int MaxArchiveBytes = 64 * 1024 * 1024;
    private static readonly Uri Archive = new("https://github.com/searxng/searxng/archive/" + Commit + ".zip");

    // SearXNG imports the POSIX-only pwd module at start-up (searx/valkeydb.py) but only calls it on a Valkey error.
    private const string PwdShim = "\"\"\"Stand-in for the POSIX-only pwd module that SearXNG imports at start-up.\"\"\"\n\n\n"
        + "def getpwuid(uid):\n    raise KeyError(uid)\n";

    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateGate = new();
    private Process? _process;
    private GamingChildLease? _lease;
    private Uri? _endpoint;
    private bool _installing;
    private string _step = string.Empty;
    private string _error = string.Empty;

    public ManagedSearxngService() : this(Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", "searxng")) { }

    internal ManagedSearxngService(string root) => _root = root;

    private string SourceRoot => Path.Combine(_root, "src");
    private string VenvRoot => Path.Combine(_root, "venv");
    private string ShimRoot => Path.Combine(_root, "shim");
    private string SettingsPath => Path.Combine(_root, "settings.yml");
    private string Marker => Path.Combine(_root, "installed-commit.txt");

    /// <summary>True only after an install that reached its final check, for the commit this build pins.</summary>
    public bool IsInstalled
    {
        get
        {
            try
            {
                return File.Exists(Marker) && File.ReadAllText(Marker).Trim() == Commit
                    && File.Exists(ManagedPythonRuntime.VenvPython(VenvRoot))
                    && File.Exists(Path.Combine(SourceRoot, "searx", "webapp.py"))
                    && File.Exists(SettingsPath);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    public ManagedSearxngStatus GetStatus()
    {
        lock (_stateGate)
        {
            bool running = _process is { } p && !SafeHasExited(p);
            bool allowed = StoreEditionPolicy.AllowsExecutableDownloads && !CorporateMode.IsActive;
            return new ManagedSearxngStatus
            {
                State = _installing ? "installing" : IsInstalled ? (running ? "running" : "installed")
                    : _error.Length > 0 ? "failed" : "not_installed",
                Step = _step,
                Error = _error,
                CanInstall = allowed && !_installing && !IsInstalled,
                CanRemove = !_installing && Directory.Exists(_root),
                Version = IsInstalled ? Commit[..8] : string.Empty
            };
        }
    }

    /// <summary>Starts the install in the background; progress is read through <see cref="GetStatus"/>.</summary>
    public ManagedSearxngStatus BeginInstall()
    {
        if (CorporateMode.IsActive) throw new InvalidOperationException("This feature is disabled in PaRuX Corporate Lite.");
        StoreEditionPolicy.RequireExecutableDownloads();
        lock (_stateGate)
        {
            if (_installing || IsInstalled) return GetStatus();
            _installing = true;
            _error = string.Empty;
            _step = "download";
        }
        _ = Task.Run(() => InstallAsync(CancellationToken.None));
        return GetStatus();
    }

    private async Task InstallAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_root);
            File.Delete(Marker);
            string archive = Path.Combine(_root, "source.zip.download");
            try
            {
                await DownloadVerifiedAsync(archive, ct).ConfigureAwait(false);
                SetStep("extract");
                if (Directory.Exists(SourceRoot)) Directory.Delete(SourceRoot, recursive: true);
                ExtractSource(archive, SourceRoot);
            }
            finally { try { File.Delete(archive); } catch (IOException) { } }

            SetStep("python");
            await ManagedPythonRuntime.EnsureVenvAsync(VenvRoot, ManagedPythonRuntime.DefaultPythonVersion, ct).ConfigureAwait(false);
            SetStep("packages");
            await ManagedPythonRuntime.PipInstallAsync(VenvRoot, ManagedRequirementLocks.ArgumentsFor(LockSetId), ct).ConfigureAwait(false);

            SetStep("verify");
            Directory.CreateDirectory(ShimRoot);
            File.WriteAllText(Path.Combine(ShimRoot, "pwd.py"), PwdShim);
            File.WriteAllText(Marker + ".pending", Commit);
            // "Installed" is written only after this PC has really started it once.
            await StartCoreAsync(ct).ConfigureAwait(false);
            StopCore();
            File.Move(Marker + ".pending", Marker, overwrite: true);
            lock (_stateGate) _step = string.Empty;
            AuditLogService.TryRecord("search.engine", "installed");
        }
        catch (Exception ex)
        {
            StopCore();
            lock (_stateGate) { _error = ex.Message.Length > 600 ? ex.Message[..600] : ex.Message; _step = string.Empty; }
            AuditLogService.TryRecord("search.engine", "install_failed");
        }
        finally
        {
            lock (_stateGate) _installing = false;
            _gate.Release();
        }
    }

    private static async Task DownloadVerifiedAsync(string destination, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PaRuX");
        await using (Stream source = await http.GetStreamAsync(Archive, ct).ConfigureAwait(false))
        await using (var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if ((total += read) > MaxArchiveBytes) throw new InvalidDataException("The search engine archive is larger than expected.");
                await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        await using FileStream check = File.OpenRead(destination);
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(check, ct).ConfigureAwait(false)).ToLowerInvariant();
        if (actual != ArchiveSha256) throw new InvalidDataException("The downloaded search engine failed SHA-256 verification.");
    }

    /// <summary>
    /// Extracts only the Python package and its licence. The rest of the repository is server deployment material and
    /// includes names Windows cannot create (a ':' in a template file name). Entries leaving the folder are refused.
    /// </summary>
    internal static void ExtractSource(string archivePath, string destination)
    {
        using ZipArchive zip = ZipFile.OpenRead(archivePath);
        string root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            int slash = entry.FullName.IndexOf('/');
            string relative = slash < 0 ? string.Empty : entry.FullName[(slash + 1)..];
            if (!(relative.StartsWith("searx/", StringComparison.Ordinal) || relative == "LICENSE")
                || relative.EndsWith('/') || relative.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|', '\\' }) >= 0)
                continue;
            string target = Path.GetFullPath(Path.Combine(destination, relative));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The search engine archive contains an unsafe path.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    /// <summary>Loopback only, JSON on, no telemetry; short outgoing timeouts so one slow engine cannot stall a search.</summary>
    internal static string BuildSettings(int port, string secret) =>
        "use_default_settings: true\n"
        + "general:\n  debug: false\n  enable_metrics: false\n"
        + "server:\n  bind_address: \"127.0.0.1\"\n  port: " + port.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + "\n  secret_key: \"" + secret + "\"\n  limiter: false\n  public_instance: false\n  image_proxy: false\n"
        + "search:\n  formats:\n    - html\n    - json\n"
        + "outgoing:\n  request_timeout: 3.0\n  max_request_timeout: 3.5\n";

    /// <summary>The address of the running engine, starting it if needed. Throws when it is not installed.</summary>
    public async Task<Uri> EnsureRunningAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsInstalled) throw new InvalidOperationException("The local search engine is not installed.");
            lock (_stateGate)
                if (_process is { } running && !SafeHasExited(running) && _endpoint != null) return _endpoint;
            StopCore();
            return await StartCoreAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<Uri> StartCoreAsync(CancellationToken ct)
    {
        int port;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try { port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        finally { probe.Stop(); }
        File.WriteAllText(SettingsPath, BuildSettings(port, Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));

        var info = new ProcessStartInfo(ManagedPythonRuntime.VenvPython(VenvRoot))
        {
            WorkingDirectory = SourceRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("-m");
        info.ArgumentList.Add("searx.webapp");
        info.Environment["PYTHONPATH"] = SourceRoot + ";" + ShimRoot;
        info.Environment["SEARXNG_SETTINGS_PATH"] = SettingsPath;
        info.Environment["PYTHONUTF8"] = "1";

        var process = new Process { StartInfo = info };
        // Not linked to the caller's token: one cancelled search must not kill the engine for the next one.
        GamingChildLease lease = GamingChildGate.StartOwned(process, CancellationToken.None);
        ChildProcessJob.Assign(process);
        // The pipes must be drained or the child blocks; search terms are not written anywhere.
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        var endpoint = new Uri("http://127.0.0.1:" + port + "/");
        lock (_stateGate) { _process = process; _lease = lease; _endpoint = endpoint; }

        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(2) };
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(30))
            {
                ct.ThrowIfCancellationRequested();
                lease.ThrowIfGamingInterrupted();
                if (SafeHasExited(process)) break;
                try
                {
                    using HttpResponseMessage answer = await http.GetAsync(new Uri(endpoint, "healthz"), ct).ConfigureAwait(false);
                    if (answer.IsSuccessStatusCode) return endpoint;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            throw new InvalidOperationException("The local search engine did not start.");
        }
        catch
        {
            StopCore();
            throw;
        }
    }

    /// <summary>Stops the engine if it is running. Safe to call at any time.</summary>
    public void Stop() => StopCore();

    private void StopCore()
    {
        Process? process;
        GamingChildLease? lease;
        lock (_stateGate)
        {
            process = _process;
            lease = _lease;
            _process = null;
            _lease = null;
            _endpoint = null;
        }
        if (process == null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        lease?.Dispose();
        process.Dispose();
    }

    /// <summary>Removes everything PaRuX installed for the engine (never the shared Python toolchain).</summary>
    public async Task<ManagedSearxngStatus> RemoveAsync(CancellationToken ct)
    {
        if (GetStatus().State == "installing") throw new InvalidOperationException("The search engine is still installing.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            StopCore();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
            lock (_stateGate) _error = string.Empty;
        }
        finally { _gate.Release(); }
        AuditLogService.TryRecord("search.engine", "removed");
        return GetStatus();
    }

    private void SetStep(string step) { lock (_stateGate) _step = step; }

    private static bool SafeHasExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    public void Dispose() => StopCore();
}
