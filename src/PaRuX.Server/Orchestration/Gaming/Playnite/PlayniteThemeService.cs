using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming.Playnite;

/// <summary>PaRuX's own record about the Aniki ReMake theme (what it installed, what it selected, backups). One small atomic JSON file.</summary>
public sealed class PlayniteThemeStore
{
    private const long MaxFileBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public sealed class State
    {
        /// <summary>Folder name PaRuX installed (PARUX_MANAGED). Null when PaRuX installed nothing.</summary>
        public string? ManagedFolderName { get; set; }
        public string? ManagedVersion { get; set; }
        /// <summary>Exact Playnite data root where PaRuX installed the theme. Ownership never transfers across profiles.</summary>
        public string? ManagedDataFolder { get; set; }
        /// <summary>Backup folder (under Themes\Fullscreen) of a theme folder PaRuX replaced after consent.</summary>
        public string? BackupFolder { get; set; }
        /// <summary>Playnite data folder the owner located (portable or non-default).</summary>
        public string? DataFolder { get; set; }
        public string? SelectedByPaRuX { get; set; }
        /// <summary>Exact Playnite data root where PaRuX changed Fullscreen theme selection.</summary>
        public string? SelectionDataFolder { get; set; }
        public string? PreviousTheme { get; set; }
        public bool Skipped { get; set; }
    }

    private readonly string _path;
    private readonly object _gate = new();
    private State _state = new();

    public PlayniteThemeStore() : this(PaRuXDataRoot.Combine("server", "playnite-theme.json")) { }

    public PlayniteThemeStore(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(_path) && new FileInfo(_path).Length <= MaxFileBytes)
                _state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path), JsonOptions) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { _state = new(); }
    }

    public State Get() { lock (_gate) return Copy(_state); }

    public bool Update(Action<State> change)
    {
        lock (_gate)
        {
            State next = Copy(_state);
            change(next);
            string? temp = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(next, JsonOptions));
                File.Move(temp, _path, overwrite: true);
                _state = next;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            finally
            {
                // A failed atomic replace must not accumulate stale journals containing
                // prior theme paths. Never delete the real state file or any backup.
                if (temp is not null)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }

    private static State Copy(State s) => new()
    {
        ManagedFolderName = s.ManagedFolderName, ManagedVersion = s.ManagedVersion, ManagedDataFolder = s.ManagedDataFolder,
        BackupFolder = s.BackupFolder, DataFolder = s.DataFolder,
        SelectedByPaRuX = s.SelectedByPaRuX, SelectionDataFolder = s.SelectionDataFolder,
        PreviousTheme = s.PreviousTheme, Skipped = s.Skipped
    };
}

/// <summary>
/// Optional "Aniki ReMake" Playnite Fullscreen theme: detect, locate, install after consent (staged, atomic, with backup and rollback),
/// and select it in Playnite through one consented, backed-up, reversible change that is never made while Playnite runs. It never
/// overwrites an existing theme folder without explicit consent, never writes outside Themes\Fullscreen (plus that single config value)
/// and never starts a process.
/// </summary>
internal sealed class PlayniteThemeService
{
    internal const long MaxDownloadBytes = 600L * 1024 * 1024;
    internal const string ReleaseApi = "https://api.github.com/repos/" + PlayniteThemeReleaseParser.Repository + "/releases/latest";
    internal const string LicenseFileName = "LICENSE-Aniki-ReMake-MIT.txt";
    private const string StagingPrefix = ".parux-staging-";
    private const string BackupPrefix = ".parux-backup-";

    private readonly HttpClient _http;
    private readonly IPlayniteEnvironment _env;
    private readonly PlayniteThemeStore _store;
    private readonly Func<string?> _locatedPlaynite;
    private readonly string _workFolder;
    private readonly string _backupFolder;
    private readonly Func<string, long?> _freeSpace;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _single = new(1, 1);
    private PlayniteThemeInstallStatusDto _status = new();
    private CancellationTokenSource? _cts;

    public PlayniteThemeService(HttpClient http, IPlayniteEnvironment env, PlayniteThemeStore store, Func<string?> locatedPlaynite,
        string? workFolder = null, string? backupFolder = null, Func<string, long?>? freeSpace = null)
    {
        _http = http;
        _env = env;
        _store = store;
        _locatedPlaynite = locatedPlaynite;
        _workFolder = workFolder ?? PaRuXDataRoot.Combine("server", "playnite-theme-download");
        _backupFolder = backupFolder ?? PaRuXDataRoot.Combine("server", "playnite-config-backups");
        _freeSpace = freeSpace ?? DefaultFreeSpace;
    }

    public PlayniteThemeInstallStatusDto InstallStatus { get { lock (_gate) return Copy(_status); } }
    private void Set(Action<PlayniteThemeInstallStatusDto> change) { lock (_gate) change(_status); }

