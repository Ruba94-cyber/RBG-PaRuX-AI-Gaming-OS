using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>
/// Update source for one existing PaRuX-managed Hugging Face model file. It compares the real
/// local SHA-256 to the current LFS SHA-256 for the same upstream file. Repo revision alone is not
/// enough to call a model update: a README-only commit must not make PaRuX redownload a 20 GB GGUF.
/// </summary>
public sealed class HuggingFaceManagedModelUpdateSource : IManagedAiUpdateSource
{
    private const int MaximumSnapshotBytes = 6 * 1024 * 1024;
    private static readonly HttpClient SharedHttp = CreateHttp();
    private readonly ManagedModelInfo _model;
    private readonly ManagedModelRevisionStore _revisions;
    private readonly HttpClient _http;
    private readonly InternetSettingsService _internet;
    private readonly CancellationToken? _expectedInternetEpoch;
    private readonly ModelDownloadProvenance? _installedPublisherPin;
    private readonly bool _ownershipReadable;

    public HuggingFaceManagedModelUpdateSource(
        ManagedModelInfo model,
        ManagedModelRevisionStore? revisions = null,
        HttpClient? httpClient = null,
        InternetSettingsService? internet = null,
        CancellationToken? expectedInternetEpoch = null)
        : this(model, revisions, httpClient, internet, expectedInternetEpoch, model.Provenance, ownershipReadable: true)
    {
    }

    internal HuggingFaceManagedModelUpdateSource(
        ManagedModelInfo model, ManagedModelRevisionStore? revisions, HttpClient? httpClient,
        InternetSettingsService? internet, CancellationToken? expectedInternetEpoch,
        ModelDownloadProvenance? installedPublisherPin, bool ownershipReadable)
    {
        if (string.IsNullOrWhiteSpace(model.RepoId))
            throw new ArgumentException("A managed model RepoId is required for update discovery.", nameof(model));
        ValidateRepoId(model.RepoId);
        _model = model;
        _installedPublisherPin = installedPublisherPin;
        _ownershipReadable = ownershipReadable;
        _revisions = revisions ?? new ManagedModelRevisionStore();
        _http = httpClient ?? SharedHttp;
        _internet = internet ?? new InternetSettingsService();
        _expectedInternetEpoch = expectedInternetEpoch;
        Asset = new ManagedAiAssetIdentity(
            ManagedAiAssetKind.Model,
            model.RepoId,
            string.IsNullOrWhiteSpace(model.Alias) ? model.FileName : model.Alias!,
            VariantId: model.FileName,
            EngineId: LocalInferenceEngineRegistry.LlamaCppCudaId);
    }

    public ManagedAiAssetIdentity Asset { get; }

