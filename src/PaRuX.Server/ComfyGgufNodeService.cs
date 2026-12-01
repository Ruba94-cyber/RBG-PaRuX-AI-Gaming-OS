using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PaRuX.Server;

/// <summary>
/// The pinned ComfyUI-GGUF custom node (city96/ComfyUI-GGUF) that the PaRuX-managed ComfyUI runtime
/// needs for UnetLoaderGGUF / CLIPLoaderGGUF workflows.
///
/// Installation is explicit and consented: it requires consent, Internet enabled, no offline mode,
/// no Gaming Mode, a complete reviewed pin (commit + archive sha256 + exact Python requirements),
/// a PaRuX-managed runtime, and no user-owned folder at the destination. The archive is downloaded
/// with a size cap, verified against the pinned SHA-256 before anything is extracted, extracted
/// with zip-slip protection into a staging folder, and only then moved into custom_nodes. Any
/// failure removes the staging folder; a user-owned folder is never modified or removed.
///
/// A node is VERIFIED only after ComfyUI itself lists every required node class (VerifyAsync).
/// Other code must gate GGUF workflows on <see cref="IsVerified"/>.
/// </summary>
public sealed class ComfyGgufNodeService
{
    public const string Repo = "city96/ComfyUI-GGUF";
    public const string NodeFolderName = "ComfyUI-GGUF";
    public const string MarkerName = ".parux-managed-node.json";
    public const string Ownership = "PARUX_MANAGED";
    public const long MaxArchiveBytes = 20L * 1024 * 1024;
    public const long MaxExtractedBytes = 64L * 1024 * 1024;
    public const int MaxArchiveEntries = 2000;
    public const string EmbeddedManifestName = "PaRuX.Server.Assets.config.comfyui-gguf-pin.json";

    public const string StateNotInstalled = "not_installed";
    public const string StateInstalledUnverified = "installed_unverified";
    public const string StateVerified = "verified";
    public const string StateUserManaged = "user_managed";
    public const string StatePinMissing = "pin_missing";
    public const string StateRuntimeNotManaged = "runtime_not_managed";