    private static long? DefaultFreeSpace(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    // ---- locations ----

    /// <summary>The Playnite data folder: the owner's located one, a portable Playnite's own folder, else %APPDATA%\Playnite.</summary>
    internal string DataFolder()
    {
        string? chosen = _store.Get().DataFolder;
        if (!string.IsNullOrWhiteSpace(chosen)) return chosen;
        PlayniteComponentDto playnite = new PlayniteLocator(_env).Detect(_locatedPlaynite());
        if (playnite is { Detected: true, Folder: not null } && _env.FileExists(Path.Combine(playnite.Folder, "portable.dat"))) return playnite.Folder;
        return Path.Combine(_env.AppData, "Playnite");
    }

    internal static string ThemesFolder(string dataFolder) => Path.Combine(dataFolder, "Themes", "Fullscreen");

    private bool PlayniteRunning() => _env.RunningPlaynite().Count > 0;

    private static bool SameDataFolder(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            string left = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string right = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static bool IsAnikiFolderName(string name) =>
        name.StartsWith("Aniki_ReMake_", StringComparison.OrdinalIgnoreCase) && PlayniteThemeConfig.IsSafeThemeName(name);

    private static (string Name, string Version, string? ManifestDigest)? ReadYaml(string folder, bool includeDigest = false)
    {
        try
        {
            string file = Path.Combine(folder, "theme.yaml");
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = input.Length;
            if (length is <= 0 or > PlayniteThemeArchive.MaxManifestBytes) return null;
            byte[] bytes = new byte[(int)length];
            input.ReadExactly(bytes);
            if (input.Length != length || input.ReadByte() != -1 || PlayniteThemeArchive.DecodeManifest(bytes, bytes.Length) is not { } text)
                return null;
            var meta = PlayniteThemeArchive.ParseThemeYaml(text);
            if (meta is null || !string.Equals(meta.Value.Mode, "Fullscreen", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(meta.Value.Id, Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), StringComparison.OrdinalIgnoreCase) ||
                !PlayniteThemeArchive.IsAnikiMetadata(meta.Value.Id, meta.Value.Name)) return null;
            return (meta.Value.Name, meta.Value.Version,
                includeDigest ? Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? FindLicense(string folder)
    {
        try
        {
            foreach (string f in Directory.EnumerateFiles(folder))
            {
                string n = Path.GetFileName(f);
                if (n.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase) || n.StartsWith("LICENCE", StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith("COPYING", StringComparison.OrdinalIgnoreCase)) return n;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    // Playnite installs extensions per data folder; a valid manifest is evidence that Aniki Helper
    // is present on disk, NOT that it loaded or is compatible. Never execute a plugin to probe it.
    internal static (bool Found, string? Version) FindAnikiHelperOnDisk(string playniteDataFolder)
    {
        const string helperId = "96a983a3-3f13-4dce-a474-4052b718bb52";
        string extensions = Path.Combine(playniteDataFolder, "Extensions");
        try
        {
            if (!Directory.Exists(extensions)) return (false, null);
            int scanned = 0;
            foreach (string directory in Directory.EnumerateDirectories(extensions))
            {
                if (++scanned > 256) break;
                string manifest = Path.Combine(directory, "extension.yaml");
                var info = new FileInfo(manifest);
                if (!info.Exists || info.Length is <= 0 or > 64 * 1024) continue;

                string? id = null;
                string? version = null;
                foreach (string raw in File.ReadLines(manifest).Take(96))
                {
                    int colon = raw.IndexOf(':');
                    if (colon <= 0) continue;
                    string key = raw[..colon].Trim();
                    string value = raw[(colon + 1)..].Trim().Trim('"', '\'');
                    if (key.Equals("Id", StringComparison.OrdinalIgnoreCase)) id = value;
                    else if (key.Equals("Version", StringComparison.OrdinalIgnoreCase)) version = value;
                }
                if (Guid.TryParse(id, out Guid valueId) && valueId == Guid.Parse(helperId))
                    return (true, version is { Length: > 0 and <= 40 } ? version : null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return (false, null);
    }

    // ---- detection (read-only) ----

    public PlayniteThemeComponentDto Detect()
    {
        PlayniteThemeStore.State st = _store.Get();
        string data = DataFolder();
        var c = new PlayniteThemeComponentDto
        {
            PlayniteDataFolder = data, PlayniteDataFolderFound = Directory.Exists(data), Skipped = st.Skipped,
            PlayniteRunning = PlayniteRunning()
        };
        (bool helperFound, string? helperVersion) = FindAnikiHelperOnDisk(data);
        c.AnikiHelperFoundOnDisk = helperFound;
        c.AnikiHelperVersion = helperVersion;
        (bool readable, string? selected) = PlayniteThemeConfig.Read(PlayniteThemeConfig.FilePath(data));
        c.ConfigReadable = readable;
        c.SelectedTheme = selected;
        string themes = ThemesFolder(data);
        string? folder = null;
        try
        {
            if (Directory.Exists(themes))
            {
                var candidates = Directory.EnumerateDirectories(themes)
                    .Where(d => IsAnikiFolderName(Path.GetFileName(d)) && ReadYaml(d) is not null).ToList();
                folder = candidates.FirstOrDefault(d => string.Equals(Path.GetFileName(d), st.ManagedFolderName, StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        if (folder is not null && ReadYaml(folder, includeDigest: true) is { } manifest)
        {
            string name = Path.GetFileName(folder);
            c.Detected = true;
            c.ThemeFolder = folder;
            c.ThemeFolderName = name;
            c.Version = manifest.Version;
            c.Ownership = SameDataFolder(data, st.ManagedDataFolder) &&
                string.Equals(name, st.ManagedFolderName, StringComparison.OrdinalIgnoreCase)
                    ? ComponentOwnership.PARUX_MANAGED : ComponentOwnership.USER_MANAGED;
            c.LicenseFile = FindLicense(folder);
            c.Selected = string.Equals(selected, name, StringComparison.OrdinalIgnoreCase);
            c.SelectionReview = SelectionReview(c, manifest.ManifestDigest);
        }
        c.PreviousTheme = st.PreviousTheme;
        c.CanRestoreSelection = SameDataFolder(data, st.SelectionDataFolder) &&
            st.SelectedByPaRuX is not null && st.PreviousTheme is not null &&
            string.Equals(selected, st.SelectedByPaRuX, StringComparison.OrdinalIgnoreCase);
        bool managedTheme = c.Ownership == ComponentOwnership.PARUX_MANAGED && c.ThemeFolderName is { };
        c.RollbackBackupUnavailable = managedTheme && st.BackupFolder is not null
            && ResolveRollbackBackup(st.BackupFolder, themes, c.ThemeFolderName!) is null;
        c.CanRollback = managedTheme && !c.PlayniteRunning && !c.RollbackBackupUnavailable
            && readable && !string.IsNullOrWhiteSpace(selected) && !c.Selected;

        var actions = new List<string>();
        if (!c.Detected) { actions.Add("install"); actions.Add("locate"); actions.Add("skip"); }
        else
        {
            if (!c.Selected) actions.Add("select");
            if (c.CanRestoreSelection) actions.Add("restore-selection");
            if (c.CanRollback) actions.Add("rollback");
            actions.Add("locate");
            actions.Add("skip");
        }
        c.Actions = actions.ToArray();
        c.Message = !c.PlayniteDataFolderFound
            ? "Playnite has not created its data folder yet. Start Playnite once, then check again."
            : c.Detected ? null : "The Aniki ReMake theme is not installed in this Playnite.";
        return c;
    }

    private static string? SelectionReview(PlayniteThemeComponentDto component, string? manifestDigest)
    {
        if (!component.Detected || !component.PlayniteDataFolderFound || component.PlayniteRunning
            || !component.ConfigReadable || component.Selected || component.Skipped
            || component.PlayniteDataFolder is not { Length: > 0 and <= 32768 } profile
            || component.SelectedTheme is not { Length: > 0 } previous || !PlayniteThemeConfig.IsSafeThemeName(previous)
            || component.ThemeFolderName is not { } target || !IsAnikiFolderName(target)
            || !PlayniteThemeReviewedSelectionRequest.IsWellFormed(manifestDigest))
            return null;

        // Bind exact observations only. Do not send more profile paths or certify the theme's full contents.
        byte[] receipt = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Scope = "playnite-aniki-select-v1", Profile = profile, Previous = previous, Target = target,
            component.Ownership, Manifest = manifestDigest
        });
        return Convert.ToHexString(SHA256.HashData(receipt)).ToLowerInvariant();
    }

    public bool SetSkipped(bool skipped) => _store.Update(s => s.Skipped = skipped);

    /// <summary>"Locate existing": the owner points at the theme folder or at a Playnite data folder; PaRuX only remembers it (USER_MANAGED).</summary>
    public (PlayniteThemeComponentDto? Component, string? Error) Locate(string? input)
    {
        if (!_single.Wait(0)) return (null, "A theme operation is running; retry when it is finished.");
        try
        {
        if (string.IsNullOrWhiteSpace(input)) return (null, "Choose the Aniki ReMake theme folder or the Playnite data folder.");
        string full;
        try { full = Path.GetFullPath(input.Trim().Trim('"')); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return (null, "That path is not valid."); }
        if (!Path.IsPathFullyQualified(full) || full.StartsWith(@"\\", StringComparison.Ordinal)) return (null, "Use a folder on this PC.");
        string? data = null;
        string leaf = Path.GetFileName(full.TrimEnd('\\', '/'));
        if (IsAnikiFolderName(leaf) && Directory.Exists(full) && ReadYaml(full) is not null)
        {
            DirectoryInfo? parent = new DirectoryInfo(full).Parent;   // ...\Themes\Fullscreen
            if (parent is { Name: "Fullscreen", Parent: { Name: "Themes", Parent: not null } themes }) data = themes.Parent!.FullName;
        }
        else if (Directory.Exists(ThemesFolder(full))) data = full;
        if (data is null) return (null, "No Aniki ReMake theme folder or Playnite data folder with Themes\\Fullscreen was found there.");
        if (!_store.Update(s => { s.DataFolder = data; s.Skipped = false; })) return (null, "The location could not be saved.");
        return (Detect(), null);
        }
        finally { _single.Release(); }
    }

    // ---- release plan ----

    public async Task<PlayniteThemePlanDto> ResolveAsync(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseApi);
            request.Headers.UserAgent.ParseAdd("PaRuX-Playnite-Theme/1.0");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new PlayniteThemePlanDto { Message = "GitHub answered " + (int)response.StatusCode + "; try again later." };
            string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (json.Length > 2_000_000) return new PlayniteThemePlanDto { Message = "The release information is unexpectedly large." };
            PlayniteThemePlanDto plan = PlayniteThemeReleaseParser.Parse(json);
            if (!plan.Available) return plan;
            if (plan.SizeBytes > MaxDownloadBytes) { plan.Available = false; plan.Message = "The release is larger than PaRuX allows."; return plan; }
            string data = DataFolder();
            plan.PlayniteRunning = PlayniteRunning();
            plan.TargetFolder = ThemesFolder(data);
            string existing = Path.Combine(plan.TargetFolder, plan.ThemeFolderName!);
            plan.ExistingFolder = Directory.Exists(existing);
            if (plan.ExistingFolder) plan.ExistingVersion = ReadYaml(existing)?.Version;
            if (!Directory.Exists(data))
            { plan.Available = false; plan.Message = "Playnite has not created its data folder yet. Start Playnite once, then try again."; }
            else if (plan.PlayniteRunning)
            { plan.Message = "Playnite is running. Close it before installing (PaRuX never changes themes while Playnite runs)."; }
            else if (plan.ExistingFolder)
            { plan.Message = "This theme folder already exists. It is only replaced if you confirm, and it is kept as a backup you can roll back to."; }
            return plan;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            return new PlayniteThemePlanDto { Message = "The release information could not be downloaded (no connection?)." };
        }
    }

    // ---- install ----

    public string? Begin(PlayniteThemeInstallRequest request)
    {
        if (request is null || !request.Consent) return "Installing needs your explicit confirmation.";
        if (string.IsNullOrWhiteSpace(request.Version)) return "The version to install is missing.";
        if (!_single.Wait(0)) return "An installation is already running.";
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        Set(s => { s.Stage = "downloading"; s.BytesDownloaded = 0; s.TotalBytes = 0; s.Error = null; s.RolledBack = false; s.Version = request.Version; });
        _ = Task.Run(async () =>
        {
            try { await InstallAsync(request, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { Set(s => { s.Stage = "cancelled"; s.Error = null; }); }
            catch (Exception ex) { Set(s => { s.Stage = "failed"; s.Error = "The installation failed: " + ex.GetType().Name; }); }
            finally { _single.Release(); }
        }, CancellationToken.None);
        return null;
    }

    public void Cancel() { try { _cts?.Cancel(); } catch (ObjectDisposedException) { } }

    private void Fail(string message, bool rolledBack = false) => Set(s => { s.Stage = "failed"; s.Error = message; s.RolledBack = rolledBack; });

    internal async Task InstallAsync(PlayniteThemeInstallRequest request, CancellationToken ct)
    {
        if (PlayniteRunning()) { Fail("Playnite is running. Close it first; PaRuX never changes themes while Playnite runs."); return; }
        PlayniteThemePlanDto plan = await ResolveAsync(ct).ConfigureAwait(false);
        if (!plan.Available) { Fail(plan.Message ?? "No installable Aniki ReMake release."); return; }
        if (!string.Equals(plan.Version, request.Version, StringComparison.Ordinal))
        { Fail("The latest release changed to " + plan.Version + " since you confirmed. Review it again."); return; }
        if (plan.Sha256 is null)
        {
            if (!request.AcceptUnverified) { Fail("The release has no published checksum; confirm the unverified install explicitly."); return; }
        }
        else if (!string.Equals(plan.Sha256, request.Sha256?.Trim(), StringComparison.OrdinalIgnoreCase))
        { Fail("The checksum differs from the one you confirmed. Review the plan again."); return; }
        if (plan.ExistingFolder && !request.ReplaceExisting)
        { Fail("A folder named " + plan.ThemeFolderName + " already exists. PaRuX does not overwrite it unless you explicitly choose to replace it."); return; }

        string themes = plan.TargetFolder!;
        long? free = _freeSpace(themes);
        if (free is { } f && f < plan.SizeBytes * 3 + 64L * 1024 * 1024)
        { Fail("There is not enough free disk space for the theme (about " + (plan.SizeBytes * 3 / 1048576) + " MB needed)."); return; }

        Directory.CreateDirectory(_workFolder);
        string file = Path.Combine(_workFolder, plan.AssetName!);
        string staging = Path.Combine(themes, StagingPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            string? problem = await DownloadAsync(plan, file, ct).ConfigureAwait(false);
            if (problem is not null) { Fail(problem); return; }

            Set(s => s.Stage = "verifying");
            string actual = await Sha256Async(file, ct).ConfigureAwait(false);
            if (plan.Sha256 is not null && !string.Equals(actual, plan.Sha256, StringComparison.OrdinalIgnoreCase))
            { Fail("The downloaded file does not match the published SHA-256. It was deleted and nothing was installed."); return; }

            Set(s => s.Stage = "staging");
            Directory.CreateDirectory(themes);
            SweepStaleStaging(themes);
            var (info, error) = await Task.Run(() => PlayniteThemeArchive.ExtractAsync(file, staging, ct), ct).ConfigureAwait(false);
            if (info is null) { Fail(error ?? "The theme package could not be unpacked."); return; }
            if (!string.Equals(info.Id, plan.ThemeFolderName, StringComparison.OrdinalIgnoreCase))
            { Fail("The package theme id does not match the release asset; nothing was installed."); return; }

            string? licenseProblem = await EnsureLicenseAsync(staging, info, plan.Version!, ct).ConfigureAwait(false);
            if (licenseProblem is not null) { Fail(licenseProblem); return; }

            ct.ThrowIfCancellationRequested();
            if (PlayniteRunning()) { Fail("Playnite was started during the install; nothing was changed. Close it and try again."); return; }
            Set(s => s.Stage = "installing");
            InstallStaged(staging, themes, info, plan, request.ReplaceExisting);
        }
        finally
        {
            TryDelete(staging);
            try { if (File.Exists(file)) File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Atomic swap by rename (staging and target share the volume). Any failure puts the previous folder back.</summary>
    private void InstallStaged(string staging, string themes, ThemeArchiveInfo info, PlayniteThemePlanDto plan, bool replace)
    {
        string target = Path.Combine(themes, info.Id);
        PlayniteThemeStore.State prior = _store.Get();
        // A backup recorded before PaRuX first replaced a user's theme belongs to
        // that user, not to the most recent PaRuX-managed version. Do not overwrite
        // its provenance during later updates of this same managed installation.
        bool updatingManaged = string.Equals(prior.ManagedFolderName, info.Id, StringComparison.OrdinalIgnoreCase) &&
            SameDataFolder(prior.ManagedDataFolder, DataFolder());
        string? preservedBackup = updatingManaged ? prior.BackupFolder : null;
        if (preservedBackup is not null &&
            (!IsPaRuXBackup(preservedBackup, themes) ||
             !Directory.Exists(Path.Combine(preservedBackup, info.Id))))
        {
            Fail("The original theme backup is missing or belongs to another Playnite profile. The update was refused to protect the original.");
            return;
        }

        string? backupRoot = null;
        string? backedUp = null;
        bool stagedIn = false;
        try
        {
            if (Directory.Exists(target))
            {
                if (!replace) { Fail("The theme folder appeared during the install; nothing was changed."); return; }
                backupRoot = Path.Combine(themes, BackupPrefix + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
                Directory.CreateDirectory(backupRoot);
                string destination = Path.Combine(backupRoot, info.Id);
                Directory.Move(target, destination);
                backedUp = destination;   // set only once the original really moved
            }
            Directory.Move(staging, target);
            stagedIn = true;
            if (!File.Exists(Path.Combine(target, "theme.yaml"))) throw new IOException("The installed theme is incomplete.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            bool restored = false;
            try
            {
                // Only the copy PaRuX itself moved in may be removed; an original that never moved is never touched.
                if (stagedIn && Directory.Exists(target)) Directory.Delete(target, true);
                if (backedUp is not null && Directory.Exists(backedUp) && !Directory.Exists(target)) { Directory.Move(backedUp, target); restored = true; }
                if (backupRoot is not null && (backedUp is null || restored)) TryDelete(backupRoot);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
            Fail("The theme could not be installed (" + ex.GetType().Name + ")." +
                (backedUp is null ? string.Empty : restored ? " Your previous folder was put back." : " Your previous folder is kept in " + backupRoot + "."), restored);
            return;
        }

        if (!_store.Update(s =>
        {
            s.ManagedFolderName = info.Id;
            s.ManagedVersion = info.Version;
            s.ManagedDataFolder = DataFolder();
            // The oldest existing backup is the original owner folder. The new
            // backupRoot only contains the prior PaRuX version, never supersedes
            // an older recorded backup during a managed-to-managed update.
            s.BackupFolder = preservedBackup ?? backupRoot;
        }))
        {
            // A successful filesystem swap is NOT an install until its ownership
            // journal is committed. Roll back the uncommitted theme and restore
            // the former folder instead of leaving an untracked replacement.
            // If a reverse move fails, keep every surviving copy for recovery.
            bool restored = false;
            string? uncommitted = null;
            try
            {
                if (Directory.Exists(target))
                {
                    uncommitted = Path.Combine(themes, BackupPrefix + "uncommitted-" + Guid.NewGuid().ToString("N")[..8]);
                    Directory.Move(target, uncommitted);
                }

                if (backedUp is not null && Directory.Exists(backedUp) && !Directory.Exists(target))
                    Directory.Move(backedUp, target);

                restored = backedUp is null
                    ? !Directory.Exists(target)
                    : Directory.Exists(target) && !Directory.Exists(backedUp);
                if (restored)
                {
                    if (uncommitted is not null) TryDelete(uncommitted);
                    if (backupRoot is not null && !Directory.Exists(backedUp ?? string.Empty))
                        TryDelete(backupRoot);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The original remains either in target or its recorded backup.
            }

            Fail(restored
                ? "The ownership journal could not be saved. The previous theme state was restored; nothing was installed."
                : "The ownership journal could not be saved and automatic recovery was incomplete. Do not delete the theme or the preserved .parux-backup folders; inspect the Playnite theme folder before retrying.",
                restored);
            return;
        }
        // After the journal points to the owner's original, the intermediate
        // PaRuX-managed version may be removed. Never delete preservedBackup.
        if (backupRoot is not null && preservedBackup is not null) TryDelete(backupRoot);
        Set(s => { s.Stage = "completed"; s.Error = null; });
    }

    private static bool IsPaRuXBackup(string path, string themes)
    {
        try
        {
            string full = Path.GetFullPath(path);
            return Path.GetFileName(full).StartsWith(BackupPrefix, StringComparison.Ordinal) &&
                string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(themes).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    // Accept only the recorded in-profile backup and its exact original folder.
    // A textual in-profile path alone is not enough when a directory link was substituted.
    private static string? ResolveRollbackBackup(string backupRoot, string themes, string folderName)
    {
        if (!IsPaRuXBackup(backupRoot, themes)) return null;
        string fullBackup = Path.GetFullPath(backupRoot);
        string original = Path.Combine(fullBackup, folderName);
        try
        {
            const FileAttributes expected = FileAttributes.Directory;
            const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint;
            if ((File.GetAttributes(Path.GetDirectoryName(themes)!) & mask) != expected ||
                (File.GetAttributes(themes) & mask) != expected ||
                (File.GetAttributes(fullBackup) & mask) != expected ||
                (File.GetAttributes(original) & mask) != expected)
                return null;
            return original;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { return null; }
    }

    private static void SweepStaleStaging(string themes)
    {
        try
        {
            foreach (string d in Directory.EnumerateDirectories(themes, StagingPrefix + "*")) TryDelete(d);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The MIT license text must stay with the theme: the archive's own, else the repository's LICENSE at the release tag.</summary>
    private async Task<string?> EnsureLicenseAsync(string staging, ThemeArchiveInfo info, string tag, CancellationToken ct)
    {
        if (info.LicenseFile is not null) return null;
        string text;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://raw.githubusercontent.com/" + PlayniteThemeReleaseParser.Repository + "/" + Uri.EscapeDataString(tag) + "/LICENSE");
            request.Headers.UserAgent.ParseAdd("PaRuX-Playnite-Theme/1.0");
            using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || !PlayniteThemeReleaseParser.IsAllowedFinalHost(response.RequestMessage?.RequestUri, license: true))
                return "The MIT license text of the theme could not be obtained, so nothing was installed.";
            text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            return "The MIT license text of the theme could not be downloaded, so nothing was installed.";
        }
        if (text.Length is < 200 or > 20_000 || text.IndexOf("MIT License", StringComparison.OrdinalIgnoreCase) < 0 ||
            text.IndexOf("Permission is hereby granted", StringComparison.OrdinalIgnoreCase) < 0)
            return "The theme license text is not the MIT license PaRuX expected, so nothing was installed.";
        string notice = text.TrimEnd() + Environment.NewLine + Environment.NewLine +
            "Aniki ReMake " + info.Version + " - " + PlayniteThemeReleaseParser.SourceUrl + Environment.NewLine +
            "Installed by PaRuX from the official release; this notice is kept with the theme." + Environment.NewLine;
        await File.WriteAllTextAsync(Path.Combine(staging, LicenseFileName), notice, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> DownloadAsync(PlayniteThemePlanDto plan, string file, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, plan.DownloadUrl);
        request.Headers.UserAgent.ParseAdd("PaRuX-Playnite-Theme/1.0");
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return "The download failed (HTTP " + (int)response.StatusCode + ").";
        if (!PlayniteThemeReleaseParser.IsAllowedFinalHost(response.RequestMessage?.RequestUri, license: false))
            return "The download was redirected to an untrusted host and was refused.";
        long total = response.Content.Headers.ContentLength ?? plan.SizeBytes;
        if (total > MaxDownloadBytes || total <= 0) return "The download size is not acceptable.";
        Set(s => s.TotalBytes = total);
        await using Stream source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        byte[] buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            done += read;
            if (done > MaxDownloadBytes) return "The download is larger than expected and was stopped.";
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            long snapshot = done;
            Set(s => s.BytesDownloaded = snapshot);
        }
        return done == total ? null : "The download ended early; nothing was installed.";
    }

    private static async Task<string> Sha256Async(string file, CancellationToken ct)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
    }

    // ---- rollback / removal of what PaRuX installed ----

    /// <summary>Restores the folder PaRuX replaced, or removes a theme PaRuX installed. Only PARUX_MANAGED, only with consent, never while Playnite runs.</summary>
    public PlayniteThemeActionResultDto Rollback(bool consent)
    {
        if (!consent) return Refused("This needs your explicit confirmation.");
        if (!_single.Wait(0)) return Refused("A theme operation is already running.");
        try
        {
            if (PlayniteRunning()) return Refused("Playnite is running. Close it first; PaRuX never changes themes while Playnite runs.");
            PlayniteThemeComponentDto c = Detect();
            if (!c.Detected || c.Ownership != ComponentOwnership.PARUX_MANAGED || c.ThemeFolder is null || c.ThemeFolderName is null)
                return Refused("PaRuX did not install this theme, so PaRuX will not change it.");
            if (!c.ConfigReadable || string.IsNullOrWhiteSpace(c.SelectedTheme))
                return Refused("Playnite's active Fullscreen theme could not be verified. Select another theme in Playnite, close Playnite, then retry.");
            if (c.Selected) return Refused("The theme is selected in Playnite. Restore the previous theme first.");

            PlayniteThemeStore.State st = _store.Get();
            if (!SameDataFolder(c.PlayniteDataFolder, st.ManagedDataFolder) ||
                !string.Equals(c.ThemeFolderName, st.ManagedFolderName, StringComparison.OrdinalIgnoreCase))
                return Refused("PaRuX could not confirm the same theme ownership record; nothing was removed.");
            string themes = ThemesFolder(c.PlayniteDataFolder!);
            string target = c.ThemeFolder;
            string removed = Path.Combine(themes, BackupPrefix + "removed-" + Guid.NewGuid().ToString("N")[..8]);
            string retired = Path.Combine(removed, c.ThemeFolderName);
            string? backed = null;
            if (st.BackupFolder is not null)
            {
                // A replacement install promises a reversible original. If the journal
                // points to an untrusted/missing backup, fail closed rather than silently
                // deleting the managed theme and losing the owner's restore route.
                if (!IsPaRuXBackup(st.BackupFolder, themes))
                    return Refused("The recorded backup is outside this Playnite profile; nothing was removed.");
                backed = ResolveRollbackBackup(st.BackupFolder, themes, c.ThemeFolderName);
                if (backed is null)
                    return Refused("The original theme backup is missing or could not be verified. Nothing was removed; recover the backup before retrying.");
            }
            if (PlayniteRunning())
                return Refused("Playnite was started during rollback preparation; close it and retry.");
            // A fresh sample reduces the read-to-move gap but is not a lease on Playnite's config.
            var (readable, selected) = PlayniteThemeConfig.Read(PlayniteThemeConfig.FilePath(c.PlayniteDataFolder!));
            if (!readable || string.IsNullOrWhiteSpace(selected)
                || string.Equals(selected, c.ThemeFolderName, StringComparison.OrdinalIgnoreCase))
                return Refused("Playnite's Fullscreen selection changed or could not be verified; nothing was removed.");
            bool movedManaged = false;
            bool restoredOriginal = false;
            try
            {
                Directory.CreateDirectory(removed);
                Directory.Move(target, retired);
                movedManaged = true;
                if (backed is not null)
                {
                    // A replacement can only succeed by restoring its original.
                    // A changed/missing backup enters the existing compensation path.
                    if (ResolveRollbackBackup(st.BackupFolder!, themes, c.ThemeFolderName) != backed)
                        throw new IOException("The original theme backup changed during rollback");
                    Directory.Move(backed, target);
                    restoredOriginal = true;
                }

                // Filesystem changes are reversible until the ownership journal is durably saved.
                // Never delete the managed copy while PaRuX still claims that it owns the folder.
                if (!_store.Update(state =>
                    {
                        state.ManagedFolderName = null;
                        state.ManagedVersion = null;
                        state.ManagedDataFolder = null;
                        state.BackupFolder = null;
                    }))
                    throw new IOException("The ownership journal could not be saved");

                if (restoredOriginal) TryDelete(st.BackupFolder!);
                TryDelete(removed);
                return new PlayniteThemeActionResultDto
                {
                    Ok = true,
                    Outcome = restoredOriginal ? "rolled-back" : "removed",
                    Message = restoredOriginal ? "Your previous theme folder was put back." : "The theme PaRuX installed was removed."
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A failed journal write or move MUST NOT leave the user's original folder lost.
                bool recovered = true;
                try
                {
                    if (restoredOriginal && backed is not null && Directory.Exists(target) && !Directory.Exists(backed))
                        Directory.Move(target, backed);
                    if (movedManaged && Directory.Exists(retired) && !Directory.Exists(target))
                        Directory.Move(retired, target);
                }
                catch (Exception recoveryError) when (recoveryError is IOException or UnauthorizedAccessException)
                {
                    recovered = false;
                }
                // Do not confuse a completed recovery attempt with a verified recovery:
                // a user or Playnite process can recreate the target while we are
                // restoring the managed folder. In that case keep the retired copy,
                // never recursively delete the only surviving managed theme.
                recovered = recovered &&
                    (!movedManaged || Directory.Exists(target)) &&
                    (!restoredOriginal || (backed is not null && Directory.Exists(backed))) &&
                    !Directory.Exists(retired);
                if (recovered) TryDelete(removed);
                return Refused("The theme rollback failed (" + ex.GetType().Name + "). " +
                    (recovered ? "The previous state was restored; nothing was removed." :
                        "Automatic recovery was incomplete. Check the Playnite Themes/Fullscreen folders and the PaRuX backup before retrying."));
            }
        }
        finally { _single.Release(); }
    }

    // ---- selecting the theme in Playnite (single consented, backed-up, reversible config change) ----

    public PlayniteThemeActionResultDto Select(bool consent) => SelectCore(consent, null);

    internal PlayniteThemeActionResultDto SelectReviewed(PlayniteThemeReviewedSelectionRequest? request)
    {
        if (request?.Consent != true) return Refused("Changing Playnite's selected theme needs your explicit confirmation.");
        if (!PlayniteThemeReviewedSelectionRequest.IsWellFormed(request.SelectionReview)) return SelectionReviewExpired();
        return SelectCore(true, request.SelectionReview);
    }

    private static PlayniteThemeActionResultDto SelectionReviewExpired() =>
        Refused("The reviewed Playnite profile, theme or setting is no longer available. Refresh and review it again; nothing was changed.");

    private PlayniteThemeActionResultDto SelectCore(bool consent, string? review)
    {
        if (!consent) return Refused("Changing Playnite's selected theme needs your explicit confirmation.");
        PlayniteThemeComponentDto c = Detect();
        if (review is not null && !string.Equals(c.SelectionReview, review, StringComparison.Ordinal))
            return SelectionReviewExpired();
        if (!c.Detected || c.ThemeFolderName is null) return Refused("The Aniki ReMake theme is not installed in Playnite.");
        if (c.PlayniteRunning)
            return Refused("Playnite is running, so PaRuX will not edit its configuration. Close Playnite (Desktop and Fullscreen), or choose the Aniki ReMake theme yourself in Playnite Fullscreen > Settings > Theme.");
        if (!c.ConfigReadable) return Refused("Playnite's Fullscreen configuration has no readable Theme setting. Start Playnite Fullscreen once, or choose the theme in Playnite yourself.");
        if (c.Selected) return new PlayniteThemeActionResultDto { Ok = true, Outcome = "already-selected", Message = "Aniki ReMake is already the selected Fullscreen theme." };
        return ChangeTheme(c.PlayniteDataFolder!, c.SelectedTheme, c.ThemeFolderName, "selected", previous => _store.Update(s => { s.SelectedByPaRuX = c.ThemeFolderName; s.SelectionDataFolder = c.PlayniteDataFolder; s.PreviousTheme = previous; }),
            review is null ? null : () => string.Equals(Detect().SelectionReview, review, StringComparison.Ordinal));
    }

    /// <summary>Puts the previously selected theme back, but only if PaRuX made the change and nothing has changed it since.</summary>
    public PlayniteThemeActionResultDto RestoreSelection(bool consent)
    {
        if (!consent) return Refused("Changing Playnite's selected theme needs your explicit confirmation.");
        PlayniteThemeStore.State st = _store.Get();
        PlayniteThemeComponentDto c = Detect();
        if (PlayniteRunning())
            return Refused("Playnite is running, so PaRuX will not edit its configuration. Close it first, or change the theme in Playnite yourself.");
        if (st.SelectedByPaRuX is null || st.PreviousTheme is null || !c.CanRestoreSelection)
            return Refused("PaRuX did not change the theme, or it was changed afterwards, so PaRuX leaves it as it is.");
        return ChangeTheme(c.PlayniteDataFolder!, c.SelectedTheme, st.PreviousTheme, "restored", _ => _store.Update(s => { s.SelectedByPaRuX = null; s.SelectionDataFolder = null; s.PreviousTheme = null; }));
    }

    private PlayniteThemeActionResultDto ChangeTheme(string dataFolder, string? expectedTheme, string newTheme,
        string outcome, Func<string?, bool> record, Func<bool>? stillReviewed = null)
    {
        if (!_single.Wait(0)) return Refused("A theme operation is already running.");
        try
        {
        if (!SameDataFolder(DataFolder(), dataFolder))
            return Refused("The selected Playnite profile changed. Refresh the theme status before editing.");
        if (PlayniteRunning()) return Refused("Playnite started while the theme was being configured. Close it and retry.");
        string config = PlayniteThemeConfig.FilePath(dataFolder);
        string? backup = null;
        bool published = false;
        try
        {
            byte[]? original = PlayniteThemeConfig.ReadSnapshot(config);
            if (original is null) return Refused("Playnite's configuration is unavailable or too large; nothing was changed.");
            var (readable, previous) = PlayniteThemeConfig.ReadTheme(original);
            if (!readable || !string.Equals(previous, expectedTheme, StringComparison.Ordinal))
                return Refused("Playnite's selected theme changed or its configuration is ambiguous; nothing was changed.");
            byte[]? changed = PlayniteThemeConfig.WithTheme(original, newTheme);
            if (changed is null) return Refused("The configuration could not be edited safely; nothing was changed.");

            // The final profile/config checks remain in place. Recheck the reviewed target before creating any backup.
            if (stillReviewed is not null && !stillReviewed()) return SelectionReviewExpired();
            Directory.CreateDirectory(_backupFolder);
            backup = Path.Combine(_backupFolder, "fullscreenConfig." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") +
                "." + Guid.NewGuid().ToString("N") + ".json");
            using (var copy = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                copy.Write(original);
            if (!ReplaceConfigIfCurrent(config, original, changed, stillReviewed))
                return Refused(stillReviewed is null
                    ? "Playnite started or its configuration changed before replacement; PaRuX left it untouched."
                    : "Playnite started or its reviewed state changed before replacement; PaRuX left the configuration untouched.", backup);
            published = true;
            if (PlayniteThemeConfig.ReadSnapshot(config) is not { } after || !after.AsSpan().SequenceEqual(changed))
                return Refused("The change could not be verified. PaRuX did not overwrite the current file again; the backup is available.", backup);
            if (!record(previous))
            {
                bool rolledBack = ReplaceConfigIfCurrent(config, changed, original) &&
                    PlayniteThemeConfig.ReadSnapshot(config) is { } restored && restored.AsSpan().SequenceEqual(original);
                return Refused(rolledBack
                    ? "PaRuX could not save the selection journal, so the original Playnite configuration was restored."
                    : "PaRuX could not save the selection journal or verify a rollback. The backup is available.", backup);
            }
            return new PlayniteThemeActionResultDto
            {
                Ok = true, Outcome = outcome, BackupFile = backup,
                Message = outcome == "selected"
                    ? "Aniki ReMake is now the Playnite Fullscreen theme. A backup of the configuration was saved and you can restore the previous theme."
                    : "The previous Playnite Fullscreen theme was restored."
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refused(published
                ? "PaRuX could not complete verification after replacing the configuration. The backup is available."
                : "Playnite's configuration could not be changed (" + ex.GetType().Name + ").", backup);
        }
        }
        finally { _single.Release(); }
    }

    private bool ReplaceConfigIfCurrent(string config, byte[] expected, byte[] replacement, Func<bool>? stillReviewed = null)
    {
        string temp = config + ".parux-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(replacement);
            // This checks a fresh snapshot, not an OS-level lease spanning a third-party writer.
            if ((stillReviewed is not null && !stillReviewed()) || PlayniteRunning()
                || PlayniteThemeConfig.ReadSnapshot(config) is not { } found || !found.AsSpan().SequenceEqual(expected))
                return false;
            File.Move(temp, config, overwrite: true);
            return true;
        }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    private static PlayniteThemeActionResultDto Refused(string message, string? backup = null) =>
        new() { Ok = false, Outcome = "refused", Message = message, BackupFile = backup };

    private static PlayniteThemeInstallStatusDto Copy(PlayniteThemeInstallStatusDto s) => new()
    { Stage = s.Stage, BytesDownloaded = s.BytesDownloaded, TotalBytes = s.TotalBytes, Error = s.Error, Version = s.Version, RolledBack = s.RolledBack };
}
