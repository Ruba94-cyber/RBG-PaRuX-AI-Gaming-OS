using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services
{
    /// <summary>
    /// GitHub-first PaRuX application update client. Release discovery is informational unless the
    /// release contains BOTH the exact versioned MSI and detached signed update envelope, this
    /// build contains the corresponding public trust anchor, and Desktop/Update Helper are inside
    /// the protected official Program Files installation. Downloaded bytes are size/SHA-256
    /// verified against the signed manifest before Update Manager may invoke the elevated helper.
    ///
    /// A private GitHub repository cannot be distinguished from a missing repository by treating an
    /// unauthenticated 404 as "no release". PaRuX therefore fails that state closed. Maintainers or
    /// explicitly-authorized private users may opt in by providing a personal GitHub credential via
    /// PARUX_GITHUB_UPDATE_TOKEN. The credential is read from the process environment for each
    /// operation, never compiled into PaRuX, never persisted by this client, and never becomes a
    /// trust anchor: the detached release signature remains mandatory for installation.
    /// </summary>
    public sealed partial class AppUpdateClient
    {
        internal const string GitHubUpdateTokenEnvironmentVariable = "PARUX_GITHUB_UPDATE_TOKEN";
        // GitHub repository 1433574938 was renamed. Discovery uses the current
        // name while its existing detached manifests retain the historical name.
        private const string CurrentRepository = "Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS";
        private const string LegacyRepository = SignedAppUpdateVerifier.Repository;
        private const string LatestReleaseApi = "https://api.github.com/repos/" + CurrentRepository + "/releases/latest";
        private const string CurrentAssetApi = "https://api.github.com/repos/" + CurrentRepository + "/releases/assets/";
        private const string LegacyAssetApi = "https://api.github.com/repos/" + LegacyRepository + "/releases/assets/";
        private const string CurrentBrowserDownloads = "https://github.com/" + CurrentRepository + "/releases/download/v";
        private const string LegacyBrowserDownloads = "https://github.com/" + LegacyRepository + "/releases/download/v";
        private const string CurrentReleasePages = "https://github.com/" + CurrentRepository + "/releases/tag/";
        private const string LegacyReleasePages = "https://github.com/" + LegacyRepository + "/releases/tag/";
        private static readonly TimeSpan EnvelopeReadTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan ReleaseReadTimeout = TimeSpan.FromSeconds(20);
        internal const int MaximumReleaseMetadataBytes = 2 * 1024 * 1024;

        public static AppUpdateClient Current { get; } = new AppUpdateClient();
        private static readonly HttpClient ApiHttp = CreateApiClient();
        private static readonly HttpClient DownloadHttp = CreateDownloadClient();
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
        {
            AllowDuplicateProperties = false
        };
        private AppUpdateClient() { }

        public string CurrentVersion => NormalizeInstalledVersion(
            typeof(AppUpdateClient).Assembly.GetName().Version?.ToString() ?? "0.0.0");

        public Task<AppReleaseStatus> CheckLatestAsync(CancellationToken ct)
            => !PaRuX.Contracts.PackageIdentity.AllowsInAppSelfUpdate
              ? Task.FromResult(new AppReleaseStatus
              {
                  CurrentVersion = CurrentVersion, CheckSucceeded = false, DiscoveryState = "managed-by-store",
                  Message = "This is the Microsoft Store edition. The Microsoft Store installs and updates PaRuX; no update check is made from inside the app."
              })
            : PaRuX.Contracts.CorporateMode.IsActive
                ? Task.FromResult(new AppReleaseStatus
                {
                    CurrentVersion = CurrentVersion, CheckSucceeded = false, DiscoveryState = "disabled-corporate-offline",
                    Message = "Updates are disabled in PaRuX Corporate Lite (offline edition). Install a new package from your IT source."
                })
                : CheckLatestAsync(ApiHttp, LatestReleaseApi, ReadGitHubUpdateToken(), CurrentVersion, ct);

        /// <summary>Test seam: same discovery logic against an injected client/endpoint.</summary>
        internal async Task<AppReleaseStatus> CheckLatestAsync(
            HttpClient apiHttp, string latestReleaseUrl, string? githubToken, string current, CancellationToken ct)
        {
            bool authenticated = githubToken != null;
            if (ReadStableMsiVersionTag(current) is not { } installed ||
                !string.Equals(installed, current, StringComparison.Ordinal))
                return new AppReleaseStatus
                {
                    CurrentVersion = current,
                    CheckSucceeded = false,
                    DiscoveryState = "invalid-installed-version",
                    Message = "The installed PaRuX version could not be verified; update availability is unknown.",
                    SecureInstallerMessage = "Secure installer metadata was not checked."
                };
            try
            {
                ReleaseResponse? release;
                using (var discoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    TimeSpan configuredTimeout = apiHttp.Timeout;
                    discoveryDeadline.CancelAfter(configuredTimeout > TimeSpan.Zero && configuredTimeout < ReleaseReadTimeout
                        ? configuredTimeout : ReleaseReadTimeout);
                    CancellationToken discoveryToken = discoveryDeadline.Token;
                    using var request = new HttpRequestMessage(HttpMethod.Get, latestReleaseUrl);
                    ApplyGitHubAuthorization(request, githubToken);
                    using HttpResponseMessage response = await apiHttp.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, discoveryToken).ConfigureAwait(false);
                    discoveryToken.ThrowIfCancellationRequested();
                    // Discovery must be the whole direct latest-release reply,
                    // not an alternate endpoint or a successful partial status.
                    if (response.StatusCode != HttpStatusCode.OK)
                        return DiscoveryHttpFailure(current, response.StatusCode, authenticated);
                    if (response.Content.Headers.Contains("Content-Range"))
                        throw new JsonException("Release metadata cannot be a byte range.");

                    release = await ReadBoundedReleaseAsync(response.Content, discoveryToken).ConfigureAwait(false);
                    discoveryToken.ThrowIfCancellationRequested();
                }
                if (release is null || release.Draft || release.Prerelease ||
                    ReadStableMsiVersionTag(release.TagName) is not { } latest)
                    return new AppReleaseStatus
                    {
                        CurrentVersion = current,
                        CheckSucceeded = false,
                        DiscoveryState = "invalid-release-metadata",
                        DiscoveryAuthenticated = authenticated,
                        Message = "Release metadata did not identify a published stable MSI version; update availability is unknown.",
                        SecureInstallerMessage = "Secure installer metadata was unavailable."
                    };

                bool updateAvailable = Version.Parse(latest).CompareTo(Version.Parse(installed)) > 0;
                var status = new AppReleaseStatus
                {
                    CurrentVersion = current,
                    LatestVersion = latest,
                    ReleaseName = string.IsNullOrWhiteSpace(release.Name) ? release.TagName : release.Name,
                    ReleaseUrl = OfficialReleasePage(release.HtmlUrl, release.TagName),
                    PublishedUtc = release.PublishedAt,
                    CheckSucceeded = true,
                    DiscoveryState = "verified-release",
                    DiscoveryAuthenticated = authenticated,
                    UpdateAvailable = updateAvailable,
                    Message = updateAvailable
                        ? "A newer published PaRuX release is available."
                        : UiText.Pick("The authenticated/public release metadata confirms this PaRuX build is not older than the latest published release.", "I metadati di rilascio confermano che questa versione di PaRuX non è più vecchia dell'ultima pubblicata.")
                };

                if (!updateAvailable)
                {
                    status.SecureInstallerMessage = AppUpdateInstallBoundary.StandardPortableClosedMessage(AppContext.BaseDirectory)
                        ?? UiText.Pick("No application upgrade is required.", "Nessun aggiornamento dell'applicazione necessario.");
                    return status;
                }

                // The Standard Portable channel is closed: never offer it a package, point it to the MSI instead.
                if (AppUpdateInstallBoundary.StandardPortableClosedMessage(AppContext.BaseDirectory) is { } closedChannel)
                {
                    status.SecureInstallerMessage = closedChannel;
                    return status;
                }

                if (SelectInstallerAssets(latest, release.Assets) is not { } assets)
                {
                    status.SecureInstallerMessage =
                        "The GitHub Release does not identify one exact, unambiguous versioned MSI and signed update envelope.";
                    return status;
                }
                (ReleaseAsset msi, ReleaseAsset envelope) = assets;

                if (!ReleaseTrustAnchor.IsConfigured)
                {
                    status.SecureInstallerMessage =
                        "Secure in-app MSI installation is disabled because this build has no release public key configured.";
                    return status;
                }

                // Never elevate a helper from a portable/developer/user-writable application copy.
                // This check is repeated immediately before the MSI download/handoff so a stale
                // AppReleaseStatus cannot bypass the boundary.
                try { AppUpdateInstallBoundary.ResolveProtectedHelperPath(); }
                catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException)
                {
                    status.SecureInstallerMessage = ex.Message;
                    return status;
                }

                await ObserveSignedEnvelopeAsync(status, latest, msi, ReleaseTrustAnchor.PublicKeyPem,
                    envelopeCt => DownloadSmallTextAsync(CurrentBrowserDownloads + latest + "/" + envelope.Name, envelope.ApiUrl,
                        envelope, githubToken, envelopeCt), ct).ConfigureAwait(false);
                return status;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                return new AppReleaseStatus
                {
                    CurrentVersion = current,
                    CheckSucceeded = false,
                    DiscoveryState = "timeout",
                    DiscoveryAuthenticated = authenticated,
                    Message = "The release check timed out; update availability is unknown.",
                    SecureInstallerMessage = "Secure installer check was not performed because release discovery was not verified."
                };
            }
            catch (JsonException)
            {
                return new AppReleaseStatus
                {
                    CurrentVersion = current,
                    CheckSucceeded = false,
                    DiscoveryState = "invalid-release-metadata",
                    DiscoveryAuthenticated = authenticated,
                    Message = "Release metadata was empty or invalid; PaRuX cannot prove whether an update exists.",
                    SecureInstallerMessage = "Secure installer metadata was unavailable."
                };
            }
            catch (Exception ex)
            {
                return new AppReleaseStatus
                {
                    CurrentVersion = current,
                    CheckSucceeded = false,
                    DiscoveryState = "transport-or-validation-error",
                    DiscoveryAuthenticated = authenticated,
                    Message = "Release check unavailable or unverifiable: " + ex.Message,
                    SecureInstallerMessage = "Secure installer check failed before any installation action."
                };
            }
        }

        private static async Task<ReleaseResponse?> ReadBoundedReleaseAsync(HttpContent content, CancellationToken ct)
        {
            long? contentLength = content.Headers.ContentLength;
            if (contentLength is > MaximumReleaseMetadataBytes)
                throw new JsonException("Release metadata exceeds the byte limit.");

            // Keep at most the allowed payload, and read at most one extra byte
            // to differentiate an exact-size document from a truncated prefix.
            await using Stream source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var evidence = new MemoryStream();
            byte[] buffer = new byte[8192];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int remaining = MaximumReleaseMetadataBytes - (int)evidence.Length;
                int read = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), ct)
                    .ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (read == 0) break;
                if (read > remaining) throw new JsonException("Release metadata exceeds the byte limit.");
                evidence.Write(buffer, 0, read);
            }
            if (contentLength is { } declared && evidence.Length != declared)
                throw new JsonException("Release metadata did not match its declared length.");
            evidence.Position = 0;
            return await JsonSerializer.DeserializeAsync<ReleaseResponse>(evidence, JsonOptions, ct).ConfigureAwait(false);
        }

        // A verified publication and a verified installer are independent observations.
        // An unavailable or slow envelope must neither erase the published release nor
        // leave a partial installer, source commit, or handoff receipt eligible.
        internal static async Task ObserveSignedEnvelopeAsync(AppReleaseStatus status, string latest,
            ReleaseAsset msi, string trustedKey, Func<CancellationToken, Task<string>> readEnvelope,
            CancellationToken ct, TimeSpan? readTimeout = null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(readTimeout ?? EnvelopeReadTimeout);
            string envelopeJson;
            try
            {
                ct.ThrowIfCancellationRequested();
                envelopeJson = await readEnvelope(timeout.Token).ConfigureAwait(false);
                // Reject a late completion even if a transport did not honor cancellation.
                timeout.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                status.SecureInstallerMessage = UiText.Pick(
                    "The published release was found, but the signed installer envelope did not arrive in time. No installer is offered. Check again to retry.",
                    "Il rilascio pubblicato è stato trovato, ma la busta firmata dell’installer non è arrivata in tempo. Nessun installer è disponibile. Controlla di nuovo per riprovare.");
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
            {
                ct.ThrowIfCancellationRequested();
                status.SecureInstallerMessage = UiText.Pick(
                    "The published release was found, but the signed installer envelope could not be read. No installer is offered. Check again to retry.",
                    "Il rilascio pubblicato è stato trovato, ma non è stato possibile leggere la busta firmata dell’installer. Nessun installer è disponibile. Controlla di nuovo per riprovare.");
                return;
            }

            SignedAppUpdateVerification verification = SignedAppUpdateVerifier.Verify(envelopeJson, trustedKey);
            ct.ThrowIfCancellationRequested();
            if (!verification.Valid || verification.Manifest == null)
            {
                status.SecureInstallerMessage = "Signed MSI manifest rejected: " + verification.Message;
                return;
            }

            SignedAppUpdateManifest manifest = verification.Manifest;
            if (!MatchesSignedInstallerAsset(latest, manifest, msi))
            {
                status.SecureInstallerMessage =
                    "Signed MSI manifest does not match the GitHub Release asset metadata.";
                return;
            }

            status.SecureInstallerMessage =
                "Signed MSI manifest, exact source commit and package metadata verified. Download/install remains an explicit action and is re-verified after elevation.";
            status.SourceCommit = manifest.SourceCommit;
            status.SignedManifest = manifest;
            status.SignedEnvelopeJson = envelopeJson;
            status.InstallerAssetName = msi.Name;
            status.InstallerAssetApiUrl = msi.ApiUrl;
            status.SecureInstallerReady = true;
        }

        private static string? OfficialReleasePage(string? suppliedUrl, string exactTag) =>
            string.Equals(suppliedUrl, CurrentReleasePages + exactTag, StringComparison.Ordinal)
                || string.Equals(suppliedUrl, LegacyReleasePages + exactTag, StringComparison.Ordinal)
                ? suppliedUrl : null;

        public async Task<string> DownloadVerifiedMsiAsync(
            AppReleaseStatus release,
            IProgress<AppUpdateDownloadProgress>? progress,
            CancellationToken ct)
        {
            if (release == null) throw new ArgumentNullException(nameof(release));
            if (!PaRuX.Contracts.PackageIdentity.AllowsInAppSelfUpdate)
                throw new InvalidOperationException("In-app application updates are disabled in the Microsoft Store edition; the Store updates PaRuX.");
            if (PaRuX.Contracts.CorporateMode.IsActive)
                throw new InvalidOperationException("In-app application updates are disabled in Corporate Offline.");
            if (!release.SecureInstallerReady || release.SignedManifest == null
                || string.IsNullOrWhiteSpace(release.SignedEnvelopeJson))
                throw new InvalidOperationException("This release has not passed signed MSI verification.");

            // Re-check at the action boundary, not only during release discovery. Once this passes,
            // the helper resides below Program Files and a standard user cannot replace it during
            // the remaining download/UAC handoff window.
            AppUpdateInstallBoundary.ResolveProtectedHelperPath();

            SignedAppUpdateManifest manifest = SignedAppUpdateVerifier.RequireReviewedManifest(
                release.SignedManifest, release.SignedEnvelopeJson, ReleaseTrustAnchor.PublicKeyPem);
            // The signed envelope authenticates a release, not its applicability to
            // this installation. Reject an obsolete review before any transfer or staging.
            string version = RequireNewerMsiVersion(CurrentVersion, manifest.Version);
            string fileName = "PaRuX-" + version + "-win-x64.msi";
            string browserUrl = CurrentBrowserDownloads + version + "/" + fileName;
            string installedDataRoot = PaRuX.Contracts.PaRuXDataRoot.Path;
            string finalPath = ManagedMsiCachePath(installedDataRoot, manifest);
            PrepareManagedMsiCacheDirectory(installedDataRoot, manifest.PackageSha256, ct);
            return await StageVerifiedMsiAsync(finalPath, WritePackageAsync,
                (path, token) => MsiAppUpdatePackage.VerifyPackageAsync(path, manifest, token), ct).ConfigureAwait(false);

            async Task WritePackageAsync(Stream target, CancellationToken token)
            {
                string? githubToken = ReadGitHubUpdateToken();
                using HttpRequestMessage request = CreateAssetDownloadRequest(
                    browserUrl, release.InstallerAssetApiUrl, githubToken);
                using HttpResponseMessage response = await DownloadHttp.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                RequireWholeMsiResponse(response, manifest.PackageSizeBytes);

                await using Stream source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                byte[] buffer = new byte[1024 * 1024];
                long downloaded = 0;
                while (true)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false);
                    if (read == 0) break;
                    downloaded += read;
                    if (downloaded > manifest.PackageSizeBytes
                        || downloaded > SignedAppUpdateVerifier.MaximumPackageBytes)
                        throw new InvalidDataException("MSI download exceeded the signed size bound.");
                    await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    progress?.Report(new AppUpdateDownloadProgress
                    {
                        BytesDownloaded = downloaded,
                        TotalBytes = manifest.PackageSizeBytes
                    });
                }
                await target.FlushAsync(token).ConfigureAwait(false);
            }
        }

        internal static void RequireWholeMsiResponse(HttpResponseMessage response, long signedSizeBytes)
        {
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException(
                    "MSI download returned HTTP " + (int)response.StatusCode
                    + (response.StatusCode == HttpStatusCode.NotFound
                        ? "; for a private release, provide an authorized " + GitHubUpdateTokenEnvironmentVariable + " credential"
                        : string.Empty) + ".");

            if ((response.StatusCode != HttpStatusCode.OK) || response.Content.Headers.Contains("Content-Range"))
                throw new InvalidDataException("GitHub MSI download did not return a whole HTTP 200 response.");

            long? contentLength = response.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value != signedSizeBytes)
                throw new InvalidDataException("GitHub MSI Content-Length does not match the signed manifest.");
        }

        internal static string ManagedMsiCachePath(string dataRoot, SignedAppUpdateManifest manifest)
        {
            if (!SignedAppUpdateVerifier.TryNormalizeMsiVersion(manifest.Version, out string? version)
                || version != manifest.Version || manifest.PackageSha256 is not { Length: 64 } digest
                || !string.Equals(digest, digest.ToLowerInvariant(), StringComparison.Ordinal)
                || !System.Linq.Enumerable.All(digest, char.IsAsciiHexDigit))
                throw new InvalidDataException("A verified signed package does not identify a safe local cache slot.");
            return Path.Combine(Path.GetFullPath(dataRoot), "updates", "app", "sha256-" + digest,
                "PaRuX-" + version + "-win-x64.msi");
        }

        private static void PrepareManagedMsiCacheDirectory(string dataRoot, string digest, CancellationToken ct)
        {
            string directory = Path.GetFullPath(dataRoot);
            if (OperatingSystem.IsWindows() && (PaRuX.Contracts.CorporateModelImportPolicy.GetApprovedLocalPath(directory) is null
                || new DriveInfo(Path.GetPathRoot(directory)!).DriveType != DriveType.Fixed))
                throw new InvalidDataException("The update cache requires an ordinary local installation data directory.");
            foreach (string leaf in new[] { "updates", "app", "sha256-" + digest })
            {
                ct.ThrowIfCancellationRequested();
                RequireOrdinaryCacheDirectory(directory);
                directory = Path.Combine(directory, leaf);
                var state = PaRuX.Contracts.CorporatePackagePathObservation.InspectDirectoryChain(directory);
                if (state == PaRuX.Contracts.DirectoryObservation.Missing) Directory.CreateDirectory(directory);
                RequireOrdinaryCacheDirectory(directory);
            }
        }

        internal async Task<StagedMsiReviewState> CheckStagedUpdateAsync(AppReleaseStatus release, string? dataRoot, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            bool CurrentScope() => PaRuX.Contracts.PackageIdentity.AllowsInAppSelfUpdate
                && !PaRuX.Contracts.CorporateMode.IsActive && dataRoot is not null
                && string.Equals(dataRoot, PaRuX.Contracts.PaRuXDataRoot.ReadResolvedPath(), StringComparison.Ordinal);
            if (!CurrentScope() || !release.SecureInstallerReady || release.SignedManifest is not { } reviewed
                || release.SignedEnvelopeJson is not { Length: > 0 } json
                || Encoding.UTF8.GetByteCount(json) > SignedAppUpdateVerifier.MaximumEnvelopeBytes)
                return StagedMsiReviewState.Unconfirmed;
            try
            {
                var manifest = SignedAppUpdateVerifier.RequireReviewedManifest(reviewed, json, ReleaseTrustAnchor.PublicKeyPem);
                RequireNewerMsiVersion(CurrentVersion, manifest.Version);
                if (!CurrentScope()) return StagedMsiReviewState.Unconfirmed;
                var state = await ObserveStagedFilesAsync(dataRoot!, manifest, Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return CurrentScope() ? state : StagedMsiReviewState.Unconfirmed;
            }
            catch (Exception ex) when (IsCacheObservationFailure(ex)) { return StagedMsiReviewState.Unconfirmed; }
        }

        // Caller already re-authenticated the exact signed envelope. This observes
        // only its canonical existing cache leaves, not other releases or pending files.
        internal static async Task<StagedMsiReviewState> ObserveStagedFilesAsync(string dataRoot,
            SignedAppUpdateManifest manifest, byte[] verifiedEnvelope, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (verifiedEnvelope.Length is 0 or > SignedAppUpdateVerifier.MaximumEnvelopeBytes
                    || !Path.IsPathFullyQualified(dataRoot)) return StagedMsiReviewState.Unconfirmed;
                dataRoot = Path.GetFullPath(dataRoot);
                if (OperatingSystem.IsWindows() && (PaRuX.Contracts.CorporateModelImportPolicy.GetApprovedLocalPath(dataRoot) is null
                    || new DriveInfo(Path.GetPathRoot(dataRoot)!).DriveType != DriveType.Fixed))
                    return StagedMsiReviewState.Unconfirmed;

                byte[] expected = verifiedEnvelope.AsSpan().ToArray();
                string msiPath = ManagedMsiCachePath(dataRoot, manifest);
                string directory = Path.GetDirectoryName(msiPath)!;
                string envelopePath = ExactEnvelopeCachePath(directory, expected);
                if (OperatingSystem.IsWindows())
                {
                    using var lease = PaRuX.Contracts.LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(directory, ct);
                    if (lease is null)
                    {
                        using var repeated = PaRuX.Contracts.LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(directory, ct);
                        return repeated is null ? StagedMsiReviewState.NothingStaged : StagedMsiReviewState.Unconfirmed;
                    }
                    return await ObserveHeldStagedFilesAsync(lease.TryOpenLeaf, Path.GetFileName(msiPath),
                        Path.GetFileName(envelopePath), manifest, expected, ct).ConfigureAwait(false);
                }

                // Deterministic non-Windows fixture path; the Desktop/installer are Windows only.
                var state = PaRuX.Contracts.CorporatePackagePathObservation.InspectDirectoryChain(directory);
                if (state == PaRuX.Contracts.DirectoryObservation.Missing)
                    return PaRuX.Contracts.CorporatePackagePathObservation.InspectDirectoryChain(directory) == state
                        ? StagedMsiReviewState.NothingStaged : StagedMsiReviewState.Unconfirmed;
                RequireOrdinaryCacheDirectory(directory);

                var msi = ObserveStagedCacheLeaf(msiPath);
                var envelope = ObserveStagedCacheLeaf(envelopePath);
                ct.ThrowIfCancellationRequested();
                // Both streams stay held through verification and metadata readback.
                // This is observation of these exact bytes, not a future reuse receipt.
                await using FileStream? heldMsi = msi is not null ? OpenStagedRead(msiPath) : null;
                await using FileStream? heldEnvelope = envelope is not null ? OpenStagedRead(envelopePath) : null;
                bool envelopeMismatch = heldEnvelope is not null
                    && !await HeldReviewEnvelopeMatchesAsync(heldEnvelope, expected, ct).ConfigureAwait(false);
                bool packageMismatch = !envelopeMismatch && heldMsi is not null
                    && !await MsiAppUpdatePackage.HeldStagedBytesMatchAsync(heldMsi, manifest, ct).ConfigureAwait(false);
                if (ObserveStagedCacheLeaf(msiPath) != msi || ObserveStagedCacheLeaf(envelopePath) != envelope)
                    return StagedMsiReviewState.Unconfirmed;
                ct.ThrowIfCancellationRequested();
                if (envelopeMismatch) return StagedMsiReviewState.EnvelopeMismatch;
                return packageMismatch ? StagedMsiReviewState.PackageMismatch : StagedFilesState(msi is not null, envelope is not null);
            }
            catch (Exception ex) when (IsCacheObservationFailure(ex)) { return StagedMsiReviewState.Unconfirmed; }
        }

        // The native directory lease remains held for all these reads, and each
        // existing file remains open with no write/delete share. Null means the
        // exact leaf was confirmed missing, not that opening it failed.
        internal static async Task<StagedMsiReviewState> ObserveHeldStagedFilesAsync(
            Func<string, CancellationToken, FileStream?> openOptionalLeaf, string msiName, string envelopeName,
            SignedAppUpdateManifest manifest, byte[] expected, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                await using FileStream? msi = openOptionalLeaf(msiName, ct);
                await using FileStream? envelope = openOptionalLeaf(envelopeName, ct);
                bool envelopeMismatch = envelope is not null
                    && !await HeldReviewEnvelopeMatchesAsync(envelope, expected, ct).ConfigureAwait(false);
                bool packageMismatch = !envelopeMismatch && msi is not null
                    && !await MsiAppUpdatePackage.HeldStagedBytesMatchAsync(msi, manifest, ct).ConfigureAwait(false);

                await using FileStream? appearedMsi = msi is null ? openOptionalLeaf(msiName, ct) : null;
                await using FileStream? appearedEnvelope = envelope is null ? openOptionalLeaf(envelopeName, ct) : null;
                ct.ThrowIfCancellationRequested();
                if (appearedMsi is not null || appearedEnvelope is not null)
                    return StagedMsiReviewState.Unconfirmed;
                if (envelopeMismatch) return StagedMsiReviewState.EnvelopeMismatch;
                return packageMismatch ? StagedMsiReviewState.PackageMismatch : StagedFilesState(msi is not null, envelope is not null);
            }
            catch (Exception ex) when (IsCacheObservationFailure(ex)) { return StagedMsiReviewState.Unconfirmed; }
        }

        // This classification is only for the existing read-only review. Do
        // not turn a length conflict, interrupted read or changed frame into a
        // positive mismatch observation, and do not hash an MSI in this case.
        private static async Task<bool> HeldReviewEnvelopeMatchesAsync(FileStream held, byte[] expected, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (held.Position != 0 || expected.Length is < 1 or > SignedAppUpdateVerifier.MaximumEnvelopeBytes
                || held.Length != expected.Length)
                throw new InvalidDataException("The staged envelope frame could not be observed.");
            byte[] observed = new byte[expected.Length];
            await held.ReadExactlyAsync(observed, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (held.ReadByte() != -1 || held.Length != observed.Length)
                throw new InvalidDataException("The staged envelope frame changed during observation.");
            return observed.AsSpan().SequenceEqual(expected);
        }

        private static StagedMsiReviewState StagedFilesState(bool msi, bool envelope) => (msi, envelope) switch
        {
            (true, true) => StagedMsiReviewState.VerifiedPair,
            (true, false) => StagedMsiReviewState.VerifiedMsiOnly,
            (false, true) => StagedMsiReviewState.ExactEnvelopeOnly,
            _ => StagedMsiReviewState.NothingStaged
        };

        private readonly record struct CacheLeafObservation(long Length, DateTime WriteUtc, DateTime CreationUtc);

        private static CacheLeafObservation? ObserveStagedCacheLeaf(string path)
        {
            if (!ObserveOrdinaryCacheLeaf(path)) return null;
            var metadata = new FileInfo(path);
            if (!metadata.Exists || (metadata.Attributes & (PaRuX.Contracts.CorporatePackagePathObservation.UnavailableLocalPath
                | FileAttributes.Directory)) != 0)
                throw new InvalidDataException("An update cache entry changed during observation.");
            return new(metadata.Length, metadata.LastWriteTimeUtc, metadata.CreationTimeUtc);
        }

        private static FileStream OpenStagedRead(string path)
        {
            if (!ObserveOrdinaryCacheLeaf(path)) throw new InvalidDataException("A staged update file disappeared.");
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }

        private static bool IsCacheObservationFailure(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException
                or System.Security.SecurityException or JsonException or CryptographicException;

        internal async Task<string> PersistVerifiedEnvelopeForHandoffAsync(AppReleaseStatus release, string downloadedMsi,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!PaRuX.Contracts.PackageIdentity.AllowsInAppSelfUpdate || PaRuX.Contracts.CorporateMode.IsActive
                || !release.SecureInstallerReady || release.SignedManifest is not { } reviewed
                || string.IsNullOrWhiteSpace(release.SignedEnvelopeJson))
                throw new InvalidDataException("The reviewed signed update is unavailable.");
            string json = release.SignedEnvelopeJson;
            if (Encoding.UTF8.GetByteCount(json) > SignedAppUpdateVerifier.MaximumEnvelopeBytes)
                throw new InvalidDataException("The reviewed signed envelope exceeds the allowed size.");
            var manifest = SignedAppUpdateVerifier.RequireReviewedManifest(reviewed, json, ReleaseTrustAnchor.PublicKeyPem);
            RequireNewerMsiVersion(CurrentVersion, manifest.Version);

            string expectedMsi = ManagedMsiCachePath(PaRuX.Contracts.PaRuXDataRoot.Path, manifest);
            if (!string.Equals(expectedMsi, downloadedMsi,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || !ObserveOrdinaryCacheLeaf(expectedMsi))
                throw new InvalidDataException("The verified package is not in its exact local cache slot.");
            return await StageExactEnvelopeBytesAsync(Path.GetDirectoryName(expectedMsi)!, Encoding.UTF8.GetBytes(json), ct)
                .ConfigureAwait(false);
        }

        internal static async Task<string> StageExactEnvelopeBytesAsync(string expectedDirectory, byte[] verifiedBytes, CancellationToken ct, Action? checkBeforePublish = null)
        {
            ct.ThrowIfCancellationRequested();
            if (verifiedBytes.Length is 0 or > SignedAppUpdateVerifier.MaximumEnvelopeBytes)
                throw new InvalidDataException("The reviewed signed envelope exceeds the allowed size.");

            // Freeze the exact bytes that were just authenticated by the caller.
            byte[] expected = verifiedBytes.AsSpan().ToArray();
            string finalPath = ExactEnvelopeCachePath(expectedDirectory, expected);
            return await ReuseOrStageVerifiedCacheFileAsync(finalPath,
                (stream, token) => stream.WriteAsync(expected.AsMemory(), token).AsTask(), VerifyExactAsync, ct, checkBeforePublish)
                .ConfigureAwait(false);

            async Task VerifyExactAsync(string path, CancellationToken token)
            {
                await using FileStream held = OpenStagedRead(path);
                await VerifyExactEnvelopeBytesAsync(held, expected, token).ConfigureAwait(false);
            }
        }

        private static string ExactEnvelopeCachePath(string directory, byte[] bytes) =>
            Path.Combine(directory, "envelope-" + Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".json");

        private static async Task VerifyExactEnvelopeBytesAsync(FileStream held, byte[] expected, CancellationToken ct)
        {
            if (held.Length != expected.Length)
                throw new InvalidDataException("The existing signed envelope conflicts with the exact reviewed bytes.");
            byte[] observed = new byte[expected.Length];
            await held.ReadExactlyAsync(observed, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (held.ReadByte() != -1 || !observed.AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("The existing signed envelope conflicts with the exact reviewed bytes.");
        }

        internal static Task<string> StageVerifiedMsiAsync(string finalPath,
            Func<Stream, CancellationToken, Task> populate, Func<string, CancellationToken, Task> verify,
            CancellationToken ct) => ReuseOrStageVerifiedCacheFileAsync(finalPath, populate, verify, ct);

        // A cancelled or competing attempt owns only its pending leaf. Existing
        // bytes are reusable only for the same verified content, never replaced.
        private static async Task<string> ReuseOrStageVerifiedCacheFileAsync(string finalPath,
            Func<Stream, CancellationToken, Task> populate, Func<string, CancellationToken, Task> verify,
            CancellationToken ct, Action? checkBeforePublish = null)
        {
            ct.ThrowIfCancellationRequested();
            if (ObserveOrdinaryCacheLeaf(finalPath))
            {
                await verify(finalPath, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return finalPath;
            }

            string directory = Path.GetDirectoryName(finalPath)!;
            string pendingPath = Path.Combine(directory, ".pending-" + Guid.NewGuid().ToString("N") + Path.GetExtension(finalPath));
            bool owned = false;
            try
            {
                RequireOrdinaryCacheDirectory(directory);
                checkBeforePublish?.Invoke();
                ct.ThrowIfCancellationRequested();
                await using (var target = new FileStream(
                    pendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    owned = true;
                    await populate(target, ct).ConfigureAwait(false);
                }
                if (!ObserveOrdinaryCacheLeaf(pendingPath))
                    throw new InvalidDataException("The owned update staging file is missing.");
                await verify(pendingPath, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                RequireOrdinaryCacheDirectory(directory);
                checkBeforePublish?.Invoke();
                ct.ThrowIfCancellationRequested();
                try
                {
                    File.Move(pendingPath, finalPath, overwrite: false);
                    owned = false;
                }
                catch (IOException) when (!ct.IsCancellationRequested)
                {
                    if (!ObserveOrdinaryCacheLeaf(finalPath)) throw;
                    // If someone finished first, never overwrite their bytes.
                    await verify(finalPath, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                return finalPath;
            }
            finally
            {
                if (owned)
                {
                    try
                    {
                        if (ObserveOrdinaryCacheLeaf(pendingPath)) File.Delete(pendingPath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                }
            }
        }

        private static void RequireOrdinaryCacheDirectory(string directory)
        {
            if (PaRuX.Contracts.CorporatePackagePathObservation.InspectDirectoryChain(directory)
                != PaRuX.Contracts.DirectoryObservation.Ordinary)
                throw new InvalidDataException("An update cache directory is unavailable or redirected.");
        }

        private static bool ObserveOrdinaryCacheLeaf(string path)
        {
            RequireOrdinaryCacheDirectory(Path.GetDirectoryName(path)!);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return false; }
            if ((attributes & (PaRuX.Contracts.CorporatePackagePathObservation.UnavailableLocalPath | FileAttributes.Directory)) != 0)
                throw new InvalidDataException("An existing update cache entry is not an ordinary local file.");
            return true;
        }

        internal static string RequireNewerMsiVersion(string installedVersion, string signedVersion)
        {
            if (ReadStableMsiVersionTag(installedVersion) is not { } installed
                || !string.Equals(installedVersion, installed, StringComparison.Ordinal)
                || ReadStableMsiVersionTag(signedVersion) is not { } target
                || !string.Equals(signedVersion, target, StringComparison.Ordinal)
                || Version.Parse(target) <= Version.Parse(installed))
                throw new InvalidDataException("The signed PaRuX update is not newer than the running installation.");
            return target;
        }

        private static string? ReadStableMsiVersionTag(string? tag)
        {
            if (tag is not { Length: >= 5 and <= 14 }) return null;
            string numeric = tag[0] is 'v' or 'V' ? tag[1..] : tag;
            return SignedAppUpdateVerifier.TryNormalizeMsiVersion(numeric, out string? canonical)
                && string.Equals(numeric, canonical, StringComparison.Ordinal) ? canonical : null;
        }

        internal static AppReleaseStatus DiscoveryHttpFailure(
            string currentVersion, HttpStatusCode statusCode, bool authenticated)
        {
            string state;
            string message;
            switch (statusCode)
            {
                case HttpStatusCode.NotFound:
                    state = "unknown-not-found-or-inaccessible";
                    message = authenticated
                        ? "GitHub returned HTTP 404 even with the supplied update credential. The release/repository may be absent, or that credential may not have access; PaRuX cannot verify 'no update'."
                        : "GitHub returned HTTP 404. Private repositories intentionally look like missing repositories to unauthenticated callers, so PaRuX cannot verify 'no update'. Provide " + GitHubUpdateTokenEnvironmentVariable + " for authorized private-release access or publish the update channel publicly.";
                    break;
                case HttpStatusCode.Unauthorized:
                    state = "authentication-rejected";
                    message = "GitHub rejected the update credential (HTTP 401); update availability is unknown.";
                    break;
                case HttpStatusCode.Forbidden:
                    state = "forbidden-or-rate-limited";
                    message = "GitHub refused the release check (HTTP 403). Access, policy or rate limiting prevented update verification.";
                    break;
                default:
                    state = "http-error";
                    message = "Release check returned HTTP " + (int)statusCode + "; update availability is unknown.";
                    break;
            }

            return new AppReleaseStatus
            {
                CurrentVersion = currentVersion,
                CheckSucceeded = false,
                DiscoveryState = state,
                DiscoveryAuthenticated = authenticated,
                Message = message,
                SecureInstallerMessage = "Secure installer check was not performed because release discovery was not verified."
            };
        }

        private static async Task<string> DownloadSmallTextAsync(
            string browserUrl, string? apiUrl, ReleaseAsset envelope, string? githubToken, CancellationToken ct)
        {
            using HttpRequestMessage request = CreateAssetDownloadRequest(browserUrl, apiUrl, githubToken);
            using HttpResponseMessage response = await DownloadHttp.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return await ReadPublishedEnvelopeAsync(response, envelope, ct).ConfigureAwait(false);
        }

        internal static async Task<string> ReadPublishedEnvelopeAsync(
            HttpResponseMessage response, ReleaseAsset envelope, CancellationToken ct)
        {
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException("Signed manifest download returned HTTP " + (int)response.StatusCode + ".");
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range"))
                throw new InvalidDataException("Signed manifest download did not return a whole HTTP 200 response.");

            HttpContent content = response.Content;
            if (envelope.Size <= 0 || envelope.Size > SignedAppUpdateVerifier.MaximumEnvelopeBytes
                || !HasCanonicalOptionalAssetDigest(envelope.Digest)
                || content.Headers.ContentLength is long length && length != envelope.Size)
                throw new InvalidDataException("Signed manifest metadata does not match the exact published asset.");

            // The signed contents remain the trust anchor. The independent release
            // evidence must still describe the exact bytes offered for review.
            ct.ThrowIfCancellationRequested();
            byte[] bytes = new byte[(int)envelope.Size];
            await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            try { await stream.ReadExactlyAsync(bytes.AsMemory(), ct).ConfigureAwait(false); }
            catch (EndOfStreamException ex)
            {
                throw new InvalidDataException("The published signed manifest was truncated.", ex);
            }
            if (await stream.ReadAsync(new byte[1].AsMemory(), ct).ConfigureAwait(false) != 0)
                throw new InvalidDataException("The signed manifest exceeded its published length.");
            ct.ThrowIfCancellationRequested();

            if (envelope.Digest is { } digest &&
                !string.Equals(digest, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)), StringComparison.Ordinal))
                throw new InvalidDataException("The signed manifest did not match its published SHA-256.");
            try { return new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("The published signed manifest was not valid UTF-8.", ex);
            }
        }

        private static bool HasCanonicalOptionalAssetDigest(string? digest)
        {
            if (digest is null) return true; // Older release metadata may not include a digest.
            if (digest.Length != 71 || !digest.StartsWith("sha256:", StringComparison.Ordinal)) return false;
            foreach (char c in digest.AsSpan(7))
                if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
            return true;
        }

        internal static HttpRequestMessage CreateAssetDownloadRequest(
            string browserUrl, string? apiUrl, string? githubToken)
        {
            // Validate again at request construction, independently of any
            // earlier candidate review. No supplied destination may redirect
            // the initial bearer-authenticated request away from this repo.
            ulong assetId = 0;
            if (apiUrl is not null && !TryReadOfficialAssetId(apiUrl, out assetId))
                throw new InvalidDataException("The update asset API destination is not the official repository.");
            bool usePrivateAsset = githubToken is not null && assetId > 0;
            string url = usePrivateAsset
                ? CurrentAssetApi + assetId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : browserUrl;
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (usePrivateAsset)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
                ApplyGitHubAuthorization(request, githubToken);
            }
            return request;
        }

        private static string? ReadGitHubUpdateToken()
        {
            string? token = Environment.GetEnvironmentVariable(GitHubUpdateTokenEnvironmentVariable)?.Trim();
            return string.IsNullOrWhiteSpace(token) ? null : token;
        }

        private static void ApplyGitHubAuthorization(HttpRequestMessage request, string? githubToken)
        {
            if (!string.IsNullOrWhiteSpace(githubToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", githubToken);
        }

        internal static (ReleaseAsset Msi, ReleaseAsset Envelope)? SelectInstallerAssets(
            string version, IReadOnlyList<ReleaseAsset>? assets)
        {
            if (assets is null || !SignedAppUpdateVerifier.TryNormalizeMsiVersion(version, out string? canonical)
                || !string.Equals(version, canonical, StringComparison.Ordinal)) return null;

            string assetStem = "PaRuX-" + version + "-win-x64";
            ReleaseAsset? msi = null, envelope = null;
            foreach (ReleaseAsset? asset in assets)
            {
                if (asset is null) continue;
                if (string.Equals(asset.Name, assetStem + ".msi", StringComparison.OrdinalIgnoreCase))
                {
                    if (msi is not null || !Matches(asset, assetStem + ".msi", SignedAppUpdateVerifier.MaximumPackageBytes))
                        return null;
                    msi = asset;
                }
                else if (string.Equals(asset.Name, assetStem + ".update.json", StringComparison.OrdinalIgnoreCase))
                {
                    if (envelope is not null || !Matches(asset, assetStem + ".update.json", SignedAppUpdateVerifier.MaximumEnvelopeBytes))
                        return null;
                    envelope = asset;
                }
            }

            return msi is not null && envelope is not null
                && TryReadOfficialAssetId(msi.ApiUrl, out ulong msiId)
                && TryReadOfficialAssetId(envelope.ApiUrl, out ulong envelopeId)
                && msiId != envelopeId ? (msi, envelope) : null;

            bool Matches(ReleaseAsset asset, string name, long maxSize) =>
                string.Equals(asset.Name, name, StringComparison.Ordinal)
                && IsExpectedBrowserAsset(asset.BrowserDownloadUrl, version, name)
                && TryReadOfficialAssetId(asset.ApiUrl, out ulong id)
                && MatchesUploadedAssetIdentity(asset.ReleaseFields, id)
                && asset.Size > 0 && asset.Size <= maxSize
                && HasCanonicalOptionalAssetDigest(asset.Digest);
        }

        // GitHub returns both a numeric id and its API URL. A failed upload
        // can leave a starter asset; neither that state nor inconsistent
        // metadata is evidence of a published installer. Read these fields
        // without coercion so bad asset metadata does not erase the release.
        private static bool MatchesUploadedAssetIdentity(Dictionary<string, JsonElement>? fields, ulong urlId)
        {
            if (fields is null) return false;
            foreach (string field in fields.Keys)
                if ((!string.Equals(field, "id", StringComparison.Ordinal)
                        && string.Equals(field, "id", StringComparison.OrdinalIgnoreCase))
                    || (!string.Equals(field, "state", StringComparison.Ordinal)
                        && string.Equals(field, "state", StringComparison.OrdinalIgnoreCase)))
                    return false;
            return fields.TryGetValue("id", out JsonElement id) && id.ValueKind == JsonValueKind.Number
                && id.TryGetUInt64(out ulong declaredId) && declaredId == urlId
                && fields.TryGetValue("state", out JsonElement state) && state.ValueKind == JsonValueKind.String
                && string.Equals(state.GetString(), "uploaded", StringComparison.Ordinal);
        }

        // Call after detached signature verification. A legacy signed URL and a current
        // API-advertised browser URL can refer to the same exact build; never compare by
        // suffix alone or let unsigned metadata broaden the signer's trusted namespace.
        internal static bool MatchesSignedInstallerAsset(string version, SignedAppUpdateManifest manifest,
            ReleaseAsset msi)
        {
            string name = "PaRuX-" + version + "-win-x64.msi";
            return string.Equals(NormalizeVersion(manifest.Version), version, StringComparison.Ordinal)
                && string.Equals(msi.Name, name, StringComparison.Ordinal)
                && string.Equals(manifest.PackageUrl, LegacyBrowserDownloads + version + "/" + name, StringComparison.Ordinal)
                && IsExpectedBrowserAsset(msi.BrowserDownloadUrl, version, name)
                && manifest.PackageSizeBytes == msi.Size
                && (msi.Digest is null ||
                    string.Equals(msi.Digest, "sha256:" + manifest.PackageSha256, StringComparison.Ordinal));
        }

        private static bool IsExpectedBrowserAsset(string raw, string version, string name)
        {
            string suffix = version + "/" + name;
            return string.Equals(raw, CurrentBrowserDownloads + suffix, StringComparison.Ordinal)
                || string.Equals(raw, LegacyBrowserDownloads + suffix, StringComparison.Ordinal);
        }

        private static bool TryReadOfficialAssetId(string? raw, out ulong assetId)
        {
            assetId = 0;
            if (raw is null) return false;
            string? prefix = raw.StartsWith(CurrentAssetApi, StringComparison.Ordinal) ? CurrentAssetApi
                : raw.StartsWith(LegacyAssetApi, StringComparison.Ordinal) ? LegacyAssetApi : null;
            if (prefix is null) return false;
            ReadOnlySpan<char> id = raw.AsSpan(prefix.Length);
            return id is { Length: > 0 and <= 20 } && id[0] != '0'
                && id.IndexOfAnyExceptInRange('0', '9') < 0
                && ulong.TryParse(id, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out assetId);
        }

        private static string NormalizeInstalledVersion(string value)
        {
            string numeric = NumericVersion(value);
            if (!Version.TryParse(numeric, out Version? version)) return NormalizeVersion(value);
            int build = version.Build < 0 ? 0 : version.Build;
            return version.Major + "." + version.Minor + "." + build;
        }

        private static string NormalizeVersion(string value) => (value ?? string.Empty).Trim().TrimStart('v', 'V');

        private static string NumericVersion(string value)
        {
            string normalized = NormalizeVersion(value);
            int suffix = normalized.IndexOfAny(new[] { '-', '+' });
            return suffix >= 0 ? normalized[..suffix] : normalized;
        }

        private static HttpClient CreateApiClient()
        {
            var client = CreateGitHubClient(allowAutoRedirect: false, timeout: ReleaseReadTimeout);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return client;
        }

        private static HttpClient CreateDownloadClient() =>
            CreateGitHubClient(allowAutoRedirect: true, timeout: TimeSpan.FromMinutes(30));

        private static HttpClient CreateGitHubClient(bool allowAutoRedirect, TimeSpan timeout)
        {
            // Only detached-envelope and signed-package transfers may follow
            // GitHub asset CDN redirects. The .NET handler drops an explicit
            // Authorization header on redirects. Do not add a default header
            // or handler credentials that could attach it again.
            var client = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = allowAutoRedirect,
                UseDefaultCredentials = false
            }) { Timeout = timeout };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PaRuX", "1.0"));
            return client;
        }

        private sealed class ReleaseResponse
        {
            [JsonPropertyName("tag_name")] public string TagName { get; set; } = string.Empty;
            // Default false is not publication evidence. Both fields must be
            // present as booleans before either version comparison can succeed.
            [JsonRequired, JsonPropertyName("draft")] public bool Draft { get; set; }
            [JsonRequired, JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
            [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
            [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
            [JsonPropertyName("published_at")] public DateTime? PublishedAt { get; set; }
            [JsonPropertyName("assets")] public List<ReleaseAsset>? Assets { get; set; } = new();
        }

        internal sealed class ReleaseAsset
        {
            [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
            [JsonPropertyName("url")] public string? ApiUrl { get; set; }
            [JsonPropertyName("browser_download_url")] public string BrowserDownloadUrl { get; set; } = string.Empty;
            [JsonIgnore] public long Size { get; set; }
            // Web defaults permit quoted numbers. An asset size must be an
            // actual JSON integer; an invalid asset cannot erase publication evidence.
            [JsonPropertyName("size")]
            public JsonElement PublishedSize
            {
                get => JsonSerializer.SerializeToElement(Size);
                set => Size = value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long size) ? size : 0;
            }
            [JsonPropertyName("digest")] public string? Digest { get; set; }
            [JsonExtensionData] public Dictionary<string, JsonElement>? ReleaseFields { get; set; }
        }
    }

    internal enum StagedMsiReviewState { Unconfirmed, NothingStaged, VerifiedPair, VerifiedMsiOnly, ExactEnvelopeOnly, PackageMismatch, EnvelopeMismatch }

    public sealed class AppReleaseStatus
    {
        public string CurrentVersion { get; set; } = string.Empty;
        public string? LatestVersion { get; set; }
        public string? ReleaseName { get; set; }
        public string? ReleaseUrl { get; set; }
        public DateTime? PublishedUtc { get; set; }
        public bool CheckSucceeded { get; set; }
        /// <summary>Machine-readable discovery truth: verified-release, unknown-not-found-or-inaccessible,
        /// authentication-rejected, forbidden-or-rate-limited, invalid-release-metadata, invalid-installed-version, timeout,
        /// transport-or-validation-error or http-error.</summary>
        public string DiscoveryState { get; set; } = "not-checked";
        public bool DiscoveryAuthenticated { get; set; }
        public bool UpdateAvailable { get; set; }
        public string Message { get; set; } = string.Empty;
        public bool SecureInstallerReady { get; set; }
        public string SecureInstallerMessage { get; set; } = string.Empty;
        public string? InstallerAssetName { get; set; }
        public string? InstallerAssetApiUrl { get; set; }
        public string? SourceCommit { get; set; }
        public SignedAppUpdateManifest? SignedManifest { get; set; }
        /// <summary>The exact already-verified detached envelope. It is persisted only temporarily
        /// beside the downloaded MSI so the elevated helper can authenticate it independently.</summary>
        public string? SignedEnvelopeJson { get; set; }
    }

    public sealed class AppUpdateDownloadProgress
    {
        public long BytesDownloaded { get; set; }
        public long TotalBytes { get; set; }
        public int Percent => TotalBytes <= 0 ? 0 : (int)Math.Clamp(BytesDownloaded * 100L / TotalBytes, 0, 100);
    }
}