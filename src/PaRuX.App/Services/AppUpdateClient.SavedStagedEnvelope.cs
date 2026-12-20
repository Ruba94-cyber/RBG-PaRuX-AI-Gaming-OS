using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal enum SavedStagedMsiState { Unconfirmed, OutsideCache, EnvelopeMissing, NotNewer, EnvelopeOnly, VerifiedPair }

internal sealed record SavedStagedMsiReview(SavedStagedMsiState State, string? Version = null);

public sealed partial class AppUpdateClient
{
    internal sealed record SelectedEnvelopeCacheSlot(string DataRoot, string Directory, string EnvelopeName, string PackageDigest, string EnvelopeDigest);

    /// <summary>A selected location is only an identity hint, not arbitrary read permission.
    /// No file or directory is opened until both leaf names and the whole fixed cache path match.</summary>
    internal static SelectedEnvelopeCacheSlot? GetSelectedEnvelopeCacheSlot(string dataRoot, string selection)
    {
        if (!Path.IsPathFullyQualified(dataRoot) || !Path.IsPathFullyQualified(selection) || selection.Length > 4096)
            return null;
        try
        {
            string? parent = Path.GetDirectoryName(selection);
            if (parent is null) return null;
            string packageDirectory = Path.GetFileName(parent), envelope = Path.GetFileName(selection);
            const string packagePrefix = "sha256-", envelopePrefix = "envelope-", extension = ".json";
            if (!packageDirectory.StartsWith(packagePrefix, StringComparison.Ordinal)
                || !envelope.StartsWith(envelopePrefix, StringComparison.Ordinal)
                || !envelope.EndsWith(extension, StringComparison.Ordinal)) return null;
            string packageDigest = packageDirectory[packagePrefix.Length..];
            string envelopeDigest = envelope[envelopePrefix.Length..^extension.Length];
            if (!IsCanonicalDigest(packageDigest) || !IsCanonicalDigest(envelopeDigest)) return null;
            string root = Path.GetFullPath(dataRoot);
            string directory = Path.Combine(root, "updates", "app", packageDirectory);
            string expected = Path.Combine(directory, envelope);
            return string.Equals(expected, selection, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? new(root, directory, envelope, packageDigest, envelopeDigest) : null;
        }
        catch (Exception ex) when (IsCacheObservationFailure(ex)) { return null; }

        static bool IsCanonicalDigest(string digest) => digest.Length == 64
            && System.Linq.Enumerable.All(digest, c => char.IsAsciiHexDigit(c) && !char.IsAsciiLetterUpper(c));
    }

    internal static bool CanReviewSavedStagedEnvelope => OperatingSystem.IsWindows()
        && PackageIdentity.AllowsInAppSelfUpdate && !CorporateMode.IsActive
        && AppUpdateInstallBoundary.StandardPortableClosedMessage(AppContext.BaseDirectory) is null;

    internal async Task<SavedStagedMsiReview> CheckSelectedSavedStagedEnvelopeAsync(string selected, string dataRoot,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool CurrentScope() => CanReviewSavedStagedEnvelope
            && string.Equals(dataRoot, PaRuXDataRoot.ReadResolvedPath(), StringComparison.Ordinal);
        if (!CurrentScope()) return new(SavedStagedMsiState.Unconfirmed);
        var slot = GetSelectedEnvelopeCacheSlot(dataRoot, selected);
        if (slot is null) return new(SavedStagedMsiState.OutsideCache);

        try
        {
            if (CorporateModelImportPolicy.GetApprovedLocalPath(dataRoot) is null
                || new DriveInfo(Path.GetPathRoot(dataRoot)!).DriveType != DriveType.Fixed
                || !CurrentScope()) return new(SavedStagedMsiState.Unconfirmed);
            using var held = LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(slot.Directory, ct);
            if (held is null)
            {
                using var observedAgain = LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(slot.Directory, ct);
                ct.ThrowIfCancellationRequested();
                return new(observedAgain is null && CurrentScope()
                    ? SavedStagedMsiState.EnvelopeMissing : SavedStagedMsiState.Unconfirmed);
            }
            return await ObserveSelectedHeldEnvelopeAsync(slot, CurrentVersion, held.TryOpenLeaf,
                content => SignedAppUpdateVerifier.Verify(content, ReleaseTrustAnchor.PublicKeyPem),
                CurrentScope, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCacheObservationFailure(ex)) { return new(SavedStagedMsiState.Unconfirmed); }
    }

    /// <summary>Exact held-cache observation. The production caller supplies the existing release verifier,
    /// not a user-selected key, trust setting, or a network source.</summary>
    internal static async Task<SavedStagedMsiReview> ObserveSelectedHeldEnvelopeAsync(SelectedEnvelopeCacheSlot slot,
        string installedVersion, Func<string, CancellationToken, FileStream?> openOptionalLeaf,
        Func<string, SignedAppUpdateVerification> verifySignature, Func<bool> scopeCurrent, CancellationToken ct)
    {
        static SavedStagedMsiReview Unconfirmed() => new(SavedStagedMsiState.Unconfirmed);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!scopeCurrent()) return Unconfirmed();
            await using var envelope = openOptionalLeaf(slot.EnvelopeName, ct);
            if (envelope is null)
            {
                await using var observedAgain = openOptionalLeaf(slot.EnvelopeName, ct);
                ct.ThrowIfCancellationRequested();
                return observedAgain is null && scopeCurrent() ? new(SavedStagedMsiState.EnvelopeMissing) : Unconfirmed();
            }

            long length = envelope.Length;
            if (length is < 1 or > SignedAppUpdateVerifier.MaximumEnvelopeBytes) return Unconfirmed();
            var bytes = new byte[(int)length];
            await envelope.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!scopeCurrent() || envelope.ReadByte() != -1
                || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), slot.EnvelopeDigest, StringComparison.Ordinal))
                return Unconfirmed();

            string content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            var verified = verifySignature(content);
            if (!verified.Valid || verified.Manifest is not { } signed
                || !string.Equals(signed.PackageSha256, slot.PackageDigest, StringComparison.Ordinal)
                || !SignedAppUpdateVerifier.TryNormalizeMsiVersion(signed.Version, out string? version)
                || version != signed.Version || !scopeCurrent()) return Unconfirmed();
            ct.ThrowIfCancellationRequested();

            if (ReadStableMsiVersionTag(installedVersion) is not { } installed || installed != installedVersion
                || !Version.TryParse(installed, out var installedRelease) || !Version.TryParse(version, out var selectedRelease))
                return Unconfirmed();
            if (selectedRelease <= installedRelease)
                return scopeCurrent() ? new(SavedStagedMsiState.NotNewer, version) : Unconfirmed();

            // Keep the original signed envelope handle open through the matching
            // MSI read. These two fixed leaves, not a sibling or a fresh selection,
            // are the entire read set. No handoff/download is offered here.
            string packagePath = ManagedMsiCachePath(slot.DataRoot, signed);
            if (!string.Equals(Path.GetDirectoryName(packagePath), slot.Directory, StringComparison.Ordinal)
                || !scopeCurrent()) return Unconfirmed();
            string packageName = Path.GetFileName(packagePath);
            await using var package = openOptionalLeaf(packageName, ct);
            if (package is not null)
                await MsiAppUpdatePackage.VerifyHeldPackageAsync(package, signed, ct).ConfigureAwait(false);
            else
            {
                await using var appeared = openOptionalLeaf(packageName, ct);
                if (appeared is not null) return Unconfirmed();
            }
            ct.ThrowIfCancellationRequested();
            return !scopeCurrent() ? Unconfirmed() : new(package is null
                ? SavedStagedMsiState.EnvelopeOnly : SavedStagedMsiState.VerifiedPair, version);
        }
        catch (Exception ex) when (IsCacheObservationFailure(ex)) { return Unconfirmed(); }
    }
}
