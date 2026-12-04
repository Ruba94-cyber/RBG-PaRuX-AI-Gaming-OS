using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>
/// Explicit, opt-in delivery adapter for games whose *documented* loader accepts
/// standalone ZIP files in an existing mods/resourcepacks/addons directory.
/// Copies only a verified PaRuX-created inert PNG-overlay ZIP, with a unique
/// PaRuX-owned filename. Never overwrites/deletes pre-existing game files,
/// extracts an archive, executes code, patches a game, edits memory, enables
/// anti-cheat bypass or asserts real-time reload. Removal is SHA-bound.
/// </summary>
public sealed partial class GameModDropInService
{
    private const int MaxBundleBytes = 16 * 1024 * 1024;
    private const int MaxReceipts = 200;
    private const int MaxRequiredMods = 4;
    private const long OverlayScanBudget = 64L * 1024 * 1024;
    private readonly string _exportRoot;
    private readonly string _receiptRoot;
    private readonly Func<bool> _gaming;
    private readonly Func<string, bool> _gameProcessRunning;
    private readonly object _gate = new();

    private sealed record Overlay(string Title, string AssetPath, string AssetSha256);
    private enum OverlayScan { Clear, Duplicate, Conflict, Unknown }
    private enum EntryObservation { Missing, File, Unsafe }
    private enum RestoreStageObservation { Missing, Verified, Blocked }

    private sealed record Receipt(
        string Id, string GameName, string ModFolder, string InstalledFile,
        string BundleSha256, string InstalledSha256, DateTime CreatedUtc,
        string? GameExecutablePath = null,
        GameModDropInDependency[]? RequiredMods = null);

    public GameModDropInService(LocalRuntimeService runtime)
        : this(() => runtime.GamingMode,
            Path.Combine(PaRuXDataRoot.Path, "server", "game-asset-mods"),
            Path.Combine(PaRuXDataRoot.Path, "server", "game-mod-install-receipts")) { }

    internal GameModDropInService(Func<bool> gaming, string exportRoot, string receiptRoot,
        Func<string, bool>? gameProcessRunning = null)
    {
        _gaming = gaming ?? throw new ArgumentNullException(nameof(gaming));
        _gameProcessRunning = gameProcessRunning ?? GameModProcessGuard.IsRunning;
        _exportRoot = Path.GetFullPath(exportRoot);
        _receiptRoot = Path.GetFullPath(receiptRoot);
    }

    private string RequireStoppedGame(string? executable)
    {
        string full = GameModProcessGuard.ValidateExecutable(executable);
        if (_gameProcessRunning(full))
            throw new InvalidOperationException(
                "The selected game is still running or paused. Fully close it before installing or removing a ZIP mod.");
        return full;
    }

