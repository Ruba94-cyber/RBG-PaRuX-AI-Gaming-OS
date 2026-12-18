using System.Net;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

internal sealed class ModelDownloadReviewRequiredException(string message) : InvalidOperationException(message);
internal sealed class OfficialGgufInternetUnavailableException()
    : InvalidOperationException("Internet access changed or is off. Enable Internet in PaRuX and review this exact file again.");

public sealed partial class ModelDownloadService
{
    private const int OfficialModelMetadataLimit = 2 * 1024 * 1024;
    private static readonly TimeSpan OfficialModelReviewLifetime = TimeSpan.FromHours(4);

    internal bool IsPairedGgufReviewRequired(ModelDownloadRequest request)
    {
        // Legacy clients can give a revision and a plausible acknowledgement, but do
        // not possess a server-issued, peer-bound verified offer. A saved legacy job
        // cannot supply that authority either.
        string? selectedFile = string.IsNullOrWhiteSpace(request.ResumeFromDownloadId)
            ? request.FileName : Get(request.ResumeFromDownloadId)?.FileName;
        return selectedFile?.Trim().EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>Desktop's reviewed single-GGUF lane. Client URL/size/digest are selections
    /// and consistency checks, never authority to access or publish arbitrary bytes.</summary>
    internal async Task<ModelDownloadStatus> StartOfficialGgufDownloadAsync(ModelDownloadRequest raw,
        CancellationToken ct, InternetSettingsService internet, Func<bool>? denyGaming = null)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (!ModelRevisionIdentity.IsValid(raw.Revision) || raw.LicenseEvidence is null)
            throw new ModelDownloadReviewRequiredException("Choose the exact file and review its licence in Desktop Model Hub before downloading.");
        if (raw.DiscardPartial || raw.ReplaceExisting || !string.IsNullOrEmpty(raw.ResumeFromDownloadId))
            throw new InvalidDataException("A verified file selection cannot replace or discard existing files.");
        ModelDownloadRequest request = ValidateDownloadRequest(raw);
        if (!CorporateModelDownloadPolicy.IsTextGgufFileName(request.FileName)
            || GgufFileNaming.IsAuxiliaryHead(request.FileName)
            || GgufFileNaming.TryParseSplitPart(request.FileName, out _)
            || request.MediaCheckpointType is not null)
            throw new InvalidDataException("Use the reviewed model plan for split sets and projectors, or the appropriate media setup.");
        var admission = new OfficialGgufAdmission(internet, denyGaming ?? GamingActive);
        admission.Check();

        string repoId = request.RepoId;
        string revision = request.Revision!;
        Uri selection = new(request.DownloadUrl);
        if (!ModelDiscoveryIdentity.IsSafeRepoId(repoId) || !string.IsNullOrEmpty(selection.Query)
            || !string.IsNullOrEmpty(selection.Fragment))
            throw new InvalidDataException("Select an exact Hugging Face file without extra URL parameters.");
        string prefix = "/" + repoId + "/resolve/" + revision + "/";
        string path = Uri.UnescapeDataString(selection.AbsolutePath);
        if (!path.StartsWith(prefix, StringComparison.Ordinal)
            || !ModelDiscoveryIdentity.IsSafeRepoFilePath(path[prefix.Length..]))
            throw new InvalidDataException("The selected immutable repository file path could not be verified.");
        string repoFilePath = path[prefix.Length..];
        string pinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repoId, revision, repoFilePath);
        if (!string.Equals(pinnedUrl, request.DownloadUrl, StringComparison.Ordinal))
            throw new InvalidDataException("Select the canonical immutable file URL from Model Hub.");

