using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Linq;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Emulators;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>A local list of user-entered games. Entries are never executed or scanned here.</summary>
public sealed class ManualGameLibrary
{
    private sealed record LibraryFile(int Version, List<ManualGameDto> Games,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Dictionary<string, EmulatorAlternateChoice>? AlternateEmulators = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Dictionary<string, string>? EmulatorSaveFolders = null);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _path;

    internal static string DefaultPath => Path.Combine(PaRuXDataRoot.Path, "server", "manual-games.json");
    public ManualGameLibrary() : this(DefaultPath) { }
    public ManualGameLibrary(string path) => _path = Path.GetFullPath(path);

    private static readonly HashSet<string> ControllerLibraryExtensions = new(StringComparer.OrdinalIgnoreCase) { ".json" };

    internal bool IsOrdinaryControllerLibrary() =>
        GamingLocalFileSafetyPolicy.IsSafeRegularFile(_path, ControllerLibraryExtensions);

    public IReadOnlyList<ManualGameDto> List()
    {
        lock (_gate) return Read().Games.ToArray();
    }

    /// <summary>
    /// Admission lease for the exact manual native entry while Core compares the HDR
    /// preference and persists its single field. Lock ordering is library then profile.
    /// The callback must do only local profile work, never call back into the library.
    /// </summary>
    internal TResult? WithNativeGameForHdrEdit<TResult>(string id, Func<ManualGameDto, TResult> edit)
        where TResult : class
    {
        if (!ManualGameHdrPreferencePolicy.ValidManualGameKey(id)) return null;
        lock (_gate)
        {
            using var lease = AcquireWriteLease();
            var matches = Read().Games.Where(game => string.Equals(game.Id, id, StringComparison.Ordinal)).Take(2).ToArray();
            return matches.Length == 1 && ManualGameHdrPreferencePolicy.CanEdit(matches[0]) ? edit(matches[0]) : null;
        }
    }

    // This reuses the saved native Playnite path matcher, not a discovery scan.
    // Write lock order mirrors the reviewed HDR route: library then profile store.
    internal TResult? WithUniqueControllerFeelGame<TResult>(string id,
        bool editing, Func<ManualGameDto, string, TResult> action) where TResult : class
    {
        if (!ManualGameHdrPreferencePolicy.ValidManualGameKey(id)) return null;
        lock (_gate)
        {
            if (!IsOrdinaryControllerLibrary()) return null;
            using var lease = editing ? AcquireWriteLease() : null;
            if (!IsOrdinaryControllerLibrary()) return null;

            var games = Read().Games;
            var matches = games.Where(game => string.Equals(game.Id, id, StringComparison.Ordinal)).Take(2).ToArray();
            if (matches is not [var selected]
                || Playnite.PlaynitePadSessionTarget.Resolve(selected.ExecutablePath, games) != selected)
                return null;
            string key = ManualGameSessionService.SessionTitleKey(selected);
            if (GameControllerProfileStore.ValidateKey(key) is not null ||
                games.Count(game => ManualGameSessionService.SessionTitleKey(game) == key) != 1)
                return null;
            return IsOrdinaryControllerLibrary() ? action(selected, key) : null;
        }
    }

    public ManualGameDto Add(AddManualGameRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string kind = string.IsNullOrWhiteSpace(request.Kind) ? ManualEntryKinds.Game : request.Kind.Trim().ToLowerInvariant();
        if (!ManualEntryKinds.IsValid(kind))
            throw new ArgumentException("The entry type must be 'game' or 'application'.");
        var v = ValidateFields(request.Name, request.ExecutablePath, request.Arguments, request.WorkingDirectory,
            request.Platform, request.EmulatorId);
        // Only newly imported emulator titles carry optional typed game-file
        // metadata. Legacy library entries stay readable without migration.
        string gameFilePath = request.GameFilePath?.Trim() ?? "";
        if (gameFilePath.Length > 0 &&
            !ManualGameSessionService.IsSafeEmulatorGameFile(v.EmulatorId, gameFilePath))
            throw new ArgumentException("The emulator game file must be a supported regular local file.");
        lock (_gate)
        {
            // Prevent lost updates across independent PaRuX Core instances.
            using FileStream lease = AcquireWriteLease();
            LibraryFile file = Read();
            List<ManualGameDto> games = file.Games;
            if (games.Count >= 10000) throw new InvalidOperationException("Library limit reached.");
            if (IsDuplicate(games, null, v.Path, v.Arguments, kind, v.WorkingDirectory))
                throw new InvalidOperationException("This executable and launch configuration are already in the library.");
            var game = new ManualGameDto(Guid.NewGuid().ToString("N"), v.Name, v.Path, v.Arguments, v.WorkingDirectory, kind, v.Platform, v.EmulatorId, gameFilePath);
            games.Add(game);
            Write(file);
            return game;
        }
    }

