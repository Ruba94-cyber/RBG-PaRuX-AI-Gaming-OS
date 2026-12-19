using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

public sealed class ManagedModelUpdateInstallRequest
{
    public ManagedAiAssetIdentity Asset { get; set; } = new(ManagedAiAssetKind.Model, string.Empty, string.Empty);
}

public sealed class ManagedModelUpdateInstallJobStatus
{
    public string Id { get; set; } = string.Empty;
    public ManagedAiAssetIdentity Asset { get; set; } = new(ManagedAiAssetKind.Model, string.Empty, string.Empty);
    public string State { get; set; } = "queued";
    public long BytesDownloaded { get; set; }
    public long TotalBytes { get; set; }
    public string? StagedFilePath { get; set; }
    public string? InstalledVersion { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// Update Center install job. Hugging Face model updates are downloaded SHA-verified side-by-side;
/// the Windows ML TensorRT-RTX performance pack is delegated to the OS-owned certified provider
/// lifecycle. Neither path promotes the candidate into active inference: successful work ends as
/// STAGED/READY_TO_PROMOTE and the previous production engine/model remains authoritative.
/// </summary>
public sealed class ManagedModelUpdateInstallJobService : IDisposable
{
    private sealed class Entry
    {
        public readonly object Gate = new();
        public readonly ManagedModelUpdateInstallJobStatus Status;
        public readonly CancellationTokenSource Cancellation = new();
        public readonly RuntimeDependencyInternetAdmission? Internet;
        public readonly ManagedAiUpdateRecord? ReviewedModelPlan;
        public ManagedAiUpdateRecord? OwnedModelPlan;
        public Entry(ManagedModelUpdateInstallJobStatus status, RuntimeDependencyInternetAdmission? internet,
            ManagedAiUpdateRecord? reviewedModelPlan)
            => (Status, Internet, ReviewedModelPlan) = (status, internet, reviewedModelPlan);
    }

    private static readonly HttpClient SharedHttp = CreateHttp();
    private readonly ManagedAiUpdateStore _updates;
    private readonly ManagedModelRevisionStore _revisions;
    private readonly HttpClient _http;
    private readonly WindowsMlPerformancePackService _windowsMl;
    private readonly InternetSettingsService _internet;
    private readonly ConcurrentDictionary<string, Entry> _jobs = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ManagedModelUpdateInstallJobService(
        ManagedAiUpdateStore? updates = null,
        ManagedModelRevisionStore? revisions = null,
        HttpClient? httpClient = null,
        WindowsMlPerformancePackService? windowsMl = null,
        InternetSettingsService? internet = null)
    {
        _updates = updates ?? new ManagedAiUpdateStore();
        _revisions = revisions ?? new ManagedModelRevisionStore();
        _http = httpClient ?? SharedHttp;
        _windowsMl = windowsMl ?? new WindowsMlPerformancePackService();
        _internet = internet ?? new InternetSettingsService();
    }

    public ManagedModelUpdateInstallJobStatus Start(ManagedAiAssetIdentity asset)
    {
        ValidateInstallableAsset(asset);
        ManagedAiUpdateRecord record = _updates.Find(asset)
            ?? throw new InvalidOperationException("Run Update Check before installing this managed update.");
        if (record.State is not (ManagedAiUpdateState.Available or ManagedAiUpdateState.Failed
            or ManagedAiUpdateState.Cancelled or ManagedAiUpdateState.Dismissed))
            throw new InvalidOperationException("This managed update is already being processed, staged, or installed.");

        RuntimeDependencyInternetAdmission? internet = null;
        if (asset.Kind == ManagedAiAssetKind.Model)
        {
            if (string.IsNullOrWhiteSpace(record.SourceUri) || string.IsNullOrWhiteSpace(record.ExpectedSha256))
                throw new InvalidOperationException("Model update lacks an authenticated source URI/SHA-256 and cannot be installed automatically.");
            _ = ValidateSource(record);
            internet = RuntimeDependencyInternetAdmission.Capture(_internet)
                ?? throw new InvalidOperationException("Model update download requires the current Internet permission.");
        }

        var status = new ManagedModelUpdateInstallJobStatus
        {
            Id = Guid.NewGuid().ToString("N"),
            Asset = asset,
            State = "queued",
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };
        var entry = new Entry(status, internet, asset.Kind == ManagedAiAssetKind.Model ? record : null);
        _jobs[status.Id] = entry;
        _ = Task.Run(() => RunAsync(entry));
        return Clone(status);
    }

    public ManagedModelUpdateInstallJobStatus? Get(string id) =>
        _jobs.TryGetValue(id, out Entry? entry) ? Snapshot(entry) : null;

    public bool Cancel(string id)
    {
        if (!_jobs.TryGetValue(id, out Entry? entry)) return false;
        lock (entry.Gate)
        {
            if (entry.Status.State is "completed" or "failed" or "cancelled") return false;
            entry.Cancellation.Cancel();
            return true;
        }
    }

    private async Task RunAsync(Entry entry)
    {
        bool acquired = false;
        try
        {
            using CancellationTokenSource? linked = entry.Internet is { } admission
                ? CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token, admission.Epoch)
                : null;
            CancellationToken work = linked?.Token ?? entry.Cancellation.Token;
            await _gate.WaitAsync(work).ConfigureAwait(false);
            acquired = true;
            if (IsWindowsMlTensorRt(entry.Status.Asset))
                await RunWindowsMlAsync(entry, work).ConfigureAwait(false);
            else
                await RunModelAsync(entry, work).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryFinishFailedOperation(entry, ManagedAiUpdateState.Cancelled, "Managed update cancelled.");
            Set(entry, "cancelled");
        }
        catch (Exception ex)
        {
            TryFinishFailedOperation(entry, ManagedAiUpdateState.Failed, "Managed update failed: " + ex.Message);
            lock (entry.Gate)
            {
                entry.Status.State = "failed";
                entry.Status.Error = ex.Message;
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
        }
        finally
        {
            if (acquired) _gate.Release();
        }
    }

    private async Task RunModelAsync(Entry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ManagedAiUpdateRecord reviewed = entry.ReviewedModelPlan
            ?? throw new InvalidOperationException("The reviewed model update is unavailable.");
        const string changed = "The reviewed model update changed. Check Update Center before retrying.";
        ManagedAiUpdateRecord owned = _updates.TransitionExactModelPlan(reviewed, ManagedAiUpdateState.Downloading,
            "Downloading model update side-by-side…") ?? throw new InvalidOperationException(changed);
        entry.OwnedModelPlan = owned;
        Set(entry, "downloading");

        string staged = await DownloadAndStageAsync(entry, owned, ct).ConfigureAwait(false);
        lock (entry.Gate)
        {
            ct.ThrowIfCancellationRequested();
            // The verified side-by-side bytes belong to this operation, not a
            // superseding proposal. Publish completion only after the durable CAS.
            if (_updates.TransitionExactModelPlan(owned, ManagedAiUpdateState.Staged,
                "Model update downloaded and SHA-256 verified side-by-side at " + Path.GetFileName(staged)
                    + ". The previous model remains untouched until promotion.") is null)
                throw new InvalidOperationException(changed);
            entry.OwnedModelPlan = null;
            entry.Status.State = "completed";
            entry.Status.StagedFilePath = staged;
            entry.Status.InstalledVersion = owned.SourceRevision ?? owned.AvailableVersion;
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
    }

    private async Task RunWindowsMlAsync(Entry entry, CancellationToken ct)
    {
        _updates.Transition(
            entry.Status.Asset,
            ManagedAiUpdateState.Downloading,
            "Asking Windows ML to make the certified TensorRT-RTX performance pack ready…");
        Set(entry, "installing-system-pack");

        WindowsMlPerformancePackStatus status = await _windowsMl.EnsureTensorRtRtxAsync(ct).ConfigureAwait(false);
        if (!status.TensorRtRtxReady)
            throw new InvalidOperationException(status.Error ?? "TensorRT-RTX did not become Ready.");

        string version = status.TensorRtRtxFingerprint
            ?? status.TensorRtRtxLibraryFileVersion
            ?? "windowsml-ready";
        _updates.Transition(
            entry.Status.Asset,
            ManagedAiUpdateState.Staged,
            "Windows ML made TensorRT-RTX Ready; PaRuX is recording the installed provider identity.");
        _updates.Transition(
            entry.Status.Asset,
            ManagedAiUpdateState.Verifying,
            "TensorRT-RTX provider readiness and library fingerprint verified through the PaRuX Windows ML worker.");
        _updates.Transition(
            entry.Status.Asset,
            ManagedAiUpdateState.ReadyToPromote,
            "TensorRT-RTX is installed and Ready but remains inactive until it passes PaRuX Engine Race.",
            installedVersion: version);

        lock (entry.Gate)
        {
            entry.Status.State = "completed";
            entry.Status.StagedFilePath = status.TensorRtRtxLibraryPath;
            entry.Status.InstalledVersion = version;
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
    }

    private async Task<string> DownloadAndStageAsync(
        Entry entry,
        ManagedAiUpdateRecord update,
        CancellationToken ct)
    {
        Uri source = ValidateSource(update);
        RuntimeDependencyInternetAdmission admission = entry.Internet
            ?? throw new InvalidOperationException("Model update has no original Internet admission.");
        ct.ThrowIfCancellationRequested();
        if (!admission.IsCurrent)
            throw new InvalidOperationException("Model update Internet permission changed before staging.");
        string originalName = update.Asset.VariantId!;
        string expected = update.ExpectedSha256!.ToLowerInvariant();
        string revisionToken = SafeRevisionToken(update.SourceRevision ?? update.AvailableVersion);
        string stagedName = BuildStagedFileName(originalName, revisionToken, expected);
        Directory.CreateDirectory(ModelDownloadService.ModelsDirectory);
        string destination = Path.Combine(ModelDownloadService.ModelsDirectory, stagedName);
        string partial = destination + "." + entry.Status.Id + ".partial";

        if (HasStagedDestination(destination))
        {
            RequireOrdinaryLocalModelPath(destination);
            await using FileStream existing = File.OpenRead(destination);
            string existingHash = Convert.ToHexString(await SHA256.HashDataAsync(existing, ct).ConfigureAwait(false)).ToLowerInvariant();
            if (string.Equals(existingHash, expected, StringComparison.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                return admission.Start(() => _updates.RunExactModelPlanHandoff(update, () =>
                {
                    ct.ThrowIfCancellationRequested();
                    // A previous attempt may have moved the verified file but failed
                    // before recording its revision. Reconcile only for the current plan.
                    SaveStagedRevision(update, stagedName, expected, existing.Length,
                        File.GetLastWriteTimeUtc(existing.SafeFileHandle));
                    return destination;
                }));
            }
            throw new InvalidDataException("A staged model file with the target name already exists but has a different SHA-256.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        using HttpResponseMessage response = await admission.Start(() =>
            _updates.StartExactModelPlanDownload(update, () =>
                _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct))).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        ValidateFinalDownloadHost(response.RequestMessage?.RequestUri);
        long? total = response.Content.Headers.ContentLength;
        if (total is <= 0)
            throw new InvalidDataException("Model update returned an empty or invalid Content-Length.");
        AiStorageBudgetStatus budget = await AiStorageBudget.GetStatusAsync(total ?? 0).ConfigureAwait(false);
        if (!budget.WithinBudget || budget.QuotaHeadroomBytes is not { } headroom || headroom <= 0)
            throw new InvalidOperationException("Model update would exceed PaRuX's AI storage budget.");
        ct.ThrowIfCancellationRequested();
        lock (entry.Gate) { entry.Status.TotalBytes = total ?? 0; entry.Status.UpdatedUtc = DateTime.UtcNow; }

        bool ownsPartial = false;
        try
        {
            await using Stream sourceStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsPartial = true;
                string actual = await CopyModelUpdateBodyAsync(sourceStream, target, total, headroom, bytes =>
                {
                    lock (entry.Gate)
                    {
                        entry.Status.BytesDownloaded = bytes;
                        entry.Status.UpdatedUtc = DateTime.UtcNow;
                    }
                }, ct).ConfigureAwait(false);
                await target.FlushAsync(ct).ConfigureAwait(false);
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                    throw new InvalidDataException("Model update failed SHA-256 verification; staged bytes were discarded.");
            }
            ct.ThrowIfCancellationRequested();
            _ = admission.Start(() => _updates.RunExactModelPlanHandoff(update, () =>
            {
                ct.ThrowIfCancellationRequested();
                File.Move(partial, destination, overwrite: false);
                ownsPartial = false;
                var info = new FileInfo(destination);
                SaveStagedRevision(update, stagedName, expected, info.Length, info.LastWriteTimeUtc);
                return true;
            }));
        }
        catch
        {
            if (ownsPartial) { try { File.Delete(partial); } catch { } }
            throw;
        }
        return destination;
    }

    internal static async Task<string> CopyModelUpdateBodyAsync(Stream source, Stream target,
        long? declaredBytes, long quotaHeadroomBytes, Action<long> report, CancellationToken ct)
    {
        if (quotaHeadroomBytes <= 0 || declaredBytes is <= 0 || declaredBytes > quotaHeadroomBytes)
            throw new InvalidDataException("Model update lacks an admissible byte budget.");
        long ceiling = declaredBytes ?? quotaHeadroomBytes;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1024 * 1024];
        long downloaded = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Read no more than the remaining allowance plus one byte, so an
            // overrun is detected before more bytes are written to the partial.
            long remaining = ceiling - downloaded;
            int requestBytes = remaining >= buffer.Length ? buffer.Length : (int)remaining + 1;
            int read = await source.ReadAsync(buffer.AsMemory(0, requestBytes), ct).ConfigureAwait(false);
            if (read == 0) break;
            if (read > remaining)
                throw new InvalidDataException(declaredBytes is not null
                    ? "Model update exceeded its declared Content-Length."
                    : "Model update would exceed PaRuX's AI storage budget.");
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            sha.AppendData(buffer, 0, read);
            downloaded += read;
            report(downloaded);
        }
        ct.ThrowIfCancellationRequested();
        if (downloaded == 0 || declaredBytes is { } exact && downloaded != exact)
            throw new InvalidDataException("Model update was empty or did not match Content-Length.");
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    // File.Exists hides directories, inaccessible entries and some aliases. Only
    // an explicitly absent name may enter the existing owner-approved fresh-download path.
    private static bool HasStagedDestination(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static void RequireOrdinaryLocalModelPath(string path)
    {
        // Use before opening existing model bytes. This is a bounded metadata
        // observation, not a guarantee against concurrent pathname replacement.
        string fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType
                is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory))
            throw new InvalidDataException("An existing managed model must be on an ordinary local volume.");

        var ancestors = new Stack<string>();
        for (string? directory = Path.GetDirectoryName(fullPath); directory is not null;
            directory = Path.GetDirectoryName(directory))
            ancestors.Push(directory);
        while (ancestors.TryPop(out string? directory))
            if (!GuidedMediaCheckpointIdentity.IsOrdinaryLocalDirectory(directory))
                throw new InvalidDataException("An existing managed model must be in an ordinary local folder.");
        if (!GuidedMediaCheckpointIdentity.IsOrdinaryLocalFile(fullPath))
            throw new InvalidDataException("An existing managed model is not an ordinary local file.");
    }

    private void SaveStagedRevision(ManagedAiUpdateRecord update, string stagedName, string expected,
        long sizeBytes, DateTime lastWriteTimeUtc)
    {
        _revisions.Save(new ManagedModelRevisionRecord
        {
            FileName = stagedName,
            RepoId = update.Asset.AssetId,
            RepoRevision = update.SourceRevision ?? update.AvailableVersion,
            LocalSha256 = expected,
            UpstreamArtifactSha256 = expected,
            SizeBytes = sizeBytes,
            LastWriteTimeUtc = lastWriteTimeUtc
        });
    }

    internal static string BuildStagedFileName(string originalName, string revisionToken, string sha256)
    {
        string extension = Path.GetExtension(originalName);
        string stem = Path.GetFileNameWithoutExtension(originalName);
        string suffix = "__parux_" + revisionToken + "_" + sha256[..12];
        int maxStem = Math.Max(8, 230 - extension.Length - suffix.Length);
        if (stem.Length > maxStem) stem = stem[..maxStem];
        return stem + suffix + extension;
    }

    private static Uri ValidateSource(ManagedAiUpdateRecord update)
    {
        if (!Uri.TryCreate(update.SourceUri, UriKind.Absolute, out Uri? uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "huggingface.co", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("Model update source must be an HTTPS huggingface.co resolve URL.");
        string prefix = "/" + update.Asset.AssetId + "/resolve/";
        string decoded = Uri.UnescapeDataString(uri.AbsolutePath);
        if (!decoded.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Model update source is outside the declared Hugging Face repository.");
        if (!string.Equals(Path.GetFileName(decoded), update.Asset.VariantId, StringComparison.Ordinal))
            throw new InvalidDataException("Model update source filename does not match the discovered variant.");
        ModelDownloadProvenance? provenance = ModelDownloadProvenanceManifestStore.Get(
            ModelDownloadService.ModelsDirectory, update.Asset.VariantId!);
        ValidateRecordedPublisherSource(update, uri, provenance);
        return uri;
    }

    internal static void ValidateRecordedPublisherSource(
        ManagedAiUpdateRecord update, Uri source, ModelDownloadProvenance? provenance)
    {
        if (update.UserManaged)
            throw new InvalidDataException("User-managed model updates cannot be staged automatically.");
        if (update.Asset.VariantId is { } variant && GgufFileNaming.TryParseSplitPart(variant, out _))
            throw new InvalidDataException("Split model updates require a verified whole set.");
        string revision = ModelRevisionIdentity.Normalize(update.SourceRevision)
            ?? throw new InvalidDataException("The saved model update has no immutable publisher revision. Check again before staging.");
        string revisionPrefix = "/" + update.Asset.AssetId + "/resolve/" + revision + "/";
        if (!source.AbsolutePath.StartsWith(revisionPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("The model update URL does not match the saved publisher revision. Check again before staging.");
        if (string.IsNullOrWhiteSpace(provenance?.RepoFilePath))
        {
            // Old installs retain only repository + basename, but the saved
            // offer must still name one exact publisher object and digest.
            string repoPath = Uri.UnescapeDataString(source.AbsolutePath[revisionPrefix.Length..]);
            if (!VerifiedDownload.IsValidSha256(update.ExpectedSha256)
                || !ModelDiscoveryIdentity.IsSafeRepoId(update.Asset.AssetId)
                || !ModelDiscoveryIdentity.IsSafeRepoFilePath(repoPath)
                || !string.Equals(repoPath[(repoPath.LastIndexOf('/') + 1)..], update.Asset.VariantId, StringComparison.Ordinal)
                || !string.Equals(source.OriginalString,
                    ModelDiscoveryIdentity.PinnedUrl(update.Asset.AssetId, revision, repoPath), StringComparison.Ordinal))
                throw new InvalidDataException("The saved model update lacks an exact publisher URL or digest. Check again before staging.");
            return;
        }
        if (!string.Equals(provenance.RepoId, update.Asset.AssetId, StringComparison.Ordinal)
            || !ModelDiscoveryIdentity.IsSafeRepoFilePath(provenance.RepoFilePath))
            throw new InvalidDataException("The update does not match the installed publisher identity.");
        string expected = HuggingFaceManagedModelUpdateSource.BuildResolveUrl(
            update.Asset.AssetId, revision, provenance.RepoFilePath);
        if (!string.Equals(source.AbsoluteUri, new Uri(expected).AbsoluteUri, StringComparison.Ordinal))
            throw new InvalidDataException("The update does not match the installed publisher file path.");
    }

    private static void ValidateFinalDownloadHost(Uri? uri)
    {
        if (uri == null || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Model update download ended outside HTTPS.");
        string host = uri.Host.ToLowerInvariant();
        bool allowed = host == "huggingface.co"
            || host.EndsWith(".huggingface.co", StringComparison.Ordinal)
            || host == "cdn-lfs.hf.co" || host.EndsWith(".hf.co", StringComparison.Ordinal)
            || host.EndsWith(".xethub.hf.co", StringComparison.Ordinal);
        if (!allowed) throw new InvalidDataException("Model update redirected outside trusted Hugging Face download infrastructure.");
    }

    private static string SafeRevisionToken(string value)
    {
        string token = new string(value.Where(char.IsLetterOrDigit).Take(16).ToArray()).ToLowerInvariant();
        return token.Length > 0 ? token : "revision";
    }

    private static void ValidateInstallableAsset(ManagedAiAssetIdentity asset)
    {
        if (asset.Kind == ManagedAiAssetKind.Model)
        {
            if (string.IsNullOrWhiteSpace(asset.AssetId) || string.IsNullOrWhiteSpace(asset.VariantId))
                throw new InvalidDataException("A managed model update asset with repo id and variant id is required.");
            HuggingFaceManagedModelUpdateSource.ValidateRepoId(asset.AssetId);
            return;
        }
        if (IsWindowsMlTensorRt(asset)) return;
        throw new InvalidDataException("This Update Center asset kind does not have an automatic installer.");
    }

    private static bool IsWindowsMlTensorRt(ManagedAiAssetIdentity asset) =>
        asset.Kind == ManagedAiAssetKind.InferenceEngine
        && string.Equals(asset.AssetId, WindowsMlPerformancePackService.TensorRtEngineId, StringComparison.OrdinalIgnoreCase);

    private void TryFinishFailedOperation(Entry entry, ManagedAiUpdateState state, string message)
    {
        try
        {
            if (entry.Status.Asset.Kind != ManagedAiAssetKind.Model) _updates.Transition(entry.Status.Asset, state, message);
            else if (entry.OwnedModelPlan is { } owned) _updates.TransitionExactModelPlan(owned, state, message);
        }
        catch { }
    }

    private static void Set(Entry entry, string state)
    {
        lock (entry.Gate)
        {
            entry.Status.State = state;
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
    }

    private static ManagedModelUpdateInstallJobStatus Snapshot(Entry entry)
    {
        lock (entry.Gate) return Clone(entry.Status);
    }

    private static ManagedModelUpdateInstallJobStatus Clone(ManagedModelUpdateInstallJobStatus value) => new()
    {
        Id = value.Id,
        Asset = value.Asset,
        State = value.State,
        BytesDownloaded = value.BytesDownloaded,
        TotalBytes = value.TotalBytes,
        StagedFilePath = value.StagedFilePath,
        InstalledVersion = value.InstalledVersion,
        Error = value.Error,
        CreatedUtc = value.CreatedUtc,
        UpdatedUtc = value.UpdatedUtc
    };

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromHours(4) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PaRuX-ModelUpdate/1.0");
        return http;
    }

    public void Dispose()
    {
        foreach (Entry entry in _jobs.Values)
        {
            try { entry.Cancellation.Cancel(); } catch { }
            entry.Cancellation.Dispose();
        }
        _gate.Dispose();
    }
}
