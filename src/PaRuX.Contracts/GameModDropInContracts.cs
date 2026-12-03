namespace PaRuX.Contracts;

/// <summary>
/// Optional ZIP-drop-in adapter. The user has independently verified their
/// particular offline game accepts standalone ZIP mods in this exact directory.
/// This does not grant generic compatibility or run installers/scripts.
/// </summary>
public sealed record GameModDropInInstallRequest(
    string BundlePath, string BundleSha256, string TargetModFolder,
    bool CompatibleZipLoaderConfirmed, bool OfflineGameClosedConfirmed,
    string GameExecutablePath)
{
    /// <summary>Optional exact prerequisites explicitly selected by the desktop owner; no automatic resolution.</summary>
    public IReadOnlyList<GameModDropInDependency>? RequiredMods { get; init; }
}

/// <summary>An exact already-installed PaRuX ZIP declared by the desktop owner.</summary>
public sealed record GameModDropInDependency(string ReceiptId, string InstalledSha256);

/// <summary>Read-only observation of the exact reviewed export and target mod directory.</summary>
public sealed record GameModDropInPreviewRequest(
    string BundlePath, string BundleSha256, string TargetModFolder);

/// <summary>
/// Point-in-time evidence about PaRuX's own verified ZIP overlay receipts only:
/// clear, duplicate, conflict or unverified. It is not game/loader compatibility,
/// does not inspect third-party mods, and is not authorization to install.
/// </summary>
public sealed record GameModDropInPreviewDto(
    string BundleSha256, string TargetModFolder, string RelativeAssetPath, string State);

/// <summary>Explicit owner-only removal; it refuses changed files.</summary>
public sealed record GameModDropInRemoveRequest(
    string ReceiptId, bool Consent, bool OfflineGameClosedConfirmed);

/// <summary>Stage a byte-identical inactive backup; does not disable or remove the installed mod.</summary>
public sealed record GameModDropInArchiveRequest(
    string ReceiptId, string InstalledSha256, bool Consent, bool OfflineGameClosedConfirmed);

/// <summary>Requests a point-in-time check; never authorizes modification.</summary>
public sealed record GameModDropInDetachPreviewRequest(string ReceiptId, string InstalledSha256);

/// <summary>The installed ZIP and separate final backup were both verified. Not a detach capability or approval.</summary>
public sealed record GameModDropInDetachPreviewDto(string ReceiptId, string InstalledSha256, string State)
{
    /// <summary>Direct reverse dependency evidence: clear, blocked, or unknown. Missing from older Core means unknown.</summary>
    public string? ReverseDependencyState { get; init; }
}

/// <summary>Owner-confirmed create-only restoration of a verified archive to its absent recorded ZIP path.</summary>
public sealed record GameModDropInRestoreRequest(
    string ReceiptId, string InstalledSha256, bool Consent, bool OfflineGameClosedConfirmed);

public sealed record GameModDropInReceiptDto(
    string Id, string GameName, string ModFolder, string InstalledFile,
    string BundleSha256, string InstalledSha256, DateTime CreatedUtc,
    string State, string Advisory, string GameExecutablePath = "")
{
    /// <summary>Independent archival evidence: none, pending, staged or unverified.</summary>
    public string ArchiveState { get; init; } = "none";

    /// <summary>Owner-declared direct prerequisites; not a current dependency-health attestation.</summary>
    public IReadOnlyList<GameModDropInDependency>? RequiredMods { get; init; }
}