    private static string Sha(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool ValidSha(string? sha) =>
        sha is { Length: 64 } && sha.All(Uri.IsHexDigit);

    private static bool ValidId(string? id) =>
        id is { Length: 32 } && id.All(Uri.IsHexDigit);

    private static void RequireOffline(Func<bool> gaming, bool confirmed)
    {
        if (!confirmed)
            throw new ArgumentException("Confirm the offline game is fully closed before changing its mod directory.");
        if (gaming())
            throw new InvalidOperationException("Mod installation/removal is disabled during Gaming Mode.");
    }

    internal static string ValidateModFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || folder.Length > 1024 ||
            !Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Choose a local absolute mod directory; network shares are not supported.");
        string full = Path.GetFullPath(folder);
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(full));
        if (name is null || !(name.Equals("mods", StringComparison.OrdinalIgnoreCase)
            || name.Equals("resourcepacks", StringComparison.OrdinalIgnoreCase)
            || name.Equals("addons", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Choose an existing mods, resourcepacks or addons folder documented by the game's loader.");
        if (!ManualGameLibrary.IsSafeDirectory(full))
            throw new InvalidOperationException("Mod directory is missing or contains a symlink/junction.");
        return Path.TrimEndingDirectorySeparator(full);
    }

    private void EnsureReceiptRoot()
    {
        // Before creating an owned child, refuse a linked parent: creation
        // itself must not traverse a pre-existing user-controlled junction.
        string parent = Path.GetDirectoryName(_receiptRoot)!;
        if (!ManualGameLibrary.IsSafeDirectory(parent))
            throw new InvalidDataException("PaRuX mod receipts parent directory is unsafe.");
        Directory.CreateDirectory(_receiptRoot);
        if (!ManualGameLibrary.IsSafeDirectory(_receiptRoot))
            throw new InvalidDataException("PaRuX mod receipts directory is unsafe.");
    }

    private string ReceiptPath(string id) =>
        Path.Combine(_receiptRoot, "parux-mod-" + id + ".json");

    // Not a .zip and never stored in the user's selected loader/game tree.
    private string ArchivePath(string id) =>
        Path.Combine(_receiptRoot, "parux-mod-" + id + ".inactive-backup");

    private static string RestoreStagePath(string folder, string id) =>
        Path.Combine(folder, ".parux-mod-" + id + ".restore.partial");

    private static bool RootsOverlap(string first, string second)
    {
        static string WithSeparator(string path) => Path.EndsInDirectorySeparator(path)
            ? path : path + Path.DirectorySeparatorChar;
        first = WithSeparator(Path.GetFullPath(first));
        second = WithSeparator(Path.GetFullPath(second));
        return first.StartsWith(second, StringComparison.OrdinalIgnoreCase) ||
            second.StartsWith(first, StringComparison.OrdinalIgnoreCase);
    }

    private string RequireArchiveScope(Receipt receipt, string executable)
    {
        string folder = ValidateModFolder(receipt.ModFolder);
        if (!ManualGameLibrary.IsSafeDirectory(_receiptRoot) || !ArchiveIsOutsideLoaderTree(folder, executable))
            throw new InvalidOperationException("The private archive store is not safely outside the selected game and loader paths.");
        string target = Path.Combine(folder, "parux-mod-" + receipt.Id + ".zip");
        if (!string.Equals(target, receipt.InstalledFile, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Installed mod target no longer matches the recovery receipt.");
        return target;
    }

    private bool ArchiveIsOutsideLoaderTree(string folder, string? executable)
    {
        if (executable is null || !Path.IsPathFullyQualified(executable)) return false;
        string? loaderTree = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
        string? gameFolder = Path.GetDirectoryName(Path.GetFullPath(executable));
        return loaderTree is not null && gameFolder is not null &&
            !RootsOverlap(_receiptRoot, loaderTree) && !RootsOverlap(_receiptRoot, gameFolder);
    }

    private static void RequireRegularFile(string path, int maxBytes)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
            file.Length is < 1 || file.Length > maxBytes)
            throw new InvalidDataException("The mod package is missing, linked or over its size limit.");
    }

    private static byte[] ReadExactBounded(Stream source, long length, int maxBytes)
    {
        if (length is < 1 || length > maxBytes)
            throw new InvalidDataException("Mod data is outside its size limit.");
        var bytes = new byte[(int)length];
        source.ReadExactly(bytes);
        if (source.ReadByte() != -1) throw new InvalidDataException("Mod data changed length.");
        return bytes;
    }

    private static byte[] ReadBoundedFile(string path, int maxBytes)
    {
        RequireRegularFile(path, maxBytes);
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadExactBounded(source, source.Length, maxBytes);
    }

    private byte[] ReadOwnedBundle(string path, string expected)
    {
        if (!ValidSha(expected) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Select a known, SHA-verified PaRuX-created ZIP bundle.");
        string full = Path.GetFullPath(path);
        string name = Path.GetFileName(full);
        if (!string.Equals(Path.GetDirectoryName(full), _exportRoot, StringComparison.OrdinalIgnoreCase) ||
            name.Length != "parux-game-texture-".Length + 32 + 4 ||
            !name.StartsWith("parux-game-texture-", StringComparison.Ordinal) ||
            !name.EndsWith(".zip", StringComparison.Ordinal) ||
            !ValidId(name.Substring("parux-game-texture-".Length, 32)) ||
            !ManualGameLibrary.IsSafeDirectory(_exportRoot))
            throw new InvalidOperationException("Only a PaRuX-owned, directly exported asset ZIP may be installed.");
        byte[] bytes = ReadBoundedFile(full, MaxBundleBytes);
        if (!string.Equals(Sha(bytes), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The exported ZIP changed since review. Export the mod again.");
        return bytes;
    }

    /// <summary>
    /// Accept exactly one PNG and PaRuX manifest from the exporter. No archive
    /// extraction occurs: this validation prevents executable/script payloads
    /// being shipped by PaRuX through the opt-in drop-in bridge.
    /// </summary>
    private static Overlay ValidateBundle(byte[] bytes, ref long remainingExpanded)
    {
        if (bytes is not { Length: >= 120 and <= MaxBundleBytes })
            throw new InvalidDataException("Asset mod ZIP is missing or exceeds the safe size limit.");
        using var input = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count != 2)
            throw new InvalidDataException("Mod ZIP must contain exactly one PNG and one PaRuX manifest.");
        var meta = archive.GetEntry(".parux/manifest.json")
            ?? throw new InvalidDataException("Mod ZIP has no PaRuX manifest.");
        if (meta.Length is < 2 or > 8192)
            throw new InvalidDataException("Mod manifest is too large.");
        // Regular files only; do not accept symlink entries in either slot.
        if ((meta.ExternalAttributes >> 16 & 0xF000) == 0xA000)
            throw new InvalidDataException("Mod ZIP contains a linked manifest.");
        if (meta.Length > remainingExpanded)
            throw new InvalidDataException("Mod scan reached its expanded-data limit.");
        remainingExpanded -= meta.Length;
        using var metadata = meta.Open();
        using var doc = JsonDocument.Parse(ReadExactBounded(metadata, meta.Length, 8192),
            new JsonDocumentOptions { MaxDepth = 12 });
        JsonElement json = doc.RootElement;
        string kind = json.GetProperty("kind").GetString() ?? "";
        string relative = GameAssetModService.ValidateAssetPath(
            json.GetProperty("relativeAssetPath").GetString());
        if (kind != "png-overlay" || json.GetProperty("installation").GetString() != "manual" ||
            json.GetProperty("hotReloadGuaranteed").GetBoolean() ||
            json.GetProperty("createdBy").GetString() != "PaRuX" ||
            json.GetProperty("formatVersion").GetInt32() != 1)
            throw new InvalidDataException("Unsupported or untrusted mod package manifest.");
        var png = archive.Entries.SingleOrDefault(x => x.FullName == relative)
            ?? throw new InvalidDataException("Expected replacement PNG not found.");
        if ((png.ExternalAttributes >> 16 & 0xF000) == 0xA000 ||
            png.Length is < 33 or > 8 * 1024 * 1024)
            throw new InvalidDataException("Mod PNG is linked, empty or too large.");
        string? expectedAssetSha = json.GetProperty("modifiedSha256").GetString();
        if (!ValidSha(expectedAssetSha))
            throw new InvalidDataException("Mod PNG digest is missing.");
        if (png.Length > remainingExpanded)
            throw new InvalidDataException("Mod scan reached its expanded-data limit.");
        remainingExpanded -= png.Length;
        using Stream source = png.Open();
        byte[] raster = ReadExactBounded(source, png.Length, 8 * 1024 * 1024);
        string assetSha = Sha(raster);
        if (!string.Equals(assetSha, expectedAssetSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Mod replacement texture failed SHA-256 verification.");
        (int width, int height) = PngAssetGuard.ReadDimensions(raster);
        if (width != json.GetProperty("width").GetInt32() ||
            height != json.GetProperty("height").GetInt32())
            throw new InvalidDataException("Mod image dimensions differ from the review manifest.");
        return new Overlay(json.GetProperty("title").GetString() ?? "", relative, assetSha);
    }

    private static EntryObservation ObserveEntry(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                ? EntryObservation.Unsafe : EntryObservation.File;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Some filesystems report no target for a dangling link. Do not
            // mistake that directory entry for a positively absent path.
            try { return new FileInfo(path).LinkTarget is null ? EntryObservation.Missing : EntryObservation.Unsafe; }
            catch (Exception linkError) when (linkError is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or System.Security.SecurityException)
            { return EntryObservation.Unsafe; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return EntryObservation.Unsafe; }
    }

    private static bool TargetMayExist(string path) => ObserveEntry(path) != EntryObservation.Missing;

    private OverlayScan ScanOwnedOverlays(string folder, Overlay candidate)
    {
        long remaining = OverlayScanBudget;
        long remainingExpanded = OverlayScanBudget;
        bool unknown = false;
        bool duplicate = false;
        foreach (Receipt existing in ReadReceipts(invalidId =>
        {
            // A damaged receipt that cannot establish any path matters only if
            // this folder contains its exact PaRuX-generated ZIP name.
            unknown |= TargetMayExist(Path.Combine(folder, "parux-mod-" + invalidId + ".zip"));
        }))
        {
            if (_gaming()) return OverlayScan.Unknown;
            if (!string.Equals(Path.TrimEndingDirectorySeparator(existing.ModFolder), folder,
                StringComparison.OrdinalIgnoreCase))
                continue;
            string target = Path.Combine(folder, "parux-mod-" + existing.Id + ".zip");
            if (!TargetMayExist(target)) continue; // missing/pending receipt
            if (string.IsNullOrWhiteSpace(existing.GameExecutablePath))
            {
                unknown = true;
                continue;
            }
            try
            {
                RequireRegularFile(target, MaxBundleBytes);
                int budget = (int)Math.Min(remaining, MaxBundleBytes);
                long length = new FileInfo(target).Length;
                if (length > budget) { unknown = true; continue; }

                // Charge the actual stream length before allocating or reading.
                using var source = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                length = source.Length;
                if (length > budget) { unknown = true; continue; }
                remaining -= length;
                byte[] bytes = ReadExactBounded(source, length, budget);
                if (!string.Equals(Sha(bytes), existing.InstalledSha256, StringComparison.OrdinalIgnoreCase))
                {
                    unknown = true;
                    continue;
                }

                Overlay installed = ValidateBundle(bytes, ref remainingExpanded);
                if (!string.Equals(candidate.AssetPath, installed.AssetPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.Equals(candidate.AssetSha256, installed.AssetSha256, StringComparison.Ordinal))
                    return OverlayScan.Conflict;
                duplicate = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                or ArgumentException or JsonException or KeyNotFoundException or InvalidOperationException
                or FormatException or NotSupportedException)
            { unknown = true; }
        }
        return duplicate ? OverlayScan.Duplicate : unknown ? OverlayScan.Unknown : OverlayScan.Clear;
    }

    private (byte[] Bundle, Overlay Overlay) ReadReviewedOverlay(string bundlePath, string expectedSha)
    {
        byte[] bundle = ReadOwnedBundle(bundlePath, expectedSha);
        Overlay overlay;
        long remainingExpanded = OverlayScanBudget;
        try { overlay = ValidateBundle(bundle, ref remainingExpanded); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or
            InvalidOperationException or FormatException or NotSupportedException or EndOfStreamException)
        { throw new InvalidDataException("The PaRuX mod ZIP manifest is invalid.", ex); }
        if (string.IsNullOrWhiteSpace(overlay.Title) || overlay.Title.Length > 100 ||
            overlay.Title.Any(char.IsControl))
            throw new InvalidDataException("Mod ZIP has an invalid game title.");
        return (bundle, overlay);
    }

    private OverlayScan ScanWithoutCreatingReceiptDirectory(string folder, Overlay overlay)
    {
        // Unlike installation, preview never initializes the receipt directory.
        // Confirm its parent is safe before inferring that a missing directory
        // is an empty receipt inventory.
        string parent = Path.GetDirectoryName(_receiptRoot)!;
        if (!ManualGameLibrary.IsSafeDirectory(parent)) return OverlayScan.Unknown;
        if (!TargetMayExist(_receiptRoot)) return OverlayScan.Clear;
        if (!ManualGameLibrary.IsSafeDirectory(_receiptRoot)) return OverlayScan.Unknown;
        try
        {
            if (Directory.EnumerateFiles(_receiptRoot, "parux-mod-*.json")
                .Take(MaxReceipts + 1).Count() > MaxReceipts)
                return OverlayScan.Unknown;
            return ScanOwnedOverlays(folder, overlay);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Security.SecurityException)
        { return OverlayScan.Unknown; }
    }

    public GameModDropInPreviewDto Preview(GameModDropInPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        void CheckGamingMode()
        {
            if (_gaming()) throw new InvalidOperationException("Mod conflict review is unavailable during Gaming Mode.");
        }
        CheckGamingMode();
        lock (_gate)
        {
            CheckGamingMode();
            string folder = ValidateModFolder(request.TargetModFolder);
            (_, Overlay overlay) = ReadReviewedOverlay(request.BundlePath, request.BundleSha256);
            OverlayScan scan = ScanWithoutCreatingReceiptDirectory(folder, overlay);
            CheckGamingMode();
            string state = scan switch
            {
                OverlayScan.Clear => "clear",
                OverlayScan.Duplicate => "duplicate",
                OverlayScan.Conflict => "conflict",
                _ => "unverified"
            };
            return new GameModDropInPreviewDto(request.BundleSha256.ToLowerInvariant(), folder, overlay.AssetPath, state);
        }
    }

    private static bool ValidRequiredMods(IReadOnlyList<GameModDropInDependency>? dependencies)
    {
        if (dependencies is null) return true;
        if (dependencies.Count > MaxRequiredMods) return false;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return dependencies.All(dependency => dependency is not null &&
            ValidId(dependency.ReceiptId) && ValidSha(dependency.InstalledSha256) &&
            ids.Add(dependency.ReceiptId));
    }

    private static bool SameDependencyPath(string? candidate, string admitted) =>
        !string.IsNullOrWhiteSpace(candidate) &&
        string.Equals(Path.TrimEndingDirectorySeparator(candidate),
            Path.TrimEndingDirectorySeparator(admitted),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private void RequireVerifiedDependencies(
        GameModDropInDependency[]? dependencies, string folder, string executable, string? dependentId = null)
    {
        if (dependencies is not { Length: > 0 }) return;
        const string incomplete = "PaRuX could not verify the required ZIP chain. No ZIP will be published.";
        var records = new Dictionary<string, Receipt>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Fresh, complete, bounded owner receipt snapshot. Only reached records that bind
        // to the selected target below may cause archive/installed-file reads.
        try
        {
            foreach (var record in ReadReceipts(onInvalid: id => ambiguous.Add(id),
                         onCapped: () => throw new InvalidOperationException(incomplete)))
            {
                if (_gaming()) throw new InvalidOperationException(incomplete);
                if (!records.TryAdd(record.Id, record)) ambiguous.Add(record.Id);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidOperationException(incomplete);
        }

        long remaining = OverlayScanBudget;
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var work = new Stack<(GameModDropInDependency Edge, bool Exit)>();
        foreach (var dependency in dependencies.Reverse()) work.Push((dependency, false));
        while (work.TryPop(out var item))
        {
            if (_gaming()) throw new InvalidOperationException(incomplete);
            var dependency = item.Edge;
            if (item.Exit)
            {
                visiting.Remove(dependency.ReceiptId);
                verified.Add(dependency.ReceiptId);
                continue;
            }

            if (string.Equals(dependentId, dependency.ReceiptId, StringComparison.OrdinalIgnoreCase) ||
                visiting.Contains(dependency.ReceiptId))
                throw new InvalidOperationException("A required PaRuX ZIP chain contains a circular dependency.");
            if (ambiguous.Contains(dependency.ReceiptId) || !records.TryGetValue(dependency.ReceiptId, out var required))
                throw new InvalidOperationException("A required PaRuX ZIP receipt is missing or ambiguous.");
            if (!SameDependencyPath(required.ModFolder, folder) ||
                !SameDependencyPath(required.GameExecutablePath, executable) ||
                !SameDependencyPath(required.InstalledFile, Path.Combine(folder, "parux-mod-" + required.Id + ".zip")) ||
                !string.Equals(required.InstalledSha256, dependency.InstalledSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(required.InstalledSha256, required.BundleSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A required PaRuX ZIP does not match the reviewed bytes, game, or mod folder.");
            // A shared prerequisite is read once within this gate, but every edge above
            // must independently agree on its expected digest and target.
            if (verified.Contains(dependency.ReceiptId)) continue;

            string recovery = ObserveArchiveState(required, ref remaining);
            if (recovery is not ("none" or "staged") ||
                TargetMayExist(RestoreStagePath(folder, required.Id)) ||
                ObserveInstalledState(required, recovery, ref remaining, out _) != "installed")
                throw new InvalidOperationException("A required PaRuX ZIP is not verified as installed or has unresolved recovery state.");

            visiting.Add(dependency.ReceiptId);
            work.Push((dependency, true));
            if (required.RequiredMods is { Length: > 0 } descendants)
                for (int i = descendants.Length - 1; i >= 0; i--)
                    work.Push((descendants[i], false));
        }
        if (_gaming()) throw new InvalidOperationException(incomplete);
    }

    private enum ReverseDependency { Clear, Blocked, Unknown }

    // Call under _gate. Observe only generated leaves in the selected receipt's exact
    // game/folder, and do not hash dependents: unknown bytes do not make an occupied ZIP safe.
    private ReverseDependency ObserveReverseDependency(Receipt prerequisite)
    {
        try
        {
            if (_gaming() || !IsCardLocalPath(_receiptRoot)) return ReverseDependency.Unknown;
            bool incomplete = false, blocked = false, selectedChanged = false;
            int selectedRecords = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Receipt other in ReadReceipts(_ => incomplete = true, () => incomplete = true))
            {
                if (_gaming()) return ReverseDependency.Unknown;
                if (!seen.Add(other.Id)) incomplete = true;
                if (string.Equals(other.Id, prerequisite.Id, StringComparison.OrdinalIgnoreCase))
                {
                    selectedRecords++;
                    selectedChanged |= !string.Equals(other.Id, prerequisite.Id, StringComparison.Ordinal) ||
                        !string.Equals(other.ModFolder, prerequisite.ModFolder, StringComparison.Ordinal) ||
                        !string.Equals(other.GameExecutablePath, prerequisite.GameExecutablePath, StringComparison.Ordinal) ||
                        !string.Equals(other.InstalledFile, prerequisite.InstalledFile, StringComparison.Ordinal) ||
                        !string.Equals(other.InstalledSha256, prerequisite.InstalledSha256, StringComparison.Ordinal);
                    continue;
                }
                var edge = other.RequiredMods?.FirstOrDefault(dependency => string.Equals(
                    dependency.ReceiptId, prerequisite.Id, StringComparison.OrdinalIgnoreCase));
                if (edge is null) continue;

                // Lexical identity checks only before admission to any filesystem probe.
                // A positively different exact game or mod folder cannot load this prerequisite.
                bool folderBound = TryCardCanonicalPath(other.ModFolder, out var folder) &&
                    TryCardCanonicalPath(prerequisite.ModFolder, out _);
                bool gameBound = TryCardCanonicalPath(other.GameExecutablePath, out var executable) &&
                    TryCardCanonicalPath(prerequisite.GameExecutablePath, out _);
                if ((folderBound && !SameDependencyPath(folder, prerequisite.ModFolder)) ||
                    (gameBound && !SameDependencyPath(executable, prerequisite.GameExecutablePath!)))
                    continue;
                if (!folderBound || !gameBound || !IsCardLocalPath(prerequisite.ModFolder) ||
                    !ManualGameLibrary.IsSafeDirectory(prerequisite.ModFolder) ||
                    !string.Equals(edge.InstalledSha256, prerequisite.InstalledSha256, StringComparison.OrdinalIgnoreCase))
                {
                    incomplete = true;
                    continue;
                }

                string target = Path.Combine(prerequisite.ModFolder, "parux-mod-" + other.Id + ".zip");
                if (!string.Equals(target, other.InstalledFile, PaRuXPathSafety.PathComparison))
                {
                    incomplete = true;
                    continue;
                }
                switch (ObserveEntry(target))
                {
                    case EntryObservation.File: blocked = true; break;
                    case EntryObservation.Unsafe: incomplete = true; break;
                }
            }
            if (_gaming() || selectedChanged || selectedRecords != 1) return ReverseDependency.Unknown;
            // A definite blocker remains a blocker despite a different unreadable receipt.
            if (blocked) return ReverseDependency.Blocked;
            return incomplete ? ReverseDependency.Unknown : ReverseDependency.Clear;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return ReverseDependency.Unknown; }
    }

    private void RequireNoInstalledDependents(Receipt prerequisite)
    {
        switch (ObserveReverseDependency(prerequisite))
        {
            case ReverseDependency.Blocked:
                throw new InvalidOperationException("An installed PaRuX ZIP requires this mod. Remove the dependent ZIP first.");
            case ReverseDependency.Unknown:
                throw new InvalidOperationException("PaRuX could not verify whether another ZIP requires this mod. No files were changed.");
        }
    }

    public GameModDropInReceiptDto Install(GameModDropInInstallRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.CompatibleZipLoaderConfirmed)
            throw new ArgumentException("Confirm that the game's mod loader accepts this exact standalone ZIP format.");
        RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
        string executable = RequireStoppedGame(request.GameExecutablePath);
        if (!ValidRequiredMods(request.RequiredMods))
            throw new ArgumentException("Declare at most four distinct reviewed PaRuX ZIP receipt IDs and installed SHA-256 values.");
        GameModDropInDependency[]? dependencies = request.RequiredMods is { Count: > 0 } declared
            ? declared.Select(dependency => new GameModDropInDependency(dependency.ReceiptId.ToLowerInvariant(),
                dependency.InstalledSha256.ToLowerInvariant())).ToArray()
            : null;
        lock (_gate)
        {
            string folder = ValidateModFolder(request.TargetModFolder);
            (byte[] bundle, Overlay overlay) = ReadReviewedOverlay(request.BundlePath, request.BundleSha256);
            RequireVerifiedDependencies(dependencies, folder, executable);
            EnsureReceiptRoot();
            if (Directory.EnumerateFiles(_receiptRoot, "parux-mod-*.json").Take(MaxReceipts + 1).Count() >= MaxReceipts)
                throw new InvalidOperationException("Too many active PaRuX mod installations.");
            switch (ScanOwnedOverlays(folder, overlay))
            {
                case OverlayScan.Duplicate:
                    throw new InvalidOperationException("A verified PaRuX mod already applies the same image to that asset in this folder.");
                case OverlayScan.Conflict:
                    throw new InvalidOperationException("A verified PaRuX mod already applies a different image to that asset in this folder. Review installed mods before trying again.");
                case OverlayScan.Unknown:
                    throw new InvalidOperationException("PaRuX could not verify all its recorded ZIP mods in this folder. Review installed mods before trying again.");
            }
            RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
            string id = Guid.NewGuid().ToString("N");
            string target = Path.Combine(folder, "parux-mod-" + id + ".zip");
            string receiptPath = ReceiptPath(id);
            string partial = Path.Combine(folder, "parux-mod-" + id + ".partial");
            var receipt = new Receipt(id, overlay.Title, folder, target,
                request.BundleSha256.ToLowerInvariant(), Sha(bundle), DateTime.UtcNow, executable, dependencies);
            // Durable receipt is written BEFORE touching the mod folder so a
            // crash leaves a visible, recoverable pending entry.
            byte[] journal = JsonSerializer.SerializeToUtf8Bytes(receipt);
            using (var record = new FileStream(receiptPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.WriteThrough))
            {
                record.Write(journal);
                record.Flush(flushToDisk: true);
            }
            try
            {
                using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 64 * 1024, FileOptions.WriteThrough))
                {
                    output.Write(bundle);
                    output.Flush(flushToDisk: true);
                }
                RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
                RequireStoppedGame(executable);
                ValidateModFolder(folder);
                if (!string.Equals(Sha(File.ReadAllBytes(partial)), receipt.InstalledSha256, StringComparison.Ordinal))
                    throw new InvalidDataException("Mod ZIP changed while copying.");
                // Recheck local dependency evidence after staging, then
                // keep the existing final process gate near publication.
                RequireVerifiedDependencies(dependencies, folder, executable);
                if (dependencies is not null) RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
                RequireStoppedGame(executable);
                File.Move(partial, target); // create-only: NEVER overwrites an existing file.
                return ToDto(receipt);
            }
            finally
            {
                // Never delete an unrelated file: only this newly generated
                // GUID partial in the previously verified directory.
                if (ManualGameLibrary.IsSafeDirectory(folder))
                {
                    try { if (File.Exists(partial) && (File.GetAttributes(partial) &
                        FileAttributes.ReparsePoint) == 0) File.Delete(partial); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }

    private static byte[] ReadArchiveBoundBytes(string path, string expected, int maxBytes)
    {
        byte[] bytes = ReadBoundedFile(path, maxBytes);
        if (!string.Equals(Sha(bytes), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Archive or installed ZIP bytes do not match the reviewed receipt; nothing was overwritten.");
        return bytes;
    }

    /// <summary>
    /// Stage a durable byte-identical backup outside the loader tree. This operation
    /// does not disable the mod: no game file is removed, renamed, or updated.
    /// </summary>
    public GameModDropInReceiptDto StageDisable(GameModDropInArchiveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Consent || !ValidId(request.ReceiptId) || !ValidSha(request.InstalledSha256))
            throw new ArgumentException("Choose a reviewed mod receipt and explicitly approve staging its exact backup.");
        RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
        lock (_gate)
        {
            Receipt receipt = ReadReceipts().SingleOrDefault(x => x.Id == request.ReceiptId)
                ?? throw new InvalidOperationException("The mod receipt is no longer available.");
            if (!string.Equals(request.InstalledSha256, receipt.InstalledSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected mod no longer matches the reviewed receipt.");
            string executable = RequireStoppedGame(receipt.GameExecutablePath);
            string target = RequireArchiveScope(receipt, executable);
            string archive = ArchivePath(receipt.Id);
            string pending = archive + ".partial";
            byte[] installed = ReadArchiveBoundBytes(target, receipt.InstalledSha256, MaxBundleBytes);
            long remainingExpanded = OverlayScanBudget;
            _ = ValidateBundle(installed, ref remainingExpanded);
            if (TargetMayExist(archive))
            {
                if (TargetMayExist(pending))
                    throw new InvalidOperationException("The archive store has competing staged backups; manual review is required.");
                _ = ReadArchiveBoundBytes(archive, receipt.InstalledSha256, MaxBundleBytes);
                return ToDto(receipt, archiveState: "staged");
            }

            RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
            RequireStoppedGame(executable);
            RequireArchiveScope(receipt, executable);
            if (!TargetMayExist(pending))
            {
                using var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 64 * 1024, FileOptions.WriteThrough);
                output.Write(installed);
                output.Flush(flushToDisk: true);
            }
            // Also admits recovery after a verified complete partial survived an
            // interruption. A mismatched partial is never removed or replaced.
            _ = ReadArchiveBoundBytes(pending, receipt.InstalledSha256, MaxBundleBytes);
            RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
            RequireStoppedGame(executable);
            RequireArchiveScope(receipt, executable);
            _ = ReadArchiveBoundBytes(target, receipt.InstalledSha256, MaxBundleBytes);
            File.Move(pending, archive); // Same-directory publication, create-only.
            _ = ReadArchiveBoundBytes(archive, receipt.InstalledSha256, MaxBundleBytes);
            return ToDto(receipt, archiveState: "staged");
        }
    }

    /// <summary>
    /// Read-only prerequisite evidence for a possible future handle-based detach.
    /// This method neither grants consent nor proves that the paths will stay
    /// unchanged after inspection. No detach action is registered.
    /// </summary>
    public GameModDropInDetachPreviewDto PreviewDetach(GameModDropInDetachPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidId(request.ReceiptId) || !ValidSha(request.InstalledSha256))
            throw new ArgumentException("Choose a reviewed mod receipt and its installed ZIP digest.");
        if (_gaming()) throw new InvalidOperationException("Detach review is unavailable during Gaming Mode.");
        lock (_gate)
        {
            Receipt receipt = ReadReceipts().SingleOrDefault(x => x.Id == request.ReceiptId)
                ?? throw new InvalidOperationException("The mod receipt is no longer available.");
            if (!string.Equals(request.InstalledSha256, receipt.InstalledSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected mod no longer matches the reviewed receipt.");
            string executable = RequireStoppedGame(receipt.GameExecutablePath);
            string target = RequireArchiveScope(receipt, executable);
            string archive = ArchivePath(receipt.Id);
            RequireFinalArchive(archive);
            _ = ReadArchiveBoundBytes(archive, receipt.InstalledSha256, MaxBundleBytes);
            byte[] installed = ReadArchiveBoundBytes(target, receipt.InstalledSha256, MaxBundleBytes);
            long budget = OverlayScanBudget;
            _ = ValidateBundle(installed, ref budget);
            var reverseDependency = ObserveReverseDependency(receipt);
            if (_gaming()) throw new InvalidOperationException("Detach review is unavailable during Gaming Mode.");
            RequireStoppedGame(executable);
            RequireArchiveScope(receipt, executable);
            RequireFinalArchive(archive);
            if (TargetMayExist(RestoreStagePath(receipt.ModFolder, receipt.Id)))
                throw new InvalidOperationException("A restore copy occupies the recorded recovery slot; manual review is required.");
            return new(receipt.Id, receipt.InstalledSha256, "verified-pair")
            {
                ReverseDependencyState = reverseDependency switch
                {
                    ReverseDependency.Clear => "clear",
                    ReverseDependency.Blocked => "blocked",
                    _ => "unknown"
                }
            };
        }
    }

    /// <summary>
    /// Restore the exact archived bytes for the reviewed receipt to an absent
    /// target. Do not remove or overwrite installed files, the archive, or the
    /// receipt. This does not disable a mod or start the game/loader.
    /// </summary>
    public GameModDropInReceiptDto RestoreBackup(GameModDropInRestoreRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Consent || !ValidId(request.ReceiptId) || !ValidSha(request.InstalledSha256))
            throw new ArgumentException("Choose a reviewed backup receipt and explicitly approve restoring its exact ZIP.");
        RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
        lock (_gate)
        {
            Receipt receipt = ReadReceipts().SingleOrDefault(item => item.Id == request.ReceiptId)
                ?? throw new InvalidOperationException("The selected recovery receipt is no longer available.");
            if (!string.Equals(request.InstalledSha256, receipt.InstalledSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(receipt.BundleSha256, receipt.InstalledSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected recovery receipt does not match the reviewed ZIP.");
            string executable = RequireStoppedGame(receipt.GameExecutablePath);
            string target = RequireArchiveScope(receipt, executable);
            string folder = Path.GetDirectoryName(target)!;
            string archive = ArchivePath(receipt.Id);
            string partial = RestoreStagePath(folder, receipt.Id);

            RequireAbsentRestoreTarget(target);
            RequireFinalArchive(archive);
            byte[] verified = ReadArchiveBoundBytes(archive, receipt.InstalledSha256, MaxBundleBytes);
            long remainingExpanded = OverlayScanBudget;
            Overlay overlay = ValidateBundle(verified, ref remainingExpanded);
            RequireClearRestoreConflicts(folder, overlay);
            RequireVerifiedDependencies(receipt.RequiredMods, folder, executable, receipt.Id);
            RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
            RequireStoppedGame(executable);
            RequireArchiveScope(receipt, executable);
            RequireAbsentRestoreTarget(target);

            if (!TargetMayExist(partial))
            {
                // A fixed receipt-owned staging slot caps interrupted copies.
                // Exclusive create protects any occupant; no cleanup deletes
                // a potentially changed file on failure.
                using var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 64 * 1024, FileOptions.WriteThrough);
                output.Write(verified);
                output.Flush(flushToDisk: true);
            }
            // An interrupted exact copy can be resumed with a fresh consent.
            // A mismatched or unsafe stage stays in place for manual review.
            _ = ReadArchiveBoundBytes(partial, receipt.InstalledSha256, MaxBundleBytes);
            RequireArchiveScope(receipt, executable);
            RequireClearRestoreConflicts(folder, overlay);
            RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
            RequireStoppedGame(executable);
            RequireArchiveScope(receipt, executable);
            RequireFinalArchive(archive);
            _ = ReadArchiveBoundBytes(archive, receipt.InstalledSha256, MaxBundleBytes);
            _ = ReadArchiveBoundBytes(partial, receipt.InstalledSha256, MaxBundleBytes);
            RequireVerifiedDependencies(receipt.RequiredMods, folder, executable, receipt.Id);
            RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
            if (receipt.RequiredMods is { Length: > 0 }) RequireStoppedGame(executable);
            RequireAbsentRestoreTarget(target);

            try
            {
                // Same-directory publication, no overwrite even if a target
                // appears after the last observation above.
                File.Move(partial, target, overwrite: false);
            }
            catch (IOException) when (TargetMayExist(target))
            {
                throw new InvalidOperationException("The recorded ZIP path became occupied. No files were overwritten.");
            }

            long remaining = OverlayScanBudget;
            var observed = ToDto(receipt, ObserveArchiveState(receipt, ref remaining));
            if (observed is not { State: "installed", ArchiveState: "staged" })
                throw new InvalidOperationException("Restore could not be verified after publication. Review the receipt and recovery files; nothing was overwritten.");
            return observed;
        }
    }

    private static void RequireAbsentRestoreTarget(string target)
    {
        if (ObserveEntry(target) != EntryObservation.Missing)
            throw new InvalidOperationException("The recorded ZIP path is occupied or unsafe. Restore will not overwrite it.");
    }

    private static void RequireFinalArchive(string archive)
    {
        if (ObserveEntry(archive) != EntryObservation.File || TargetMayExist(archive + ".partial"))
            throw new InvalidOperationException("A verified final recovery archive is required. Review any pending or unsafe copy.");
    }

    private void RequireClearRestoreConflicts(string folder, Overlay overlay)
    {
        switch (ScanWithoutCreatingReceiptDirectory(folder, overlay))
        {
            case OverlayScan.Duplicate:
            case OverlayScan.Conflict:
                throw new InvalidOperationException("A recorded ZIP already targets the same asset. Review installed mods before restoring.");
            case OverlayScan.Unknown:
                throw new InvalidOperationException("PaRuX could not verify the recorded ZIPs in this folder. Review installed mods before restoring.");
        }
    }

    private string ObserveArchiveState(Receipt receipt, ref long remaining)
    {
        string archive = ArchivePath(receipt.Id);
        string pending = archive + ".partial";
        bool finalExists = TargetMayExist(archive), pendingExists = TargetMayExist(pending);
        if (!finalExists && !pendingExists) return "none";
        if (finalExists && pendingExists) return "unverified";
        string path = finalExists ? archive : pending;
        try
        {
            if (!ArchiveIsOutsideLoaderTree(receipt.ModFolder, receipt.GameExecutablePath)) return "unverified";
            // Reserve the bounded read even when the file turns out to be corrupt.
            int budget = (int)Math.Min(remaining, MaxBundleBytes);
            var file = new FileInfo(path);
            if (file.LinkTarget is not null || !file.Exists || file.Length is < 1 || file.Length > budget)
                return "unverified";
            remaining -= file.Length;
            _ = ReadArchiveBoundBytes(path, receipt.InstalledSha256, (int)file.Length);
            return finalExists ? "staged" : "pending";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return "unverified"; }
    }

    private static bool HasAvailableGameExecutable(Receipt item)
    {
        // Reuse the mutation admission's exact-path validation, without
        // opening the game or asserting any live process state from inventory.
        try { _ = GameModProcessGuard.ValidateExecutable(item.GameExecutablePath); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }

    private static string ObserveInstalledState(Receipt item, string archiveState, ref long remaining,
        out bool gameBindingUnavailable)
    {
        gameBindingUnavailable = false;
        if (string.IsNullOrWhiteSpace(item.GameExecutablePath))
            return "unbound"; // Old receipt: never remove unknown ZIP without process identity.
        if (!ManualGameLibrary.IsSafeDirectory(item.ModFolder))
            return "unsafe";

        switch (ObserveEntry(item.InstalledFile))
        {
            case EntryObservation.Missing:
                // A receipt-only orphan can still be cleared without its EXE.
                if (archiveState != "staged") return "missing";
                gameBindingUnavailable = !HasAvailableGameExecutable(item);
                return gameBindingUnavailable ? "unverified" : "backup-only";
            case EntryObservation.Unsafe:
                return "unsafe";
        }

        try
        {
            long length = new FileInfo(item.InstalledFile).Length;
            if (length is < 1 or > MaxBundleBytes) return "unsafe";
            if (length > remaining) return "unverified";
            remaining -= length;
            // Bound the actual stream to the observed allowance; growth while
            // scanning must not bypass either the per-file or total budget.
            byte[] content = ReadBoundedFile(item.InstalledFile, (int)length);
            if (!string.Equals(Sha(content), item.InstalledSha256, StringComparison.OrdinalIgnoreCase))
                return "changed";
            gameBindingUnavailable = !HasAvailableGameExecutable(item);
            return gameBindingUnavailable ? "unverified" : "installed";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return "unsafe"; }
    }

    private static RestoreStageObservation ObserveRestoreStage(Receipt item, bool canResume, ref long remaining)
    {
        try
        {
            string path = RestoreStagePath(item.ModFolder, item.Id);
            EntryObservation observed = ObserveEntry(path);
            if (observed == EntryObservation.Missing) return RestoreStageObservation.Missing;
            if (observed != EntryObservation.File || !canResume) return RestoreStageObservation.Blocked;

            long length = new FileInfo(path).Length;
            if (length is < 1 or > MaxBundleBytes || length > remaining) return RestoreStageObservation.Blocked;
            remaining -= length;
            _ = ReadArchiveBoundBytes(path, item.InstalledSha256, (int)length);
            return RestoreStageObservation.Verified;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return RestoreStageObservation.Blocked; }
    }

    private static GameModDropInReceiptDto ToDto(Receipt item, string archiveState = "none")
    {
        long remaining = OverlayScanBudget;
        return ToDto(item, archiveState, ref remaining);
    }

    private static GameModDropInReceiptDto ToDto(Receipt item, string archiveState, ref long remaining)
    {
        string state = ObserveInstalledState(item, archiveState, ref remaining, out bool gameBindingUnavailable);
        var restoreStage = state is "installed" or "backup-only" or "missing"
            ? ObserveRestoreStage(item, canResume: state == "backup-only", ref remaining)
            : RestoreStageObservation.Missing;
        if (restoreStage == RestoreStageObservation.Blocked) state = "unverified";
        string advisory = state switch
        {
            "unverified" when restoreStage == RestoreStageObservation.Blocked =>
                "The pending restore slot is occupied, unsafe, or could not be verified against the recovery copy. " +
                "Preserve the receipt, pending file and any recovery copy for manual review.",
            "backup-only" when restoreStage == RestoreStageObservation.Verified =>
                "The installed ZIP is absent and a matching interrupted restore copy was verified. " +
                "PaRuX will only retry it after fresh confirmation that the game is fully closed.",
            "backup-only" => "The installed ZIP is absent; the verified recovery copy is preserved. " +
                "This is not a recorded disable operation. PaRuX will not restore it automatically.",
            "unsafe" => "The mod path or folder is unsafe, occupied, or unreadable. Review it manually; " +
                "PaRuX will not overwrite an unknown entry.",
            "unbound" => "This earlier receipt does not identify a game executable. " +
                "Review it manually; the receipt cannot authorize deletion of an installed ZIP.",
            "unverified" when gameBindingUnavailable => "The recorded game executable is unavailable or unsafe. " +
                "PaRuX will not remove, stage, or restore the ZIP while that path cannot be verified.",
            "changed" => "The installed bytes do not match the recorded ZIP. " +
                "Review the existing file; PaRuX will not overwrite or delete changed contents.",
            "unverified" => "The installed ZIP could not be verified within the inventory read budget. " +
                "Do not treat this entry as a confirmed match.",
            "missing" when archiveState != "none" => "The installed ZIP is absent and archive evidence is incomplete. " +
                "Preserve the receipt and recovery files for review.",
            "missing" => "The installed ZIP was not found. Only its orphaned receipt can be cleared.",
            _ when archiveState == "staged" => "The installed ZIP matches the receipt and a verified recovery copy is staged. " +
                "The backup did not change the installed file or disable the mod.",
            _ when archiveState == "pending" => "The installed ZIP matches the receipt. " +
                "A verified pending copy can be retried after confirming the game is fully closed.",
            _ when archiveState == "unverified" => "The installed ZIP matches the receipt, but recovery data is unverified. " +
                "Preserve the receipt and recovery files for review.",
            _ => "Opt-in standalone ZIP placed in a user-confirmed compatible offline mod directory. " +
                "The game may need restart or may reject this package. PaRuX checks only the selected executable's process state."
        };
        return new GameModDropInReceiptDto(item.Id, item.GameName, item.ModFolder,
            item.InstalledFile, item.BundleSha256, item.InstalledSha256,
            item.CreatedUtc, state, advisory, item.GameExecutablePath ?? "")
        { ArchiveState = archiveState, RequiredMods = item.RequiredMods };
    }

    private IEnumerable<Receipt> ReadReceipts(Action<string>? onInvalid = null, Action? onCapped = null,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(_receiptRoot))
        {
            if (onCapped != null) throw new InvalidDataException("The receipt inventory became unavailable.");
            yield break;
        }
        if (!ManualGameLibrary.IsSafeDirectory(_receiptRoot))
            throw new InvalidDataException("PaRuX mod receipt folder is unsafe.");
        int entries = 0, scanned = 0;
        IEnumerable<string> paths = onCapped == null
            ? Directory.EnumerateFiles(_receiptRoot, "parux-mod-*.json", SearchOption.TopDirectoryOnly).Take(MaxReceipts + 1)
            : Directory.EnumerateFileSystemEntries(_receiptRoot);
        foreach (string file in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (onCapped != null && ++entries > MaxReceipts * 4)
            {
                onCapped();
                yield break;
            }
            string name = Path.GetFileName(file);
            if (onCapped != null)
            {
                if (!name.StartsWith("parux-mod-", StringComparison.OrdinalIgnoreCase) ||
                    !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                if (++scanned > MaxReceipts)
                {
                    onCapped();
                    yield break;
                }
            }
            if (name.Length != "parux-mod-".Length + 32 + 5 ||
                !ValidId(name.Substring("parux-mod-".Length, 32)))
            {
                if (onCapped != null) onInvalid?.Invoke(string.Empty);
                continue;
            }
            string id = name.Substring("parux-mod-".Length, 32);
            Receipt? receipt = null;
            try
            {
                receipt = JsonSerializer.Deserialize<Receipt>(ReadBoundedFile(file, 16 * 1024));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                JsonException or InvalidDataException) { }
            if (receipt is null || !ValidId(receipt.Id) ||
                !string.Equals(ReceiptPath(receipt.Id), file, onCapped == null
                    ? StringComparison.OrdinalIgnoreCase : PaRuXPathSafety.PathComparison) ||
                !ValidSha(receipt.InstalledSha256) || !ValidSha(receipt.BundleSha256) ||
                !ValidRequiredMods(receipt.RequiredMods) ||
                receipt.ModFolder is not { Length: > 2 and <= 1024 } ||
                receipt.InstalledFile is not { Length: > 2 and <= 1200 } ||
                !Path.IsPathFullyQualified(receipt.ModFolder) ||
                !Path.IsPathFullyQualified(receipt.InstalledFile))
            {
                onInvalid?.Invoke(id);
                continue;
            }
            try
            {
                if (!string.Equals(receipt.InstalledFile,
                    Path.Combine(receipt.ModFolder, "parux-mod-" + receipt.Id + ".zip"),
                    StringComparison.OrdinalIgnoreCase))
                {
                    onInvalid?.Invoke(id);
                    continue;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                onInvalid?.Invoke(id);
                continue;
            }
            yield return receipt;
        }
    }

    public IReadOnlyList<GameModDropInReceiptDto> List()
    {
        // Inventory scanning is explicit but must never hash gigabytes of ZIPs
        // during foreground gaming or monopolise disk I/O for a large library.
        if (_gaming())
            throw new InvalidOperationException("Mod inventory hashing is disabled during Gaming Mode.");
        lock (_gate)
        {
            long remaining = OverlayScanBudget;
            long archiveRemaining = OverlayScanBudget;
            var list = new List<GameModDropInReceiptDto>();
            foreach (Receipt item in ReadReceipts().Take(MaxReceipts))
            {
                string archiveState = ObserveArchiveState(item, ref archiveRemaining);
                list.Add(ToDto(item, archiveState, ref remaining));
            }
            return list.OrderByDescending(x => x.CreatedUtc).ToArray();
        }
    }

    public bool Remove(GameModDropInRemoveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Consent || !ValidId(request.ReceiptId))
            throw new ArgumentException("Choose a valid mod installation and explicitly approve its removal.");
        RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
        lock (_gate)
        {
            Receipt? receipt = ReadReceipts().SingleOrDefault(x => x.Id == request.ReceiptId);
            if (receipt is null) return false;
            string archive = ArchivePath(receipt.Id);
            if (TargetMayExist(archive) || TargetMayExist(archive + ".partial") ||
                TargetMayExist(RestoreStagePath(receipt.ModFolder, receipt.Id)))
                throw new InvalidOperationException("This receipt has staged archival or restore state. Removing the receipt or any mod data would lose recovery evidence.");
            // An interrupted install, user-removed ZIP or uninstalled game
            // may leave only a PaRuX-owned receipt. Clearing that receipt
            // must remain possible even when the original game EXE is gone.
            // Do NOT touch any game folder or ZIP in this recovery path.
            EntryObservation observed = ObserveEntry(receipt.InstalledFile);
            if (observed == EntryObservation.Missing)
            {
                if (TargetMayExist(receipt.ModFolder) && !ManualGameLibrary.IsSafeDirectory(receipt.ModFolder))
                    throw new InvalidDataException("The mod directory is unsafe; the recovery receipt was retained.");
                RequireNoInstalledDependents(receipt);
                RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
                File.Delete(ReceiptPath(receipt.Id));
                return true;
            }
            if (observed == EntryObservation.Unsafe)
                throw new InvalidDataException("The installed ZIP path is occupied by an unsafe entry; manual review is required.");

            // Old/unbound receipts are still visible, but must NEVER confer
            // authority to delete a mod ZIP without a known game identity.
            string executable = RequireStoppedGame(receipt.GameExecutablePath);
            string folder = ValidateModFolder(receipt.ModFolder);
            string path = Path.Combine(folder, "parux-mod-" + receipt.Id + ".zip");
            if (!string.Equals(path, receipt.InstalledFile, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Installed mod target no longer matches the recovery receipt.");
            byte[] current = ReadBoundedFile(path, MaxBundleBytes);
            if (!string.Equals(Sha(current), receipt.InstalledSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Mod ZIP changed since PaRuX installed it; retained for manual review.");
            RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
            RequireStoppedGame(executable);
            ValidateModFolder(folder);
            RequireNoInstalledDependents(receipt);
            // Keep the existing final byte check downstream from the bounded
            // receipt scan; external actors can still race a path-based deletion.
            if (!string.Equals(Sha(ReadBoundedFile(path, MaxBundleBytes)), receipt.InstalledSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Mod ZIP changed; refusing to delete it.");
            RequireOffline(_gaming, request.OfflineGameClosedConfirmed);
            RequireStoppedGame(executable); // final gate after hashing and bounded dependency review
            File.Delete(path);
            File.Delete(ReceiptPath(receipt.Id));
            return true;
        }
    }
}
