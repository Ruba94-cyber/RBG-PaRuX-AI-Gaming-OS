namespace PaRuX.Contracts;

// Wire shapes for "Advanced Game Management": folder import and the emulator manager.
// They mirror the Core's results by property name so the desktop client does not reference Core types.

public sealed record GameFolderInspectRequest(string Folder);

public sealed record ExecutableCandidateDto(string RelativePath, long SizeBytes, int Score, string Reason);

public sealed record GameFolderInspectionDto(
    string FolderPath, string SuggestedTitle, List<ExecutableCandidateDto> Candidates, bool Truncated, string? Error);

/// <summary>Emulator display request. Default honors the emulator's own saved configuration.</summary>
public static class EmulatorLaunchModes
{
    public const string Default = "default";
    public const string Fullscreen = "fullscreen";
    public const string Windowed = "windowed";
}

/// <summary>Shared, conservative capability predicate for optional PCSX2 Qt Big Picture.</summary>
public static class EmulatorControllerUiPolicy
{
    public static bool SupportsPcsx2BigPicture(string? emulatorId, string? executablePath) =>
        string.Equals(emulatorId, "pcsx2", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(executablePath), "pcsx2-qt.exe", StringComparison.OrdinalIgnoreCase);
}

public sealed record EmulatorDescriptorDto(
    string Id, string Name, string Platform, List<string> Extensions, bool RequiresCore, string TemplateStatus,
    bool FullscreenSupported, bool WindowedSupported = false);

public sealed record DetectedEmulatorDto(string EmulatorId, string ExecutablePath);

public sealed record EmulatorListDto(List<EmulatorDescriptorDto> Emulators, List<DetectedEmulatorDto> Detected);

public sealed record EmulatorAlternateChoiceDto(string EmulatorId, string ExecutablePath);

public sealed record EmulatorAlternateSelectionDto(EmulatorAlternateChoiceDto? Alternate);

public sealed record EmulatorAlternateLaunchDto(string EmulatorId, string ExecutablePath, string? DisplayId);

public sealed record EmulatorSaveFolderDto(string? Folder);

public sealed record SetEmulatorSaveFolderDto(string Folder, bool Confirm);

public sealed record CreateEmulatorSaveFolderBackupDto(string Folder, bool Confirm);

public sealed record EmulatorSaveBackupPageDto(List<GameSaveBackupDto> Backups, string? NextAfter, int ExcludedCount);

public sealed record PreviewEmulatorSaveRestoreDto(string Folder, string ArchiveSha256);

/// <summary>Filters the displayed options; Core independently validates the file, emulator and owner.</summary>
public static class EmulatorAlternateUiPolicy
{
    public static EmulatorAlternateChoiceDto[] DetectedCandidates(ManualGameDto game, EmulatorListDto catalog)
    {
        var primary = catalog.Emulators.FirstOrDefault(item => Same(item.Id, game.EmulatorId));
        string extension = Path.GetExtension(game.GameFilePath);
        if (primary is null || string.IsNullOrEmpty(primary.Platform) || string.IsNullOrEmpty(extension))
            return [];
        var compatible = new HashSet<string>(catalog.Emulators.Where(item =>
                !item.RequiresCore && Same(item.Platform, primary.Platform) &&
                item.Extensions.Any(itemExtension => Same(itemExtension, extension)))
            .Select(item => item.Id), StringComparer.OrdinalIgnoreCase);
        return catalog.Detected.Where(item => compatible.Contains(item.EmulatorId) &&
                !string.IsNullOrWhiteSpace(item.ExecutablePath) && !Same(item.ExecutablePath, game.ExecutablePath))
            .DistinctBy(item => item.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .Take(25).Select(item => new EmulatorAlternateChoiceDto(item.EmulatorId, item.ExecutablePath)).ToArray();
    }

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

public sealed record EmulatorScanRequestDto(string EmulatorId, string Folder);

public sealed record EmulatedGameDto(string Path, string Title, long SizeBytes);

public sealed record EmulatorScanDto(List<EmulatedGameDto> Games, bool Truncated, string? Error);

public sealed record EmulatorImportRequestDto(
    string EmulatorId, string ExecutablePath, List<string> GamePaths, bool Fullscreen, string? ExtraArguments,
    string? CorePath, string? LaunchMode = null, string? InputProfile = null,
    bool Pcsx2BigPicture = false);

public sealed record EmulatorImportResultDto(int Added, int Skipped, List<string> Problems);
