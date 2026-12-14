namespace PaRuX.Contracts;

/// <summary>Only a local folder explicitly selected by the desktop owner. Never scans save folders automatically.</summary>
public sealed record GameSaveBackupRequest(string SourceFolder, string Label);

/// <summary>Asks for read-only save-folder hints for one game. The name is used as one folder name only; the Steam app id is digits only.</summary>
public sealed record GameSaveHintRequest(string GameName, string? SteamAppId = null);

/// <summary>An existing folder that probably holds the game's saves. Source is "documents", "saved-games", "appdata-local",
/// "appdata-roaming", "appdata-locallow", "known-title" or "steam-cloud". Files is capped (see FilesCapped). Nothing was read or changed.</summary>
public sealed record GameSaveHintDto(string Path, string Source, int Files, bool FilesCapped, DateTime? NewestWriteUtc);

/// <summary>Local PaRuX-owned archive; does not include the original source path.</summary>
public sealed record GameSaveBackupDto(string Id, string Label, int Files, long Bytes, DateTime CreatedUtc, string ArchiveSha256);

/// <summary>Validation of the manifest, archive checksum and every contained file hash.</summary>
public sealed record GameSaveVerificationDto(string Id, bool Valid, string Message, int VerifiedFiles);

/// <summary>Restore target chosen by the desktop owner. <paramref name="Confirm"/> must be true to write anything.</summary>
public sealed record GameSaveRestoreRequest(string TargetFolder, bool Confirm = false)
{
    public string? ReviewedFingerprint { get; init; }
}

/// <summary>One file of a restore preview. Action is "create", "overwrite" or "unchanged".</summary>
public sealed record GameSaveRestoreItemDto(string Name, long Bytes, string Action);

/// <summary>Dry run: nothing is written. Ok is false when the archive does not verify or the target is unsafe.</summary>
public sealed record GameSaveRestorePlanDto(string Id, bool Ok, string Message, IReadOnlyList<GameSaveRestoreItemDto> Items)
{
    /// <summary>Exact bounded review digest, returned only for a verified preview. It is not a write authorization.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewedFingerprint { get; init; }
}

/// <summary>Outcome of a confirmed restore. PreRestoreBackupId names the automatic backup of the target made first (null when the target held no files).</summary>
public sealed record GameSaveRestoreResultDto(string Id, bool Success, string Message, int FilesWritten, string? PreRestoreBackupId);

/// <summary>The folder (cloud-synced, NAS or USB) the save backups are mirrored to; empty when none is chosen.</summary>
public sealed record GameSaveSyncStatusDto(string Folder, bool Configured)
{
    /// <summary>The saved configuration could not be read or validated; this is not the same as disabled.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ConfigurationUnavailable { get; init; }
}

/// <summary>Choose the mirror folder; an empty path turns mirroring off.</summary>
public sealed record GameSaveSyncFolderRequest(string? Folder);

/// <summary>What one sync did: backups copied out, backups brought in, backups both sides already had, and anything skipped with the reason.</summary>
public sealed record GameSaveSyncResultDto(int Pushed, int Pulled, int AlreadyThere, IReadOnlyList<string> Problems)
{
    /// <summary>Additive: games whose backups diverged on this PC and in the mirror and were held back until the owner chooses. Older payloads omit it.</summary>
    public IReadOnlyList<string> Conflicts { get; init; } = Array.Empty<string>();

    /// <summary>Histories paused by contradictory manifests for the same backup ID. Normal conflict choices cannot release these.</summary>
    public IReadOnlyList<string> IdentityConflictLabels { get; init; } = Array.Empty<string>();
}

/// <summary>Metadata of one backup on one side of a conflict (never the files themselves).</summary>
public sealed record GameSaveSideDto(string Id, DateTime CreatedUtc, int Files, long Bytes);

/// <summary>
/// One game whose save history diverged: this PC and the mirror each have newer backups the other lacks. Neither side is
/// "right"; the owner compares the metadata and chooses. Decision is null until chosen.
/// </summary>
public sealed record GameSaveSyncConflictDto(
    string Label, GameSaveSideDto Local, GameSaveSideDto Mirror, int LocalOnlyCount, int MirrorOnlyCount, int CommonCount, string? Decision)
{
    /// <summary>The exact opaque review revision, absent on older Core versions.</summary>
    public string? ReviewRevision { get; init; }
}

/// <summary>A recorded choice. PreferredId is the backup marked as the current one (null for keep-both).</summary>
public sealed record GameSaveSyncDecisionDto(string Label, string Choice, string? PreferredId, DateTime DecidedUtc);

public sealed record GameSaveSyncConflictsDto(IReadOnlyList<GameSaveSyncConflictDto> Conflicts, IReadOnlyList<GameSaveSyncDecisionDto> Decisions)
{
    public IReadOnlyList<string> IdentityConflictLabels { get; init; } = Array.Empty<string>();
}

/// <summary>Choice for one game: "keep-local", "keep-mirror" or "keep-both". Every backup on both sides is kept either way.</summary>
public sealed record GameSaveConflictChoiceRequest(string Label, string Choice, string? ReviewRevision = null);

public static class GameSaveConflictChoices
{
    public const string KeepLocal = "keep-local";
    public const string KeepMirror = "keep-mirror";
    public const string KeepBoth = "keep-both";
    public static bool IsValid(string? choice) => choice is KeepLocal or KeepMirror or KeepBoth;
}