    /// <summary>
    /// Edits name, executable, arguments, working directory, emulator and platform of a saved entry using the
    /// exact validation of <see cref="Add"/>. The id, kind and imported game file are kept; nothing on disk
    /// other than the library file is touched.
    /// </summary>
    /// <returns>The updated entry, or null when the id does not exist.</returns>
    /// <exception cref="ArgumentException">Invalid input (nothing is changed).</exception>
    /// <exception cref="InvalidOperationException">The new launch configuration duplicates another entry.</exception>
    public ManualGameDto? Update(string id, UpdateManualGameRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(id) || id.Length > 100)
            throw new ArgumentException("Invalid entry id.");
        var v = ValidateFields(request.Name, request.ExecutablePath, request.Arguments, request.WorkingDirectory,
            request.Platform, request.EmulatorId);
        lock (_gate)
        {
            using FileStream lease = AcquireWriteLease();
            LibraryFile file = Read();
            List<ManualGameDto> games = file.Games;
            int index = games.FindIndex(g => string.Equals(g.Id, id, StringComparison.Ordinal));
            if (index < 0) return null;
            ManualGameDto current = games[index];
            string kind = string.IsNullOrWhiteSpace(current.Kind) ? ManualEntryKinds.Game : current.Kind;
            // An imported emulator game file must still belong to the (possibly changed) emulator.
            string gameFile = current.GameFilePath ?? "";
            if (gameFile.Length > 0 && !ManualGameSessionService.IsSafeEmulatorGameFile(v.EmulatorId, gameFile))
                throw new ArgumentException("The imported game file does not match the chosen emulator.");
            if (IsDuplicate(games, id, v.Path, v.Arguments, kind, v.WorkingDirectory))
                throw new InvalidOperationException("This executable and launch configuration are already in the library.");
            var updated = new ManualGameDto(current.Id, v.Name, v.Path, v.Arguments, v.WorkingDirectory, kind, v.Platform, v.EmulatorId, gameFile);
            games[index] = updated;
            Write(file);
            return updated;
        }
    }

    private sealed record ValidatedFields(string Name, string Path, string Arguments, string WorkingDirectory, string Platform, string EmulatorId);

    private static ValidatedFields ValidateFields(string? rawName, string? rawPath, string? rawArguments,
        string? rawWorkingDirectory, string? rawPlatform, string? rawEmulatorId)
    {
        string name = rawName?.Trim() ?? "";
        string path = rawPath?.Trim() ?? "";
        if (name.Length is < 1 or > 200 || path.Length is < 1 or > 1024 ||
            !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Enter a name and an absolute local executable path.");
        path = Path.GetFullPath(path);
        string arguments = rawArguments?.Trim() ?? "";
        string workingDirectory = rawWorkingDirectory?.Trim() ?? "";
        string platform = rawPlatform?.Trim() ?? "";
        string emulatorId = rawEmulatorId?.Trim().ToLowerInvariant() ?? "";
        if (platform.Length > 80 || platform.Any(char.IsControl))
            throw new ArgumentException("The platform name is too long or invalid.");
        if (emulatorId.Length > 0 && Emulators.EmulatorRegistry.Find(emulatorId) is null)
            throw new ArgumentException("Unknown emulator.");
        if (!ValidArguments(arguments))
            throw new ArgumentException("Arguments must be at most 1024 characters without control characters.");
        if (workingDirectory.Length > 0)
        {
            if (workingDirectory.Length > 1024 || !Path.IsPathFullyQualified(workingDirectory) ||
                workingDirectory.StartsWith("\\\\", StringComparison.Ordinal))
                throw new ArgumentException("The working directory must be an absolute local folder.");
            workingDirectory = Path.GetFullPath(workingDirectory);
            if (!IsSafeDirectory(workingDirectory))
                throw new ArgumentException("The working directory does not exist or is a linked folder.");
        }
        return new ValidatedFields(name, path, arguments, workingDirectory, platform, emulatorId);
    }

    // A launch identity includes the effective working directory and entry kind:
    // a portable game may legitimately use the same binary/args from different
    // isolated game directories, or offer distinct application/game entries.
    // Treat an omitted working directory as the executable's folder for compatibility.
    private static bool IsDuplicate(List<ManualGameDto> games, string? ignoreId, string path, string arguments, string kind, string workingDirectory)
    {
        string effectiveFolder = workingDirectory.Length == 0 ? Path.GetDirectoryName(path)! : workingDirectory;
        return games.Any(g => !string.Equals(g.Id, ignoreId, StringComparison.Ordinal) &&
                           string.Equals(g.ExecutablePath, path, StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(g.Arguments ?? "", arguments, StringComparison.Ordinal) &&
                           string.Equals(string.IsNullOrWhiteSpace(g.Kind) ? ManualEntryKinds.Game : g.Kind, kind, StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(string.IsNullOrWhiteSpace(g.WorkingDirectory)
                               ? Path.GetDirectoryName(g.ExecutablePath)
                               : g.WorkingDirectory,
                               effectiveFolder, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool ValidArguments(string arguments) =>
        arguments.Length <= 1024 && !arguments.Any(char.IsControl);

    /// <summary>An existing local folder with no linked (junction/symlink) component.</summary>
    internal static bool IsSafeDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            for (string? dir = Path.GetFullPath(path); dir != null; dir = Path.GetDirectoryName(dir))
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Removes only the library entry. The executable, game files and folders are never touched.</summary>
    public bool Remove(string id)
    {
        lock (_gate)
        {
            using FileStream lease = AcquireWriteLease();
            LibraryFile file = Read();
            List<ManualGameDto> games = file.Games;
            int index = games.FindIndex(g => string.Equals(g.Id, id, StringComparison.Ordinal));
            if (index < 0) return false;
            games.RemoveAt(index);
            file.AlternateEmulators?.Remove(id);
            file.EmulatorSaveFolders?.Remove(id);
            Write(file);
            return true;
        }
    }

    internal (bool Found, EmulatorAlternateChoice? Choice) GetAlternateEmulator(string id)
    {
        ValidateId(id);
        lock (_gate)
        {
            LibraryFile file = Read();
            if (!file.Games.Any(game => string.Equals(game.Id, id, StringComparison.Ordinal))) return (false, null);
            return (true, file.AlternateEmulators?.GetValueOrDefault(id));
        }
    }

    internal bool SetAlternateEmulator(string id, EmulatorAlternateChoice? choice, Func<bool>? gamingActive = null)
    {
        ValidateId(id);
        RequireAvailable();
        lock (_gate)
        {
            RequireAvailable();
            using FileStream lease = AcquireWriteLease();
            RequireAvailable();
            LibraryFile file = Read();
            ManualGameDto? game = file.Games.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
            if (game is null) return false;

            if (choice is null)
            {
                if (file.AlternateEmulators?.Remove(id) == true)
                {
                    RequireAvailable();
                    Write(file.AlternateEmulators.Count == 0 ? file with { AlternateEmulators = null } : file);
                }
                return true;
            }

            var admitted = EmulatorAlternateAdmission.Resolve(game, choice);
            if (admitted.Choice is null) throw new ArgumentException(admitted.Error);
            var alternatives = file.AlternateEmulators ?? new Dictionary<string, EmulatorAlternateChoice>(StringComparer.Ordinal);
            if (alternatives.GetValueOrDefault(id) == admitted.Choice) return true;
            alternatives[id] = admitted.Choice;
            RequireAvailable();
            Write(file with { AlternateEmulators = alternatives });
            return true;
        }

        void RequireAvailable()
        {
            if (gamingActive?.Invoke() == true)
                throw new InvalidOperationException("Alternate emulator settings cannot be changed while Gaming.");
        }
    }

    internal (ManualGameDto? Game, string? Error) ResolveAlternateEmulatorLaunch(
        string id, EmulatorAlternateChoice? reviewed = null)
    {
        ValidateId(id);
        lock (_gate)
        {
            LibraryFile file = Read();
            ManualGameDto? game = file.Games.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
            if (game is null || file.AlternateEmulators?.GetValueOrDefault(id) is not { } choice)
                return (null, "No alternate emulator is saved for this game. The default was not launched.");
            // Compare the canonical choice inside the same locked snapshot as
            // the game and plan. Request metadata is never used as a path.
            if (reviewed is not null && reviewed != choice)
                return (null, "The saved alternate changed since review. Review it again; nothing was launched.");
            var admitted = EmulatorAlternateAdmission.Resolve(game, choice);
            return (admitted.Launch, admitted.Error);
        }
    }

    private static bool IsImportedEmulatorGame(ManualGameDto game, string id) =>
        string.Equals(game.Id, id, StringComparison.Ordinal) && game.Kind == ManualEntryKinds.Game &&
        !string.IsNullOrWhiteSpace(game.GameFilePath) && EmulatorRegistry.Find(game.EmulatorId) is not null;

    internal (bool Found, string? Folder) GetEmulatorSaveFolder(string id)
    {
        ValidateId(id);
        lock (_gate)
        {
            LibraryFile file = Read();
            if (!file.Games.Any(game => IsImportedEmulatorGame(game, id))) return (false, null);
            // Inventory returns the explicit selection, not an assertion that
            // the folder still exists, is unchanged, or has been backed up.
            return (true, file.EmulatorSaveFolders?.GetValueOrDefault(id));
        }
    }

    internal (string Folder, string Label)? AdmitEmulatorSaveBackup(string id, string reviewedFolder)
    {
        ValidateId(id);
        lock (_gate)
        {
            LibraryFile file = Read();
            var game = file.Games.SingleOrDefault(game => IsImportedEmulatorGame(game, id));
            if (game is null) return null;
            // Bind to the exact persisted path shown to the owner. Never copy
            // from a request-provided path, infer a provider location, or scan here.
            var folder = file.EmulatorSaveFolders?.GetValueOrDefault(id);
            if (folder is null || !string.Equals(folder, reviewedFolder, StringComparison.Ordinal))
                throw new InvalidOperationException("The selected save folder changed. Review it again before backing up.");
            string label = string.Concat(game.Name.Where(c => !char.IsControl(c)).Take(100)).Trim();
            return (folder, label.Length == 0 ? "Emulator save" : label);
        }
    }

    internal bool SetEmulatorSaveFolder(string id, string? folder, GameSaveBackupService backup)
    {
        ValidateId(id);
        ArgumentNullException.ThrowIfNull(backup);
        RequireIdle();
        lock (_gate)
        {
            RequireIdle();
            using FileStream lease = AcquireWriteLease();
            RequireIdle();
            LibraryFile file = Read();
            if (!file.Games.Any(game => IsImportedEmulatorGame(game, id))) return false;
            if (folder is null)
            {
                if (file.EmulatorSaveFolders is { } existing && existing.Remove(id))
                {
                    RequireIdle();
                    Write(existing.Count == 0 ? file with { EmulatorSaveFolders = null } : file);
                }
                return true;
            }

            // Do not guess provider paths or scan content. Reuse the same
            // local-volume/ancestor rules as an explicit save restore.
            string normalized = backup.ValidateEmulatorSaveFolder(folder);
            var registered = file.EmulatorSaveFolders ?? new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.Equals(registered.GetValueOrDefault(id), normalized, StringComparison.Ordinal)) return true;
            registered[id] = normalized;
            RequireIdle();
            Write(file with { EmulatorSaveFolders = registered });
            return true;
        }

        void RequireIdle()
        {
            if (backup.IsGamingForSaveFolderSelection())
                throw new InvalidOperationException("The selected emulator save folder cannot change while Gaming.");
        }
    }

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 100)
            throw new ArgumentException("Invalid entry id.");
    }

    /// <summary>
    /// Cross-process lease around the read-modify-replace transaction. Keep the tiny
    /// .lock file: deleting it during another writer's wait could split the lock identity.
    /// The OS releases the handle automatically on process termination.
    /// </summary>
    private FileStream AcquireWriteLease()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string lockPath = _path + ".lock";
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                Thread.Sleep(30); // bounded contention; never a global or infinite wait
            }
        }
    }

    private LibraryFile Read()
    {
        // File.Exists also returns false for unsupported or inaccessible paths.
        // An unreadable library must not become an empty snapshot (or be replaced
        // by a caller that assumes it is creating the first entry).
        string json;
        try { json = File.ReadAllText(_path); }
        catch (FileNotFoundException) { return new LibraryFile(1, []); }
        catch (DirectoryNotFoundException) { return new LibraryFile(1, []); }
        LibraryFile? file = JsonSerializer.Deserialize<LibraryFile>(json, JsonOptions);
        if (file is null || file.Version != 1 || file.Games is null || file.Games.Count > 10000 ||
            file.AlternateEmulators?.Count > file.Games.Count ||
            file.EmulatorSaveFolders?.Count > file.Games.Count ||
            file.Games.Any(g => g is null || string.IsNullOrWhiteSpace(g.Id) || string.IsNullOrWhiteSpace(g.Name) || string.IsNullOrWhiteSpace(g.ExecutablePath)))
            throw new InvalidDataException("Manual game library has an unsupported or invalid format.");
        return file;
    }

    private void Write(LibraryFile file)
    {
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, ".manual-games-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, file, JsonOptions);
                stream.Flush(true);
            }
            File.Move(temp, _path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