    public async Task<ManagedAiUpdateCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        if (_model.SplitSet is not null || GgufFileNaming.TryParseSplitPart(_model.FileName, out _))
            return NoUpdate("Split model updates require a verified whole set.");
        if (!_ownershipReadable)
            return NoUpdate("The installed publisher identity is unreadable; check ownership before checking for updates.");
        if (_installedPublisherPin is { } pin
            && (!string.Equals(pin.RepoId, _model.RepoId, StringComparison.Ordinal)
                || !ModelDiscoveryIdentity.IsSafeRepoFilePath(pin.RepoFilePath)))
            return NoUpdate("The installed publisher identity does not match the recorded repository and file path.");
        if (!File.Exists(_model.FilePath))
            return NoUpdate("The managed model file no longer exists.");
        RuntimeDependencyInternetAdmission? admission =
            RuntimeDependencyInternetAdmission.Capture(_internet, _expectedInternetEpoch);
        if (admission is null)
            return NoUpdate("Current Internet permission is required for an online update check.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, admission.Epoch);
        try
        {
            return await CheckWithAdmissionAsync(admission, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException
            && !cancellationToken.IsCancellationRequested && !admission.IsCurrent)
        {
            return NoUpdate("Internet permission changed; online update check deferred.");
        }
    }

    private async Task<ManagedAiUpdateCheckResult> CheckWithAdmissionAsync(
        RuntimeDependencyInternetAdmission admission, CancellationToken cancellationToken)
    {
        Snapshot snapshot = await GetSnapshotAsync(_model.RepoId!, admission, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        List<SnapshotFile> sameBasename = snapshot.Files
            .Where(file => string.Equals(Path.GetFileName(file.Path.Replace('\\', '/')), _model.FileName, StringComparison.Ordinal))
            .ToList();
        // A known publisher path is authoritative, even when only one basename remains.
        // Repository paths are case-sensitive; a different directory is a different variant.
        if (_installedPublisherPin is { } installedPin)
            sameBasename = sameBasename
                .Where(file => string.Equals(file.Path.Replace('\\', '/'), installedPin.RepoFilePath, StringComparison.Ordinal))
                .ToList();
        if (sameBasename.Count != 1)
            return NoUpdate(sameBasename.Count == 0
                ? "The installed variant no longer exists in the upstream repository."
                : "Multiple upstream files share this basename; PaRuX will not guess which artifact is installed.");

        // A declared object hash cannot turn a writable branch or a missing
        // publisher revision into an exact, reviewable source identity.
        string revision = ModelRevisionIdentity.Normalize(snapshot.Revision)
            ?? throw new InvalidDataException("The selected publisher file has no immutable repository revision; update status remains unverified.");
        SnapshotFile upstream = sameBasename[0];
        // Do not collapse publisher file paths into URL aliases, or attest
        // installed bytes against a row that cannot name an exact upstream object.
        if (!ModelDiscoveryIdentity.IsSafeRepoFilePath(upstream.Path))
            throw new InvalidDataException("The selected publisher file has no exact repository path; update status remains unverified.");
        string source = ModelDiscoveryIdentity.PinnedUrl(_model.RepoId!, revision, upstream.Path);
        long? upstreamSize = ReconcilePublisherSize(upstream);
        string? upstreamDigest = ReconcileLfsSha256(upstream.Lfs);
        if (string.IsNullOrWhiteSpace(upstreamDigest))
            return NoUpdate("Hugging Face did not expose an LFS SHA-256 for this variant; update status remains unverified.");

        // Only this explicit update check rehashes the managed local file. A
        // saved size/timestamp is not evidence that the cached digest still applies.
        string localPath = Path.GetFullPath(_model.FilePath);
        const string changed = "The installed model changed or is unavailable; update status remains unverified.";
        cancellationToken.ThrowIfCancellationRequested();
        ManagedModelUpdateInstallJobService.RequireOrdinaryLocalModelPath(localPath);
        var selected = new FileInfo(localPath);
        long size = selected.Length;
        DateTime writeUtc = selected.LastWriteTimeUtc;
        DateTime createdUtc = selected.CreationTimeUtc;
        if (size <= 0 || size != _model.SizeBytes || Path.GetFileName(localPath) != _model.FileName
            || (_model.LastWriteTimeUtc != default && writeUtc != _model.LastWriteTimeUtc))
            throw new InvalidDataException(changed);
        await using var input = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        RequireCurrentLocalObservation();
        string localSha = Convert.ToHexString(
            await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
        RequireCurrentLocalObservation();
        if (_installedPublisherPin is { IntegrityStatus: "verified" } pin
            && (ModelDiscoveryIdentity.NormalizeSha256(pin.ExpectedSha256) != localSha
                || ModelDiscoveryIdentity.NormalizeSha256(pin.ComputedSha256) != localSha))
            throw new InvalidDataException("The installed model no longer matches its saved publisher digest; update status remains unverified.");

        string upstreamSha = upstreamDigest;
        bool currentArtifact = string.Equals(localSha, upstreamSha, StringComparison.OrdinalIgnoreCase);
        if (currentArtifact && upstreamSize is { } declared && size != declared)
            throw new InvalidDataException("The selected publisher size contradicts the local artifact with the same SHA-256; update status remains unverified.");
        ManagedModelRevisionRecord? cached = _revisions.Find(_model.FileName, _model.RepoId!);
        string? knownLocalRevision = cached is { } previous && previous.SizeBytes == size
            && string.Equals(previous.LocalSha256, localSha, StringComparison.OrdinalIgnoreCase)
            ? ModelRevisionIdentity.Normalize(previous.RepoRevision) : null;
        ManagedModelRevisionRecord stored = admission.Start(() =>
        {
            RequireCurrentLocalObservation();
            return _revisions.Save(new ManagedModelRevisionRecord
            {
                FileName = _model.FileName,
                RepoId = _model.RepoId!,
                RepoRevision = currentArtifact ? revision : knownLocalRevision,
                LocalSha256 = localSha,
                UpstreamArtifactSha256 = upstreamSha,
                SizeBytes = size,
                LastWriteTimeUtc = writeUtc
            });
        });

        void RequireCurrentLocalObservation()
        {
            cancellationToken.ThrowIfCancellationRequested();
            ManagedModelUpdateInstallJobService.RequireOrdinaryLocalModelPath(localPath);
            var current = new FileInfo(localPath);
            if (current.Length != size || current.LastWriteTimeUtc != writeUtc || current.CreationTimeUtc != createdUtc
                || input.Length != size || File.GetLastWriteTimeUtc(input.SafeFileHandle) != writeUtc
                || File.GetCreationTimeUtc(input.SafeFileHandle) != createdUtc)
                throw new InvalidDataException(changed);
            // Windows read sharing denies ordinary writes/deletes under this
            // handle. On Linux require the held descriptor to still name this file.
            if (OperatingSystem.IsLinux())
            {
                string fd = "/proc/self/fd/" + input.SafeFileHandle.DangerousGetHandle().ToInt64()
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!string.Equals(new FileInfo(fd).LinkTarget, localPath, StringComparison.Ordinal))
                    throw new InvalidDataException(changed);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!admission.IsCurrent)
            return NoUpdate("Internet permission changed; online update check deferred.");

        if (currentArtifact)
            return NoUpdate("Installed artifact matches the current upstream LFS SHA-256.", revision);

        string installed = !string.IsNullOrWhiteSpace(stored.RepoRevision)
            ? stored.RepoRevision!
            : "artifact:" + localSha[..12];
        return new ManagedAiUpdateCheckResult(
            Asset,
            UpdateAvailable: true,
            InstalledVersion: installed,
            AvailableVersion: revision,
            SourceRevision: revision,
            SourceUri: source,
            ExpectedSha256: upstreamSha,
            Message: "The installed model artifact differs from the current upstream variant. PaRuX can stage the new revision side-by-side before promotion.");
    }

    private ManagedAiUpdateCheckResult NoUpdate(string message, string? installedVersion = null) => new(
        Asset,
        UpdateAvailable: false,
        InstalledVersion: installedVersion,
        AvailableVersion: null,
        SourceRevision: null,
        SourceUri: null,
        ExpectedSha256: null,
        Message: message);

    private async Task<Snapshot> GetSnapshotAsync(string repoId,
        RuntimeDependencyInternetAdmission admission, CancellationToken ct)
    {
        var uri = new Uri("https://huggingface.co/api/models/" + repoId + "?blobs=true");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("PaRuX-ModelUpdate/1.0");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_http.Timeout != Timeout.InfiniteTimeSpan) budget.CancelAfter(_http.Timeout);
        using HttpResponseMessage response = await admission.Start(() =>
            _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token)).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range")
            || response.RequestMessage?.RequestUri is { } finalUri && finalUri != uri)
            throw new InvalidDataException("A whole publisher metadata response is required for update review.");
        long? advertisedLength = response.Content.Headers.ContentLength;
        if (advertisedLength > MaximumSnapshotBytes)
            throw new InvalidDataException("The publisher metadata exceeds the update review limit.");

        await using Stream stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[32 * 1024];
        while (true)
        {
            int read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length,
                MaximumSnapshotBytes + 1 - (int)buffer.Length)), budget.Token).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length > MaximumSnapshotBytes - read)
                throw new InvalidDataException("The publisher metadata exceeds the update review limit.");
            buffer.Write(chunk, 0, read);
        }
        if (advertisedLength.HasValue && advertisedLength.Value != buffer.Length)
            throw new InvalidDataException("The publisher metadata length could not be verified.");
        buffer.Position = 0;
        HfInfo? info = await JsonSerializer.DeserializeAsync<HfInfo>(buffer, JsonOptions, budget.Token).ConfigureAwait(false);
        if (info == null) throw new InvalidDataException("Hugging Face returned empty model metadata.");
        // An unauthenticated update check cannot review a newly restricted
        // publisher artifact, even if its API response still describes files.
        if (info.Private == true || info.Gated.ValueKind
            is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False))
            throw new InvalidDataException("The selected publisher repository is restricted or its access is unverified.");

        var files = (info.Siblings ?? new())
            .Select(sibling => new SnapshotFile(
                sibling.RFilename,
                sibling.Size,
                sibling.Lfs))
            .ToList();
        return new Snapshot(info.Sha, files);
    }

    internal static string BuildResolveUrl(string repoId, string revision, string repoPath)
    {
        ValidateRepoId(repoId);
        if (string.IsNullOrWhiteSpace(revision) || revision.Length > 100 || revision.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')))
            throw new InvalidDataException("Hugging Face revision contains unsupported characters.");
        string[] segments = repoPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
            throw new InvalidDataException("Hugging Face model path is unsafe.");
        return "https://huggingface.co/" + repoId + "/resolve/" + Uri.EscapeDataString(revision)
            + "/" + string.Join('/', segments.Select(Uri.EscapeDataString));
    }

    internal static void ValidateRepoId(string repoId)
    {
        string[] parts = (repoId ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts.Any(part => part.Length is < 1 or > 100
            || part is "." or ".."
            || part.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'))))
            throw new InvalidDataException("Hugging Face repo id must be a safe owner/repository pair.");
    }

    private static long? ReconcilePublisherSize(SnapshotFile file)
    {
        long? artifact = file.Size;
        long? lfs = file.Lfs?.Size;
        if (artifact is <= 0 || lfs is <= 0
            || (artifact.HasValue && lfs.HasValue && artifact.Value != lfs.Value))
            throw new InvalidDataException("The selected publisher file has contradictory or invalid sizes; update status remains unverified.");
        return artifact ?? lfs;
    }

    private static string? ReconcileLfsSha256(HfLfs? lfs)
    {
        if (lfs is null) return null;
        string? sha256 = NormalizeSha(lfs.Sha256);
        string? oid = NormalizeSha(lfs.Oid);
        // Both properties describe the same selected Git LFS object. A bad or
        // different declaration cannot be resolved by preferring one property.
        if (lfs.Sha256 is not null && lfs.Oid is not null
            && (sha256 is null || oid is null || sha256 != oid))
            throw new InvalidDataException("The selected publisher file has contradictory or invalid LFS digests; update status remains unverified.");
        return sha256 ?? oid;
    }

    private static string? NormalizeSha(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string sha = value.Trim();
        if (sha.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) sha = sha[7..];
        return sha.Length == 64 && sha.All(Uri.IsHexDigit) ? sha.ToLowerInvariant() : null;
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PaRuX-ModelUpdate/1.0");
        return http;
    }

    private sealed record Snapshot(string? Revision, List<SnapshotFile> Files);
    private sealed record SnapshotFile(string Path, long? Size, HfLfs? Lfs);

    private sealed class HfInfo
    {
        [JsonPropertyName("sha")] public string? Sha { get; set; }
        [JsonPropertyName("private")] public bool? Private { get; set; }
        [JsonPropertyName("gated")] public JsonElement Gated { get; set; }
        [JsonPropertyName("siblings")] public List<HfSibling>? Siblings { get; set; }
    }

    private sealed class HfSibling
    {
        [JsonPropertyName("rfilename")] public string RFilename { get; set; } = string.Empty;
        [JsonPropertyName("size")] public long? Size { get; set; }
        [JsonPropertyName("lfs")] public HfLfs? Lfs { get; set; }
    }

    private sealed class HfLfs
    {
        [JsonPropertyName("size")] public long? Size { get; set; }
        [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
        [JsonPropertyName("oid")] public string? Oid { get; set; }
    }

    // The Web serializer binds these DTO members case-insensitively. Refuse a repeated
    // bound member rather than selecting its final value; unknown metadata remains ignored.
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false
    };
}

public static class HuggingFaceManagedModelUpdateSources
{
    public static IReadOnlyList<IManagedAiUpdateSource> Build(ModelDownloadService models,
        InternetSettingsService internet, CancellationToken expectedEpoch)
        => BuildFromInventory(models.ListManagedModels(), ModelDownloadService.ModelsDirectory, internet, expectedEpoch);

    internal static IReadOnlyList<IManagedAiUpdateSource> BuildFromInventory(IReadOnlyList<ManagedModelInfo> models,
        string directory, InternetSettingsService internet, CancellationToken expectedEpoch,
        ManagedModelRevisionStore? revisions = null, HttpClient? http = null)
    {
        // Library projections expose only currently observed evidence. Preserve the recorded
        // publisher pin here even after that observation ages out; the source itself rehashes
        // instead of treating the sidecar (or its absence from the UI) as proof of bytes.
        ModelProvenanceManifestDocument? ownership = ModelDownloadProvenanceManifestStore.ReadForSplitAdmission(directory);
        return models.Where(model => !string.IsNullOrWhiteSpace(model.RepoId))
            .Select(model => (IManagedAiUpdateSource)new HuggingFaceManagedModelUpdateSource(model,
                revisions, http, internet, expectedEpoch,
                ownership?.Entries.GetValueOrDefault(model.FileName) ?? model.Provenance, ownership is not null))
            .ToList();
    }
}