    private const string RuntimeMarkerName = ".parux-runtime.json";
    private const string StagingFolderName = "parux-gguf-staging";
    private const string Placeholder = "PIN_REQUIRED";
    private static readonly TimeSpan PipTimeout = TimeSpan.FromMinutes(10);
    private static readonly Regex CommitPattern = new("^[0-9a-f]{40}$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex RequirementPattern = new(
        @"^[A-Za-z0-9][A-Za-z0-9._-]*==[0-9A-Za-z][0-9A-Za-z.+!_-]*$", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions PinJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions MarkerJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private readonly string _comfyRoot;
    private readonly string _comfyPython;
    private readonly string _comfyMain;
    private readonly string? _manifestPath;
    private readonly HttpClient _http;
    private readonly Func<bool> _internetEnabled;
    private readonly Func<bool> _offlineActive;
    private readonly Func<bool> _gamingActive;
    private readonly Func<string[], CancellationToken, Task<(int ExitCode, string Output)>> _runPython;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ComfyGgufNodeService(ComfyGgufNodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _comfyRoot = Path.GetFullPath(options.ComfyRoot);
        _comfyPython = Path.Combine(_comfyRoot, "python_embeded", "python.exe");
        _comfyMain = Path.Combine(_comfyRoot, "ComfyUI", "main.py");
        _manifestPath = options.ManifestPath == null ? null : Path.GetFullPath(options.ManifestPath);
        _http = options.Http;
        _internetEnabled = options.InternetEnabled;
        _offlineActive = options.OfflineActive;
        _gamingActive = options.GamingActive;
        string python = _comfyPython;
        _runPython = options.RunPython ?? ((args, ct) => RunEmbeddedPythonAsync(python, args, ct));
    }

    /// <summary>True only when the installed node matches the current pin and ComfyUI verified it.</summary>
    public bool IsVerified => Status().State == StateVerified;

    /// <summary>Process-wide gate read by the static media checks (workflow resolution, discovery, the GGUF loader rewrite).
    /// False until Program.cs wires it to a registered service, so GGUF media stays blocked unless the PaRuX-managed node
    /// is installed at the pinned commit AND verified against the running ComfyUI.</summary>
    public static Func<bool> VerifiedForGates { get; set; } = static () => false;

    private string NodeDirectory => Path.Combine(_comfyRoot, "ComfyUI", "custom_nodes", NodeFolderName);

    public ComfyGgufNodeStatus Status()
    {
        (ComfyGgufPinManifest? pin, string pinReason) = LoadPin();
        string? pinCommit = pin?.Commit;
        string nodeDir = NodeDirectory;

        if (Directory.Exists(nodeDir))
        {
            NodeMarker? marker = ReadNodeMarker(nodeDir);
            if (marker == null)
                return new ComfyGgufNodeStatus(StateUserManaged,
                    "A ComfyUI-GGUF folder exists that PaRuX did not install. PaRuX will not modify or remove it.",
                    null, pinCommit);
            if (!RuntimeManaged())
                return new ComfyGgufNodeStatus(StateRuntimeNotManaged,
                    "The ComfyUI runtime is not PaRuX-managed, so the PaRuX-managed node cannot be used.",
                    marker.Commit, pinCommit);

            bool matchesPin = pin != null && marker.Commit == pin.Commit && marker.Sha256 == pin.Sha256;
            if (matchesPin && marker.VerifiedUtc != null)
                return new ComfyGgufNodeStatus(StateVerified,
                    "PaRuX-managed ComfyUI-GGUF at the pinned commit; ComfyUI lists every required node.",
                    marker.Commit, pinCommit);
            return new ComfyGgufNodeStatus(StateInstalledUnverified,
                matchesPin
                    ? "PaRuX-managed ComfyUI-GGUF at the pinned commit is installed but not yet verified against ComfyUI."
                    : "PaRuX-managed ComfyUI-GGUF is installed but does not match the current pin. Reinstall to update it.",
                marker.Commit, pinCommit);
        }

        if (!RuntimeManaged())
            return new ComfyGgufNodeStatus(StateRuntimeNotManaged,
                "The ComfyUI runtime is not PaRuX-managed. Install or activate a PaRuX-managed ComfyUI first.",
                null, pinCommit);
        if (pin == null)
            return new ComfyGgufNodeStatus(StatePinMissing, pinReason, null, null);
        return new ComfyGgufNodeStatus(StateNotInstalled,
            "ComfyUI-GGUF is not installed. Installing it requires your explicit consent.", null, pinCommit);
    }

    public async Task<ComfyGgufOperationResult> InstallAsync(bool consent, CancellationToken ct)
    {
        if (!consent)
            return Fail("consent_required", "Installing ComfyUI-GGUF needs your explicit consent.");
        (string Outcome, string Message)? refusal = PolicyRefusal();
        if (refusal != null) return Fail(refusal.Value.Outcome, refusal.Value.Message);

        (ComfyGgufPinManifest? pin, string pinReason) = LoadPin();
        if (pin == null) return Fail("pin_missing", pinReason);
        if (!RuntimeManaged())
            return Fail("runtime_not_managed", "The ComfyUI runtime is not PaRuX-managed; ComfyUI-GGUF will not be installed into it.");

        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Fail("cancelled", "Installation was cancelled before it started.");
        }

        try
        {
            return await InstallLockedAsync(pin, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ComfyGgufOperationResult> VerifyAsync(
        Func<string, CancellationToken, Task<bool>> nodeAvailable, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(nodeAvailable);
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Fail("cancelled", "Verification was cancelled.");
        }

        try
        {
            (ComfyGgufPinManifest? pin, string pinReason) = LoadPin();
            if (pin == null) return Fail("pin_missing", pinReason);

            string nodeDir = NodeDirectory;
            if (!Directory.Exists(nodeDir)) return Fail("not_installed", "ComfyUI-GGUF is not installed.");
            NodeMarker? marker = ReadNodeMarker(nodeDir);
            if (marker == null) return Fail("user_managed", "The ComfyUI-GGUF folder is not PaRuX-managed; PaRuX will not verify or change it.");
            if (marker.Commit != pin.Commit || marker.Sha256 != pin.Sha256)
                return Fail("pin_changed", "The installed ComfyUI-GGUF does not match the current pin. Reinstall it first.");
            if (!RuntimeManaged())
                return Fail("runtime_not_managed", "The ComfyUI runtime is not PaRuX-managed.");

            var missing = new List<string>();
            foreach (string node in pin.RequiredNodes)
            {
                ct.ThrowIfCancellationRequested();
                bool available;
                try
                {
                    available = await nodeAvailable(node, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
                {
                    available = false;
                }
                if (!available) missing.Add(node);
            }

            if (missing.Count > 0)
            {
                if (marker.VerifiedUtc != null) WriteNodeMarker(nodeDir, marker with { VerifiedUtc = null });
                return Fail("node_unavailable", "ComfyUI does not list required node(s): " + string.Join(", ", missing));
            }

            WriteNodeMarker(nodeDir, marker with { VerifiedUtc = DateTimeOffset.UtcNow.ToString("O") });
            return Ok("verified", "ComfyUI lists every required ComfyUI-GGUF node.");
        }
        catch (OperationCanceledException)
        {
            return Fail("cancelled", "Verification was cancelled.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("io_failed", "Could not update the ComfyUI-GGUF verification record: " + ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ComfyGgufOperationResult> UninstallAsync(CancellationToken ct)
    {
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Fail("cancelled", "Uninstall was cancelled before it started.");
        }

        try
        {
            string nodeDir = NodeDirectory;
            if (!Directory.Exists(nodeDir)) return Ok("not_installed", "ComfyUI-GGUF is not installed.");
            if (ReadNodeMarker(nodeDir) == null)
                return Fail("user_managed", "The ComfyUI-GGUF folder was not installed by PaRuX; PaRuX will not remove it.");

            // Move out of custom_nodes first so ComfyUI stops loading it, then delete the moved copy.
            string tomb = Path.Combine(_comfyRoot, StagingFolderName, "uninstall-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.GetDirectoryName(tomb)!);
            Directory.Move(nodeDir, tomb);
            TryDeleteDirectory(tomb);
            TryDeleteEmptyDirectory(Path.GetDirectoryName(tomb)!);
            return Ok("uninstalled", "PaRuX-managed ComfyUI-GGUF was removed. Python packages installed for it were left in place.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("io_failed", "Could not remove the PaRuX-managed ComfyUI-GGUF: " + ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- install pipeline

    private async Task<ComfyGgufOperationResult> InstallLockedAsync(ComfyGgufPinManifest pin, CancellationToken ct)
    {
        string nodeDir = NodeDirectory;
        bool replacing = false;
        if (Directory.Exists(nodeDir))
        {
            NodeMarker? existing = ReadNodeMarker(nodeDir);
            if (existing == null)
                return Fail("user_managed", "A ComfyUI-GGUF folder exists that PaRuX did not install. It was left untouched.");
            if (existing.Commit == pin.Commit && existing.Sha256 == pin.Sha256)
                return Ok("already_installed", "PaRuX-managed ComfyUI-GGUF at the pinned commit is already installed.");
            replacing = true;
        }

        string stagingParent = Path.Combine(_comfyRoot, StagingFolderName);
        string stage = Path.Combine(stagingParent, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stage);
            string archivePath = Path.Combine(stage, "archive.zip");
            await DownloadVerifiedAsync(pin, archivePath, ct).ConfigureAwait(false);

            string source = Path.Combine(stage, "source");
            ExtractSafely(archivePath, source);
            File.Delete(archivePath);
            if (!File.Exists(Path.Combine(source, "__init__.py")))
                throw new GgufStepException("archive_invalid", "The pinned archive does not contain the ComfyUI-GGUF package layout.");

            WriteNodeMarker(source, new NodeMarker(
                Ownership, Repo, pin.Commit, pin.Sha256, pin.ArchiveUrl,
                pin.PythonRequirements, pin.RequiredNodes, DateTimeOffset.UtcNow.ToString("O"), null));

            ct.ThrowIfCancellationRequested();
            (string Outcome, string Message)? late = PolicyRefusal();
            if (late != null) throw new GgufStepException(late.Value.Outcome, late.Value.Message);

            // Hash-locked, binary-only, no dependency resolution: nothing that was not pinned and hashed enters ComfyUI's Python.
            // gguf's own dependencies (numpy, pyyaml, requests, tqdm) are part of every ComfyUI runtime.
            string requirementsFile = Path.Combine(stage, "requirements.txt");
            File.WriteAllLines(requirementsFile, pin.PythonRequirements.Select((r, i) => r + " --hash=sha256:" + pin.PythonRequirementSha256![i]));
            string[] pipArgs = new[] { "-m", "pip", "install", "--disable-pip-version-check", "--no-input",
                "--no-deps", "--only-binary=:all:", "--require-hashes", "-r", requirementsFile };
            if (_gamingActive())
                throw new GgufStepException("gaming_active", "Gaming Mode started during the installation; nothing was installed.");
            (int exitCode, string output) = await RunPipAsync(pipArgs, ct).ConfigureAwait(false);
            if (exitCode != 0)
                throw new GgufStepException("pip_failed", "Installing the pinned Python requirements failed: " + Tail(output));

            ct.ThrowIfCancellationRequested();
            SwapIntoPlace(source, nodeDir, Path.Combine(stage, "previous"), replacing);
            return Ok("installed", "PaRuX-managed ComfyUI-GGUF installed at the pinned commit. Verify it against ComfyUI before use.");
        }
        catch (GgufStepException step)
        {
            return Fail(step.Outcome, step.Message);
        }
        catch (OperationCanceledException)
        {
            return Fail("cancelled", "Installation was cancelled; nothing was left installed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return Fail("io_failed", "Installation failed and was rolled back: " + ex.Message);
        }
        finally
        {
            TryDeleteDirectory(stage);
            TryDeleteEmptyDirectory(stagingParent);
        }
    }

    private async Task DownloadVerifiedAsync(ComfyGgufPinManifest pin, string archivePath, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, pin.ArchiveUrl);
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new GgufStepException("download_failed", "Could not download the pinned archive: " + ex.Message);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new GgufStepException("download_failed", $"The pinned archive request returned HTTP {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength is long declared && declared > MaxArchiveBytes)
                throw new GgufStepException("archive_too_large", "The pinned archive exceeds the 20 MB limit.");

            using Stream input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            long total = 0;
            while (true)
            {
                int read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > MaxArchiveBytes)
                    throw new GgufStepException("archive_too_large", "The pinned archive exceeds the 20 MB limit.");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            await output.FlushAsync(ct).ConfigureAwait(false);

            string actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, pin.Sha256, StringComparison.Ordinal))
                throw new GgufStepException("sha256_mismatch", "The downloaded archive does not match the pinned SHA-256. Nothing was extracted.");
        }
    }

    /// <summary>Validates every entry before writing anything, then writes files only inside destination.
    /// Symlink and device entries are never created: every entry is written as plain bytes by PaRuX.</summary>
    private static void ExtractSafely(string archivePath, string destination)
    {
        try
        {
            using ZipArchive zip = ZipFile.OpenRead(archivePath);
            if (zip.Entries.Count == 0 || zip.Entries.Count > MaxArchiveEntries)
                throw new GgufStepException("archive_invalid", "The pinned archive has an unexpected number of entries.");

            var plan = new List<(ZipArchiveEntry Entry, string[] Relative, bool IsDirectory)>();
            string? root = null;
            long totalBytes = 0;
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                bool isDirectory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
                string[] segments = SafeSegments(entry.FullName);
                if (segments.Length == 0) continue;

                if (root == null) root = segments[0];
                else if (segments[0] != root)
                    throw new GgufStepException("archive_invalid", "The pinned archive is not a single top-level folder.");
                if (segments.Length == 1 && !isDirectory)
                    throw new GgufStepException("archive_invalid", "The pinned archive has a file outside its top-level folder.");

                string[] relative = segments[1..];
                if (relative.Length == 0) continue;
                if (!isDirectory)
                {
                    totalBytes += entry.Length;
                    if (totalBytes > MaxExtractedBytes)
                        throw new GgufStepException("archive_invalid", "The pinned archive is larger than the extraction limit.");
                }
                plan.Add((entry, relative, isDirectory));
            }
            if (root == null) throw new GgufStepException("archive_invalid", "The pinned archive is empty.");

            string destRoot = Path.GetFullPath(destination);
            string destPrefix = destRoot + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(destRoot);
            foreach ((ZipArchiveEntry entry, string[] relative, bool isDirectory) in plan)
            {
                string target = Path.GetFullPath(Path.Combine(destRoot, Path.Combine(relative)));
                if (!target.StartsWith(destPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new GgufStepException("archive_invalid", "An archive entry escapes the extraction folder.");

                if (isDirectory)
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                if (File.Exists(target))
                    throw new GgufStepException("archive_invalid", "The pinned archive contains a duplicate entry.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using Stream source = entry.Open();
                using var sink = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[81920];
                long written = 0;
                while (true)
                {
                    int read = source.Read(buffer, 0, buffer.Length);
                    if (read == 0) break;
                    written += read;
                    if (written > MaxExtractedBytes)
                        throw new GgufStepException("archive_invalid", "The pinned archive is larger than the extraction limit.");
                    sink.Write(buffer, 0, read);
                }
            }
        }
        catch (InvalidDataException ex)
        {
            throw new GgufStepException("archive_invalid", "The pinned archive is not a valid zip file: " + ex.Message);
        }
    }

    private static string[] SafeSegments(string entryName)
    {
        if (string.IsNullOrEmpty(entryName) || entryName.Contains('\0') || entryName.Contains(':'))
            throw new GgufStepException("archive_invalid", "An archive entry has a drive-qualified or invalid name.");
        string normalized = entryName.Replace('\\', '/');
        if (normalized.StartsWith('/'))
            throw new GgufStepException("archive_invalid", "An archive entry has an absolute path.");
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (part == "." || part == "..")
                throw new GgufStepException("archive_invalid", "An archive entry escapes its folder (zip-slip).");
        }
        return parts;
    }

    private void SwapIntoPlace(string source, string nodeDir, string previousPath, bool replacing)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(nodeDir)!);
        bool movedPrevious = false;
        if (replacing && Directory.Exists(nodeDir))
        {
            // Only a PaRuX-managed folder reaches here (checked under the same gate).
            Directory.CreateDirectory(Path.GetDirectoryName(previousPath)!);
            Directory.Move(nodeDir, previousPath);
            movedPrevious = true;
        }
        try
        {
            Directory.Move(source, nodeDir);
        }
        catch
        {
            if (movedPrevious && !Directory.Exists(nodeDir) && Directory.Exists(previousPath))
                Directory.Move(previousPath, nodeDir);
            throw;
        }
    }

    private async Task<(int ExitCode, string Output)> RunPipAsync(string[] args, CancellationToken ct)
    {
        try
        {
            return await _runPython(args, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            return (-1, ex.Message);
        }
    }

    // ---------------------------------------------------------------- helpers

    private (ComfyGgufPinManifest? Pin, string Reason) LoadPin()
    {
        string? text;
        try
        {
            text = ReadManifestText();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, "The ComfyUI-GGUF pin manifest could not be read: " + ex.Message);
        }
        if (string.IsNullOrWhiteSpace(text))
            return (null, "The ComfyUI-GGUF pin manifest is missing.");

        ComfyGgufPinManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ComfyGgufPinManifest>(text, PinJsonOptions);
        }
        catch (JsonException)
        {
            return (null, "The ComfyUI-GGUF pin manifest is not valid JSON.");
        }
        if (manifest == null) return (null, "The ComfyUI-GGUF pin manifest is empty.");

        string? problem = ValidatePin(manifest);
        return problem == null ? (manifest, string.Empty) : (null, problem);
    }

    private string? ReadManifestText()
    {
        if (_manifestPath != null)
            return File.Exists(_manifestPath) ? File.ReadAllText(_manifestPath) : null;
        using Stream? stream = typeof(ComfyGgufNodeService).Assembly.GetManifestResourceStream(EmbeddedManifestName);
        if (stream == null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string? ValidatePin(ComfyGgufPinManifest m)
    {
        bool placeholder = IsPlaceholder(m.Commit) || IsPlaceholder(m.Sha256) || IsPlaceholder(m.ArchiveUrl)
            || (m.PythonRequirements ?? Array.Empty<string>()).Any(r => IsPlaceholder(r));
        if (placeholder)
            return "The ComfyUI-GGUF pin is still a placeholder. The owner must pin the reviewed commit, archive sha256 and exact Python requirement before installation is allowed.";
        if (!string.Equals(m.Repo, Repo, StringComparison.Ordinal))
            return "The ComfyUI-GGUF pin names a different repository.";
        if (m.Commit == null || !CommitPattern.IsMatch(m.Commit))
            return "The ComfyUI-GGUF pin commit must be a 40-character lowercase hex SHA.";
        if (m.Sha256 == null || !Sha256Pattern.IsMatch(m.Sha256))
            return "The ComfyUI-GGUF pin sha256 must be 64 lowercase hex characters.";
        if (!string.Equals(m.ArchiveUrl, "https://codeload.github.com/" + Repo + "/zip/" + m.Commit, StringComparison.Ordinal))
            return "The ComfyUI-GGUF pin archiveUrl must be the codeload archive of the pinned commit.";
        if (m.PythonRequirements == null || m.PythonRequirements.Length == 0
            || m.PythonRequirements.Any(r => r == null || !RequirementPattern.IsMatch(r)))
            return "The ComfyUI-GGUF pin pythonRequirements must be exact versions (name==version).";
        if (m.PythonRequirementSha256 == null || m.PythonRequirementSha256.Length != m.PythonRequirements.Length
            || m.PythonRequirementSha256.Any(h => h == null || !Sha256Pattern.IsMatch(h)))
            return "The ComfyUI-GGUF pin must give one sha256 (64 lowercase hex) per Python requirement wheel.";
        if (m.RequiredNodes == null || m.RequiredNodes.Length == 0 || m.RequiredNodes.Any(string.IsNullOrWhiteSpace))
            return "The ComfyUI-GGUF pin must list at least one required node class.";
        return null;
    }

    private static bool IsPlaceholder(string? value) =>
        value == null || value.Contains(Placeholder, StringComparison.Ordinal);

    /// <summary>Same marker contract as ComfyRuntimeStore: a PaRuX-managed build has .parux-runtime.json with a real tag.</summary>
    private bool RuntimeManaged()
    {
        string marker = Path.Combine(_comfyRoot, RuntimeMarkerName);
        if (!File.Exists(marker) || !File.Exists(_comfyPython) || !File.Exists(_comfyMain)) return false;
        try
        {
            RuntimeIdentity? identity = JsonSerializer.Deserialize<RuntimeIdentity>(File.ReadAllText(marker), PinJsonOptions);
            return identity != null && !string.IsNullOrWhiteSpace(identity.Tag) && identity.Tag != "legacy";
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static NodeMarker? ReadNodeMarker(string nodeDir)
    {
        string path = Path.Combine(nodeDir, MarkerName);
        if (!File.Exists(path)) return null;
        try
        {
            NodeMarker? marker = JsonSerializer.Deserialize<NodeMarker>(File.ReadAllText(path), MarkerJsonOptions);
            if (marker == null || marker.Ownership != Ownership || marker.Repo != Repo || string.IsNullOrEmpty(marker.Commit))
                return null;
            return marker;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static void WriteNodeMarker(string nodeDir, NodeMarker marker)
    {
        string path = Path.Combine(nodeDir, MarkerName);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(marker, MarkerJsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    private (string Outcome, string Message)? PolicyRefusal()
    {
        if (!_internetEnabled())
            return ("internet_disabled", "Internet access is off in PaRuX settings, so the pinned archive cannot be downloaded.");
        if (_offlineActive())
            return ("offline", "PaRuX is in offline mode, so ComfyUI-GGUF cannot be downloaded.");
        if (_gamingActive())
            return ("gaming_active", "Gaming Mode is active; ComfyUI-GGUF installation is refused.");
        return null;
    }

    private ComfyGgufOperationResult Ok(string outcome, string message) => new(true, outcome, message, Status());

    private ComfyGgufOperationResult Fail(string outcome, string message) => new(false, outcome, message, Status());

    private static string Tail(string text, int max = 2000)
    {
        string trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length <= max ? trimmed : trimmed[^max..];
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task<(int ExitCode, string Output)> RunEmbeddedPythonAsync(
        string python, string[] args, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(python) ?? Environment.CurrentDirectory
        };
        foreach (string arg in args) startInfo.ArgumentList.Add(arg);

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The PaRuX-managed Python could not be started.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PipTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            return (-1, "pip timed out.");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        string output = await stdout.ConfigureAwait(false) + Environment.NewLine + await stderr.ConfigureAwait(false);
        return (process.ExitCode, output);
    }

    private static void TryKill(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }

    private sealed class GgufStepException : Exception
    {
        public GgufStepException(string outcome, string message) : base(message) => Outcome = outcome;
        public string Outcome { get; }
    }

    private sealed record RuntimeIdentity(string Tag, string Variant);

    private sealed record NodeMarker(
        string Ownership,
        string Repo,
        string Commit,
        string Sha256,
        string ArchiveUrl,
        string[] PythonRequirements,
        string[] RequiredNodes,
        string InstalledUtc,
        string? VerifiedUtc);
}

public sealed record ComfyGgufNodeOptions(
    string ComfyRoot,
    Func<bool> InternetEnabled,
    Func<bool> OfflineActive,
    Func<bool> GamingActive,
    HttpClient Http,
    string? ManifestPath = null,
    Func<string[], CancellationToken, Task<(int ExitCode, string Output)>>? RunPython = null);

/// <summary>Pin manifest (Assets/config/comfyui-gguf-pin.json). Placeholders make installation refuse.</summary>
public sealed record ComfyGgufPinManifest(
    string Repo,
    string Commit,
    string ArchiveUrl,
    string Sha256,
    string[] PythonRequirements,
    string[] RequiredNodes,
    string[]? PythonRequirementSha256 = null);

public sealed record ComfyGgufNodeStatus(string State, string Message, string? Commit, string? PinCommit);

public sealed record ComfyGgufOperationResult(bool Success, string Outcome, string Message, ComfyGgufNodeStatus Status);