        ModelDownloadLicenseEvidence review = request.LicenseEvidence!;
        DateTime now = DateTime.UtcNow;
        if (review.MetadataObservedUtc is not { } reviewed || reviewed > now
            || now - reviewed > OfficialModelReviewLifetime
            || (review.ReviewAcknowledgedUtc is { } ack && (ack < reviewed || ack > now)))
            throw new ModelDownloadReviewRequiredException("Refresh the repository terms and review the exact file again.");

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct, admission.Epoch);
        try
        {
            (long size, string digest, string? license) = await ResolveOfficialGgufMetadataAsync(
                repoId, revision, repoFilePath, operation.Token, officialAdmission: admission).ConfigureAwait(false);
            if ((request.SizeBytes > 0 && request.SizeBytes != size) || (request.ExpectedSha256 is { } asserted && asserted != digest))
                throw new InvalidDataException("The selected file's size or checksum no longer agrees with the publisher metadata.");
            bool requiresReview = ModelLicenseReviewRules.RequiresReview(license, metadataRetrieved: true);
            if (review.MetadataStatus != ModelLicenseReviewRules.GetMetadataStatus(license, metadataRetrieved: true)
                || !string.Equals(review.PublisherDeclaredLicense, license, StringComparison.Ordinal)
                || review.ReviewRequired != requiresReview || review.ReviewAcknowledged != requiresReview)
                throw new ModelDownloadReviewRequiredException("The review does not match the licence of this exact repository revision.");

            operation.Token.ThrowIfCancellationRequested();
            admission.Check();
            // Reuse the normal verified Candidate transfer engine without adding anything to
            // the discovery catalogue or giving this selection any recommendation authority.
            var pinned = new ModelDiscoveryCandidate
            {
                RepoId = repoId, Revision = revision, RepoFilePath = repoFilePath, PinnedUrl = pinnedUrl,
                Key = ModelDiscoveryIdentity.Key(repoId, revision, repoFilePath),
                DeclaredSha256 = digest, DeclaredSizeBytes = size, DeclaredLicense = license,
                FirstSeenUtc = reviewed, LastSeenUtc = reviewed
            };
            return await CreateCandidateDownloadAsync(pinned, review, reviewed, operation.Token, officialAdmission: admission).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && admission.Epoch.IsCancellationRequested)
        {
            throw new OfficialGgufInternetUnavailableException();
        }
    }

    internal sealed class OfficialGgufAdmission
    {
        private readonly InternetSettingsService _internet;
        private readonly Func<bool> _gaming;
        private readonly bool _corporate;

        internal OfficialGgufAdmission(InternetSettingsService internet, Func<bool> gaming)
        {
            _internet = internet;
            _gaming = gaming;
            _corporate = CorporateMode.ModelDownloadsAllowed;
            Epoch = _corporate ? CancellationToken.None : internet.SwitchOffToken;
        }

        internal CancellationToken Epoch { get; }

        private bool InternetCurrent() => _corporate ? CorporateMode.ModelDownloadsAllowed
            : !Epoch.IsCancellationRequested && _internet.SwitchOffToken == Epoch;

        internal void Check()
        {
            RequireOnlineReview();
            if (!InternetCurrent()) throw new OfficialGgufInternetUnavailableException();
            if (_gaming()) throw new InvalidOperationException("AI paused by Gaming. Return to AI before downloading.");
        }

        internal T Start<T>(Func<T> dispatch)
        {
            Check();
            if (_corporate) return dispatch();
            try
            {
                return _internet.UseEnabledEpoch(Epoch, () =>
                {
                    Check();
                    return dispatch();
                });
            }
            catch (InvalidOperationException) when (!InternetCurrent())
            {
                throw new OfficialGgufInternetUnavailableException();
            }
        }

    }

    private static void RequireOnlineReview()
    {
        if (ModelNetworkPolicy.IsOffline())
            throw new InvalidOperationException("Offline mode is active; a new publisher review and download cannot start.");
    }

    internal async Task<PairedGgufOfferSelection> ResolvePairedOfficialGgufAsync(string repo, string revision,
        string path, CancellationToken ct)
    {
        if (CorporateMode.IsActive || !ModelDiscoveryIdentity.IsSafeRepoId(repo)
            || ModelRevisionIdentity.Normalize(revision) != revision
            || !ModelDiscoveryIdentity.IsSafeRepoFilePath(path))
            throw new InvalidDataException("A verified public single-file selection is required.");
        string name = path.Split('/')[^1];
        if (!CorporateModelDownloadPolicy.IsTextGgufFileName(name) || GgufFileNaming.IsAuxiliaryHead(name)
            || GgufFileNaming.TryParseSplitPart(name, out _))
            throw new InvalidDataException("Use Desktop Model Hub for model sets and projectors.");
        RequireOnlineReview();
        (long size, string digest, string? licence) = await ResolveOfficialGgufMetadataAsync(repo, revision, path, ct,
            pairedPublic: true).ConfigureAwait(false);
        var pin = new PairedGgufOfferSelection(repo, revision, path, size, digest, licence ?? string.Empty);
        if (!PairedGgufOfferLedger.ValidSelection(pin))
            throw new ModelDownloadReviewRequiredException("This publisher licence requires Desktop Model Hub review.");
        return pin;
    }

    internal async Task<ModelDownloadStatus?> StartPairedPinnedGgufAsync(PairedGgufOfferSelection pin,
        Func<bool> permitTransfer, Func<bool> continueTransfer, CancellationToken internetEpoch, CancellationToken ct)
    {
        if (CorporateMode.IsActive || !PairedGgufOfferLedger.ValidSelection(pin) || !permitTransfer())
            throw new InvalidOperationException("The verified paired download is no longer authorized.");
        string name = pin.RepositoryPath.Split('/')[^1];
        string url = ModelDiscoveryIdentity.PinnedUrl(pin.RepoId, pin.Revision, pin.RepositoryPath);
        var file = new ModelDownloadPlanFile
        {
            FileName = name, RepoFilePath = pin.RepositoryPath, SizeBytes = pin.SizeBytes, Sha256 = pin.Sha256, DownloadUrl = url
        };

        // Preserve existing bytes and require exact reuse, never trust names/length alone.
        using (PlannedModelReadSet reuse = await ReadPlannedModelSetAsync([file], allowMissing: true, ct).ConfigureAwait(false))
        {
            reuse.RequireCurrentPaths();
            if (!permitTransfer()) throw new InvalidOperationException("The verified paired download is no longer authorized.");
            if (reuse.Missing.Count == 0) return null;
        }
        var request = new ModelDownloadRequest
        {
            RepoId = pin.RepoId, Revision = pin.Revision, FileName = name, DownloadUrl = url,
            SizeBytes = pin.SizeBytes, ExpectedSha256 = pin.Sha256,
            LicenseEvidence = new ModelDownloadLicenseEvidence
            {
                MetadataStatus = ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense = pin.PublisherLicense,
                MetadataObservedUtc = DateTime.UtcNow
            }
        };
        return await CreateDownloadCoreAsync(request, ct, triggerCompletionHandler: false, candidateKey: null,
            exactSizeBytes: pin.SizeBytes, requireAuthoritativeSize: true, createOnlyPublication: true,
            pairedPermit: permitTransfer, pairedContinue: continueTransfer, pairedNetworkCancellation: internetEpoch).ConfigureAwait(false);
    }

    private async Task<(long Size, string Digest, string? License)> ResolveOfficialGgufMetadataAsync(
        string repoId, string revision, string repoFilePath, CancellationToken ct, bool pairedPublic = false,
        OfficialGgufAdmission? officialAdmission = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://huggingface.co/api/models/" + repoId + "/revision/" + revision + "?blobs=true");
            request.Headers.UserAgent.ParseAdd("PaRuX/1.0");
            if (!pairedPublic) AttachHubAuthorization(request, ResolveHubToken());
            Task<HttpResponseMessage> Send() => _metadataProbe.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, limit.Token);
            using HttpResponseMessage response = await (officialAdmission is null ? Send() : officialAdmission.Start(Send))
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidDataException("The publisher metadata for this exact revision is unavailable. Nothing was downloaded.");
            if (response.Content.Headers.ContentLength > OfficialModelMetadataLimit)
                throw new InvalidDataException("The publisher metadata exceeds the verification limit.");
            await using Stream input = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            using var bounded = new BoundedReadStream(input, OfficialModelMetadataLimit);
            using JsonDocument document = await JsonDocument.ParseAsync(bounded,
                new JsonDocumentOptions { MaxDepth = 20 }, limit.Token).ConfigureAwait(false);
            JsonElement root = document.RootElement;
            if (!UniqueObjectFields(root) || FieldText(root, "id") != repoId
                || ModelRevisionIdentity.Normalize(FieldText(root, "sha")) != revision
                || !root.TryGetProperty("siblings", out JsonElement files) || files.ValueKind != JsonValueKind.Array
                || files.GetArrayLength() > 4096)
                throw new InvalidDataException("The metadata does not identify the exact requested repository revision.");

            if (pairedPublic)
            {
                if (!root.TryGetProperty("private", out JsonElement privacy) || privacy.ValueKind != JsonValueKind.False
                    || !root.TryGetProperty("gated", out JsonElement gating) || gating.ValueKind != JsonValueKind.False
                    || !root.TryGetProperty("tags", out JsonElement tags) || tags.ValueKind != JsonValueKind.Array
                    || tags.EnumerateArray().Any(tag => tag.ValueKind != JsonValueKind.String)
                    || ModelCategoryClassifier.IsUncensored(repoId, [repoFilePath], tags.EnumerateArray().Select(t => t.GetString()!)))
                    throw new ModelDownloadReviewRequiredException("This repository is not eligible for paired standard-lane download.");
            }

            JsonElement selected = default;
            foreach (JsonElement row in files.EnumerateArray())
            {
                if (!UniqueObjectFields(row))
                    throw new InvalidDataException("The repository file listing contains ambiguous fields.");
                string? listedPath = FieldText(row, "rfilename");
                if (!string.Equals(listedPath, repoFilePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (listedPath != repoFilePath || selected.ValueKind != JsonValueKind.Undefined)
                    throw new InvalidDataException("The selected repository file path is ambiguous.");
                selected = row;
            }
            if (selected.ValueKind == JsonValueKind.Undefined || !selected.TryGetProperty("lfs", out JsonElement lfs)
                || !UniqueObjectFields(lfs) || !lfs.TryGetProperty("size", out JsonElement lfsSize)
                || lfsSize.ValueKind != JsonValueKind.Number || !lfsSize.TryGetInt64(out long size)
                || size <= 0 || size > _maximumSingleDownloadBytes
                || (selected.TryGetProperty("size", out JsonElement listedSize)
                    && listedSize.ValueKind != JsonValueKind.Null
                    && (listedSize.ValueKind != JsonValueKind.Number || !listedSize.TryGetInt64(out long n) || n != size)))
                throw new InvalidDataException("The exact selected file has no consistent positive publisher LFS size.");

            if ((lfs.TryGetProperty("oid", out JsonElement rawOid) && rawOid.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                || (lfs.TryGetProperty("sha256", out JsonElement rawSha) && rawSha.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
                throw new InvalidDataException("The selected file's publisher LFS hash metadata is invalid.");
            string? oid = FieldText(lfs, "oid");
            string? sha = FieldText(lfs, "sha256");
            string? digest = ModelDiscoveryIdentity.NormalizeSha256(oid ?? sha);
            if (digest is null || (oid is not null && sha is not null && ModelDiscoveryIdentity.NormalizeSha256(sha) != digest))
                throw new InvalidDataException("The exact selected file has no consistent publisher LFS SHA-256.");

            string? license = null;
            if (root.TryGetProperty("cardData", out JsonElement card) && card.ValueKind != JsonValueKind.Null)
            {
                if (!UniqueObjectFields(card)) throw new InvalidDataException("The publisher licence metadata is ambiguous.");
                if (card.TryGetProperty("license", out JsonElement terms))
                {
                    if (terms.ValueKind is not (JsonValueKind.String or JsonValueKind.Array or JsonValueKind.Null)
                        || (terms.ValueKind == JsonValueKind.Array && terms.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String)))
                        throw new InvalidDataException("The selected revision's publisher licence metadata is invalid.");
                    license = DatasetDownloadService.NormalizeLicense(terms);
                }
            }
            return (size, digest, license);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new InvalidDataException("The publisher metadata review timed out. Nothing was downloaded."); }
        catch (JsonException)
        { throw new InvalidDataException("The publisher returned malformed model metadata. Nothing was downloaded."); }
        catch (HttpRequestException)
        { throw new InvalidDataException("The publisher metadata could not be verified. Nothing was downloaded."); }
    }

    private static bool UniqueObjectFields(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return element.EnumerateObject().All(property => seen.Add(property.Name));
    }

    private static string? FieldText(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
