using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    internal sealed record ReviewedReembedCancellation(WorkflowQueueIdentity Core, Guid Revision);

    public sealed record KnowledgeHitView(string FileName, string FilePath, string Citation, string Text, string Match,
        int? Page = null, string? Sheet = null, string? CellRange = null, int? Slide = null, string? Heading = null,
        bool IsPreviousIndexedVersion = false, string? ReturnedDocumentGroup = null, string? IndexedPositionSha256 = null);

    public sealed record KnowledgeProblem(string RelativePath, string Kind, string Reason);

    public sealed record KnowledgeProgress(int FilesSeen, int Indexed, int Unchanged, int MetadataOnly, int Failed, int Skipped, int Removed, int Renamed, int Duplicates,
        string? Current = null, int? CurrentPage = null, int? TotalPages = null);

    public enum KnowledgeArchiveCacheGuidance { RescanRequired }
    public enum KnowledgePresentationCacheGuidance { RescanRequired }
    public enum KnowledgeWordCacheGuidance { RescanRequired }
    public enum KnowledgeWorkbookCacheGuidance { RescanRequired }
    public enum KnowledgeRtfCacheGuidance { RescanRequired }

    public sealed record KnowledgeFullStatus(string State, KnowledgeProgress? Progress, int Files, int Chunks,
        IReadOnlyList<KnowledgeProblem> Problems, string? Error, KnowledgeArchiveCacheGuidance? ArchiveCacheGuidance = null,
        KnowledgePresentationCacheGuidance? PresentationCacheGuidance = null,
        KnowledgeWordCacheGuidance? WordCacheGuidance = null, KnowledgeWorkbookCacheGuidance? WorkbookCacheGuidance = null,
        KnowledgeRtfCacheGuidance? RtfCacheGuidance = null);

    public sealed record KnowledgeSettingsView(bool OcrEnabled, bool StrictOffline, bool CorporateOffline, string Profile, bool ProfileIsAutomatic,
        string RecommendedProfile, int MemoryBudgetMb, int EmbeddingThreads, int TotalRamMb, bool? OcrAvailable, string? OcrReason, string OcrLanguages);

    /// <summary><paramref name="Key"/> is the vector identity tag stored with every vector this model makes (model, version, size): vectors of
    /// another identity are never mixed into a search.</summary>
    public sealed record KnowledgeEmbedderView(string Id, string Label, int Dimensions, bool Installed, bool Selected, string Key = "");

    public sealed record KnowledgeRetrievalPlanView(string Workspace, string RequestedMode, string EffectiveMode, string? DegradedReason,
        IReadOnlyList<KnowledgeEmbedderView> Embedders, bool RerankerInstalled, int TotalChunks, int CurrentVectors, int StaleVectors, int MissingVectors,
        bool NeedsReembed, string ReembedState, int ReembedProcessed, int ReembedTotal, int ReembedRemaining,
        string RecoveryState = "idle", int RecoveryMissing = 0, string? RecoveryReason = null, bool ReembedAutomatic = false)
    {
        internal ReviewedReembedCancellation? CancelReview { get; init; }
    }

    public sealed record KnowledgeAnnView(bool Active, int Vectors, int TopK, double? RecallAtK, double? Speedup, string Reason,
        string Strategy = "exact", int Partitions = 0);

    public sealed record KnowledgeBenchmarkRow(string Mode, string? EmbedderModel, double Precision, double Recall, double Mrr, double MedianLatencyMs,
        double P95LatencyMs, double DocumentsPerSecond, string? Note);

    /// <summary>The Core refused to add a folder: <see cref="Code"/> is "sensitive_blocked" or "consent_required".</summary>
    public sealed class SensitiveFolderException : Exception
    {
        public string Code { get; }
        public SensitiveFolderException(string code, string message) : base(message) { Code = code; }
    }

    public sealed record KnowledgeSourceStatus(string State, int Files, int Chunks, int Indexed, int Failed, int Problems,
        string? Current, int? CurrentPage = null, int? TotalPages = null, Guid? ControlRevision = null)
    {
        internal DocumentIndexStatusEvidence? IndexEvidence { get; init; }
        internal ReviewedDocumentIndexProof? IndexReview { get; init; }
        internal ReviewedDocumentIndexProof? RunControlReview { get; init; }
        internal bool CanReviewIndexIssues { get; init; }
    }

    internal sealed class EnabledDocumentSourcesChangedException : Exception { }

    /// <summary>Client of the Core's local knowledge index (search, per-folder index jobs). Local loopback only.</summary>
    public sealed class KnowledgeClient
    {
        public static KnowledgeClient Current { get; } = new KnowledgeClient();
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromMinutes(2));
        private KnowledgeClient() { }

        internal async Task<(List<KnowledgeHitView> Hits, WorkflowQueueIdentity? ReviewedCore)> SearchAsync(string query, string mode, int k, CancellationToken ct,
            DocumentSearchSourceIdentity? source)
        {
            JsonElement array;
            WorkflowQueueIdentity? peer = null;
            bool requestPositionProof = !CorporateMode.IsActive;
            if (source is null)
            {
                string path = "/api/v1/knowledge/search?q=" + Uri.EscapeDataString(query)
                    + "&mode=" + Uri.EscapeDataString(mode) + "&k=" + k + "&returnedDocumentGroups=true";
                if (requestPositionProof && PaRuXServerController.TryReadReviewedCoreIdentity() is { } existing)
                    (array, peer) = (await ReadReviewedSearchAsync(existing, HttpMethod.Get, path + "&positionProof=true",
                        null, enabledSourcesSearch: true, ct).ConfigureAwait(false), existing);
                else
                    array = await SendAsync(HttpMethod.Get, path, ct, enabledSourcesSearch: true).ConfigureAwait(false);
            }
            else
            {
                if (source.RegistrationFingerprint is not { } registration)
                    throw new LocalAiException("The selected document source cannot be verified.");
                WorkflowQueueIdentity existing = PaRuXServerController.TryReadReviewedCoreIdentity()
                    ?? throw new LocalAiException("The selected document source has no reviewed local Core.");
                (array, peer) = (await ReadReviewedSearchAsync(existing, HttpMethod.Post,
                    "/api/v1/knowledge/search-in-reviewed-source" + (requestPositionProof ? "?positionProof=true" : string.Empty),
                    new ReviewedDocumentSearchRequest(source.Id, registration, query, mode, k),
                    enabledSourcesSearch: false, ct).ConfigureAwait(false), existing);
            }
            var hits = new List<KnowledgeHitView>();
            if (array.ValueKind != JsonValueKind.Array) return (hits, peer);
            foreach (JsonElement e in array.EnumerateArray())
                hits.Add(new KnowledgeHitView(Str(e, "fileName"), Str(e, "filePath"), Str(e, "citation"), Str(e, "text"), Str(e, "match"),
                    NullableInt(e, "page"), NullableStr(e, "sheet"), NullableStr(e, "cellRange"), NullableInt(e, "slide"), NullableStr(e, "heading"),
                    e.TryGetProperty("isPreviousIndexedVersion", out JsonElement previous) && previous.ValueKind == JsonValueKind.True,
                    DocumentSearchResultFilter.ParseReturnedDocumentGroup(NullableStr(e, "returnedDocumentGroup")),
                    !requestPositionProof || CorporateMode.IsActive || peer is null ? null : DocumentPositionHandoff.ReadDigest(NullableStr(e, "indexedPositionSha256"))));
            return (hits, peer);
        }

        private static async Task<JsonElement> ReadReviewedSearchAsync(WorkflowQueueIdentity core, HttpMethod method,
            string path, object? body, bool enabledSourcesSearch, CancellationToken ct,
            JsonValueKind resultKind = JsonValueKind.Array, System.Net.HttpStatusCode? exactStatus = null,
            int maximumResponseBytes = 8 * 1024 * 1024, bool requireNoStore = false, Action<bool>? observeCachePolicy = null)
        {
            ct.ThrowIfCancellationRequested();
            var peer = new PaRuX.Server.ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
            using var http = new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
                endpoint => endpoint.Port == core.Endpoint.Port ? new[] { peer } : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false))
                { Timeout = TimeSpan.FromMinutes(2), MaxResponseContentBufferSize = maximumResponseBytes };
            using var request = new HttpRequestMessage(method, new Uri(core.Endpoint, path));
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true };
            request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
            if (body is not null) request.Content = System.Net.Http.Json.JsonContent.Create(body);
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != core)
                throw new LocalAiException("The reviewed local Core changed.");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (enabledSourcesSearch && response.StatusCode == System.Net.HttpStatusCode.Conflict)
                throw new EnabledDocumentSourcesChangedException();
            if (!response.IsSuccessStatusCode || (exactStatus is { } required && response.StatusCode != required)
                || (requireNoStore && response.Headers.CacheControl?.NoStore != true))
                throw new LocalAiException("The reviewed document source could not be verified.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != core || document.RootElement.ValueKind != resultKind)
                throw new LocalAiException("The reviewed local Core changed or returned an invalid result.");
            observeCachePolicy?.Invoke(response.Headers.CacheControl?.NoStore == true);
            return document.RootElement.Clone();
        }

        internal async Task<List<RagSourceDto>> ListReviewedFoldersAsync(WorkflowQueueIdentity core, CancellationToken ct)
        {
            JsonElement value = await ReadReviewedSearchAsync(core, HttpMethod.Get, "/api/v1/rag/sources",
                null, false, ct, exactStatus: System.Net.HttpStatusCode.OK).ConfigureAwait(false);
            return value.Deserialize<List<RagSourceDto>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new LocalAiException("The reviewed folder list was unavailable.");
        }

        internal async Task<Guid> StartReviewedFolderAsync(WorkflowQueueIdentity core, DocumentSearchSourceIdentity source,
            ReviewedDocumentIndexProof proof, CancellationToken ct)
        {
            if (source.RegistrationFingerprint is not { } registration
                || !string.Equals(proof.Registration, registration, StringComparison.Ordinal)
                || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(proof.StateStamp))
                throw new LocalAiException("The reviewed folder registration is unavailable.");
            JsonElement result = await ReadReviewedSearchAsync(core, HttpMethod.Post,
                "/api/v1/knowledge/sources/" + Uri.EscapeDataString(source.Id) + "/index-reviewed", proof, false, ct,
                JsonValueKind.Object, System.Net.HttpStatusCode.Accepted).ConfigureAwait(false);
            if (!string.Equals(NullableStr(result, "registration"), registration, StringComparison.Ordinal)
                || !result.TryGetProperty("revision", out JsonElement revision) || revision.ValueKind != JsonValueKind.String
                || !revision.TryGetGuid(out Guid exact) || exact == Guid.Empty)
                throw new LocalAiException("The reviewed indexing request was not confirmed.");
            return exact;
        }

        internal async Task<ReviewedDocumentIssues> ReadReviewedFolderIssuesAsync(WorkflowQueueIdentity core,
            DocumentSearchSourceIdentity source, ReviewedDocumentIndexProof proof, CancellationToken ct)
        {
            if (source.RegistrationFingerprint is not { } registration || proof.Registration != registration
                || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(proof.StateStamp))
                throw new LocalAiException("The reviewed folder registration is unavailable.");
            JsonElement value = await ReadReviewedSearchAsync(core, HttpMethod.Post,
                "/api/v1/knowledge/sources/" + Uri.EscapeDataString(source.Id) + "/issues-reviewed", proof, false, ct,
                JsonValueKind.Object, System.Net.HttpStatusCode.OK, maximumResponseBytes: 64 * 1024, requireNoStore: true).ConfigureAwait(false);
            if (!value.TryGetProperty("total", out JsonElement total) || !total.TryGetInt64(out long count) || count < 0
                || !value.TryGetProperty("sample", out JsonElement sample) || sample.ValueKind != JsonValueKind.Array
                || sample.GetArrayLength() > ReviewedDocumentIssue.MaximumRows || sample.GetArrayLength() > count)
                throw new LocalAiException("The reviewed index issue report is unavailable.");

            var rows = new List<ReviewedDocumentIssue>();
            foreach (JsonElement row in sample.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || NullableStr(row, "kind") is not { } kind
                    || !ReviewedDocumentIssue.IsKnownKind(kind) || NullableStr(row, "label") is not { } label
                    || ReviewedDocumentIssue.SafeLabel(label, kind) != label)
                    throw new LocalAiException("The reviewed index issue report is unavailable.");
                rows.Add(new(label, kind));
            }
            return new(count, rows);
        }

        // A null selection deliberately means all enabled folders; an empty explicit list is never allowed.
        public async Task<string> ChatReadinessAsync(IReadOnlyCollection<string>? selected, CancellationToken ct)
        {
            if (selected is { Count: < 1 or > 64 }) return "scope_unavailable";
            string path = "/api/v1/knowledge/chat-readiness?scope=" + (selected == null ? "all" : "selected");
            if (selected != null)
            {
                foreach (string id in selected)
                {
                    if (string.IsNullOrWhiteSpace(id) || id.Length > 200) return "scope_unavailable";
                    path += "&id=" + Uri.EscapeDataString(id);
                    if (path.Length > 4096) return "scope_unavailable";
                }
            }
            ServerBootstrap? bootstrap = await PaRuXServerController.Current
                .TryGetAuthenticatedRunningAsync(ct).ConfigureAwait(false);
            if (bootstrap == null) return "unknown";
            using var request = new HttpRequestMessage(HttpMethod.Get, bootstrap.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            using var response = await Http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return "unknown";
            await response.Content.LoadIntoBufferAsync(8 * 1024, ct).ConfigureAwait(false);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            JsonElement value = body.RootElement;
            return Str(value, "state") switch
            {
                "ready" => "ready",
                "not_indexed" => "not_indexed",
                "no_sources" => "no_sources",
                "scope_unavailable" => "scope_unavailable",
                _ => "unknown"
            };
        }

        public Task StartAsync(string id, CancellationToken ct) => SendAsync(HttpMethod.Post, "/api/v1/knowledge/sources/" + Uri.EscapeDataString(id) + "/index", ct);
        public Task PauseAsync(string id, CancellationToken ct) => SendAsync(HttpMethod.Post, "/api/v1/knowledge/sources/" + Uri.EscapeDataString(id) + "/pause", ct);
        public Task ResumeAsync(string id, CancellationToken ct) => SendAsync(HttpMethod.Post, "/api/v1/knowledge/sources/" + Uri.EscapeDataString(id) + "/resume", ct);
        public Task CancelAsync(string id, CancellationToken ct) => SendAsync(HttpMethod.Post, "/api/v1/knowledge/sources/" + Uri.EscapeDataString(id) + "/cancel", ct);

        internal async Task ControlReviewedFolderAsync(WorkflowQueueIdentity core, DocumentSearchSourceIdentity source,
            ReviewedDocumentIndexProof proof, Guid revision, string action, Func<bool> ownsView, CancellationToken ct)
        {
            if (source.RegistrationFingerprint is not { } registration || proof.Registration != registration
                || revision == Guid.Empty || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(proof.StateStamp)
                || action is not ("pause" or "resume" or "stop"))
                throw new LocalAiException("The reviewed indexing run is unavailable.");

            var peer = new PaRuX.Server.ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
            using var http = new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
                endpoint => endpoint.Port == core.Endpoint.Port ? new[] { peer } : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false))
                { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 };
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(core.Endpoint,
                "/api/v1/knowledge/sources/" + Uri.EscapeDataString(source.Id) + "/control-reviewed"));
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true };
            request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
            request.Content = System.Net.Http.Json.JsonContent.Create(new ReviewedDocumentIndexControl(proof, revision, action));
            if (!ownsView()) throw new LocalAiException("The reviewed indexing run changed.");
            await ReviewedRunControlTransport.SendAsync(http, request,
                () => PaRuXServerController.TryReadReviewedCoreIdentity() == core, ct).ConfigureAwait(false);
        }

        public Task CancelRunAsync(string id, Guid revision, CancellationToken ct)
        {
            if (revision == Guid.Empty) throw new ArgumentException("An exact indexing run is required.", nameof(revision));
            return SendAsync(HttpMethod.Post, "/api/v1/knowledge/sources/" + Uri.EscapeDataString(id)
                + "/cancel-run?revision=" + revision.ToString("D"), ct);
        }

        public Task SetRunPausedAsync(string id, Guid revision, bool pause, CancellationToken ct)
        {
            if (revision == Guid.Empty) throw new ArgumentException("An exact indexing run is required.", nameof(revision));
            string action = pause ? "/pause-run?revision=" : "/resume-run?revision=";
            return SendAsync(HttpMethod.Post, "/api/v1/knowledge/sources/" + Uri.EscapeDataString(id)
                + action + revision.ToString("D"), ct);
        }

        public Task<KnowledgeSourceStatus> StatusAsync(string id, CancellationToken ct) => StatusAsync(id, null, ct);

        internal async Task<KnowledgeSourceStatus> StatusAsync(string id, WorkflowQueueIdentity? core, CancellationToken ct)
        {
            string path = "/api/v1/knowledge/sources/" + Uri.EscapeDataString(id) + "/status";
            JsonElement e = core is null
                ? await SendAsync(HttpMethod.Get, path, ct).ConfigureAwait(false)
                : await ReadReviewedSearchAsync(core, HttpMethod.Get, path + "?reviewIndex=true", null, false, ct,
                    JsonValueKind.Object, System.Net.HttpStatusCode.OK).ConfigureAwait(false);
            string state = "idle"; int indexed = 0, failed = 0; string? current = null; int? currentPage = null, totalPages = null;
            Guid? revision = null;
            if (e.TryGetProperty("job", out JsonElement job) && job.ValueKind == JsonValueKind.Object)
            {
                state = Str(job, "state");
                if (job.TryGetProperty("controlRevision", out JsonElement rawRevision)
                    && rawRevision.ValueKind == JsonValueKind.String && rawRevision.TryGetGuid(out Guid exact))
                    revision = exact;
                if (job.TryGetProperty("progress", out JsonElement p) && p.ValueKind == JsonValueKind.Object)
                {
                    indexed = Int(p, "indexed"); failed = Int(p, "failed"); current = Str(p, "current");
                    currentPage = NullableInt(p, "currentPage"); totalPages = NullableInt(p, "totalPages");
                }
            }
            int problems = e.TryGetProperty("problems", out JsonElement pr) && pr.ValueKind == JsonValueKind.Array ? pr.GetArrayLength() : 0;
            ReviewedDocumentIndexProof? review = null;
            if (core is not null && e.TryGetProperty("indexReview", out JsonElement proof) && proof.ValueKind == JsonValueKind.Object
                && NullableStr(proof, "registration") is { } registration && ReviewedDocumentSearchScope.IsCanonicalFingerprint(registration)
                && NullableStr(proof, "stateStamp") is { } stamp && ReviewedDocumentSearchScope.IsCanonicalFingerprint(stamp))
                review = new(registration, stamp);
            return new KnowledgeSourceStatus(state, Int(e, "files"), Int(e, "chunks"), indexed, failed, problems, current, currentPage, totalPages, revision)
            {
                IndexEvidence = DocumentIndexStatusEvidence.Read(e, id), IndexReview = review,
                RunControlReview = core is not null ? ReviewedRunControlTransport.ReadProof(e) : null,
                CanReviewIndexIssues = review is not null && e.TryGetProperty("canReviewIndexIssues", out JsonElement issues)
                    && issues.ValueKind == JsonValueKind.True
            };
        }

        public async Task<KnowledgeFullStatus> FullStatusAsync(string id, CancellationToken ct)
        {
            JsonElement e = await SendAsync(HttpMethod.Get, "/api/v1/knowledge/sources/" + Uri.EscapeDataString(id) + "/status", ct).ConfigureAwait(false);
            string state = "idle"; string? error = null; KnowledgeProgress? progress = null;
            if (e.TryGetProperty("job", out JsonElement job) && job.ValueKind == JsonValueKind.Object)
            {
                state = Str(job, "state"); error = NullableStr(job, "error");
                if (job.TryGetProperty("progress", out JsonElement p) && p.ValueKind == JsonValueKind.Object)
                    progress = new KnowledgeProgress(Int(p, "filesSeen"), Int(p, "indexed"), Int(p, "unchanged"), Int(p, "metadataOnly"), Int(p, "failed"),
                        Int(p, "skipped"), Int(p, "removed"), Int(p, "renamed"), Int(p, "duplicates"),
                        NullableStr(p, "current"), NullableInt(p, "currentPage"), NullableInt(p, "totalPages"));
            }
            var problems = new List<KnowledgeProblem>();
            if (e.TryGetProperty("problems", out JsonElement pr) && pr.ValueKind == JsonValueKind.Array)
                foreach (JsonElement x in pr.EnumerateArray()) problems.Add(new KnowledgeProblem(Str(x, "relativePath"), Str(x, "kind"), Str(x, "reason")));
            KnowledgeArchiveCacheGuidance? archiveCacheGuidance = null;
            if (e.TryGetProperty("archiveCacheGuidance", out JsonElement guidance) && guidance.ValueKind == JsonValueKind.Object
                && NullableStr(guidance, "code") == "archive_rescan_required")
                archiveCacheGuidance = KnowledgeArchiveCacheGuidance.RescanRequired;
            KnowledgePresentationCacheGuidance? presentationCacheGuidance = null;
            if (e.TryGetProperty("presentationCacheGuidance", out JsonElement presentation) && presentation.ValueKind == JsonValueKind.Object
                && NullableStr(presentation, "code") == "presentation_rescan_required")
                presentationCacheGuidance = KnowledgePresentationCacheGuidance.RescanRequired;
            KnowledgeWordCacheGuidance? wordCacheGuidance = null;
            if (e.TryGetProperty("wordCacheGuidance", out JsonElement word) && word.ValueKind == JsonValueKind.Object
                && NullableStr(word, "code") == "word_rescan_required")
                wordCacheGuidance = KnowledgeWordCacheGuidance.RescanRequired;
            KnowledgeWorkbookCacheGuidance? workbookCacheGuidance = null;
            if (e.TryGetProperty("workbookCacheGuidance", out JsonElement workbook) && workbook.ValueKind == JsonValueKind.Object
                && NullableStr(workbook, "code") == "workbook_rescan_required")
                workbookCacheGuidance = KnowledgeWorkbookCacheGuidance.RescanRequired;
            KnowledgeRtfCacheGuidance? rtfCacheGuidance = null;
            if (e.TryGetProperty("rtfCacheGuidance", out JsonElement rtf) && rtf.ValueKind == JsonValueKind.Object
                && NullableStr(rtf, "code") == "rtf_rescan_required")
                rtfCacheGuidance = KnowledgeRtfCacheGuidance.RescanRequired;
            return new KnowledgeFullStatus(state, progress, Int(e, "files"), Int(e, "chunks"), problems, error,
                archiveCacheGuidance, presentationCacheGuidance, wordCacheGuidance, workbookCacheGuidance, rtfCacheGuidance);
        }

        public async Task<KnowledgeSettingsView> GetSettingsAsync(bool probeOcr, CancellationToken ct)
        {
            JsonElement e = await SendAsync(HttpMethod.Get, "/api/v1/knowledge/settings" + (probeOcr ? "?probe=true" : string.Empty), ct).ConfigureAwait(false);
            bool? available = null; string? reason = null; string langs = string.Empty;
            if (e.TryGetProperty("ocr", out JsonElement ocr) && ocr.ValueKind == JsonValueKind.Object)
            {
                available = ocr.TryGetProperty("available", out JsonElement a) && a.ValueKind == JsonValueKind.True;
                reason = NullableStr(ocr, "reason");
                if (ocr.TryGetProperty("languages", out JsonElement l) && l.ValueKind == JsonValueKind.Array)
                {
                    var tags = new List<string>(); foreach (JsonElement x in l.EnumerateArray()) tags.Add(x.GetString() ?? string.Empty);
                    langs = string.Join(", ", tags);
                }
            }
            return new KnowledgeSettingsView(Bool(e, "ocrEnabled"), Bool(e, "strictOffline"), Bool(e, "corporateOffline"), Str(e, "profile"), Bool(e, "profileIsAutomatic"),
                Str(e, "recommendedProfile"), Int(e, "memoryBudgetMb"), Int(e, "embeddingThreads"), Int(e, "totalRamMb"), available, reason, langs);
        }

        public Task SaveSettingsAsync(bool? ocrEnabled, string? profile, bool? strictOffline, CancellationToken ct) =>
            SendAsync(HttpMethod.Put, "/api/v1/knowledge/settings", ct, new { ocrEnabled, profile, strictOffline });

        public async Task<KnowledgeRetrievalPlanView> GetRetrievalPlanAsync(string? workspace, CancellationToken ct) =>
            ParsePlan(await SendAsync(HttpMethod.Get, "/api/v1/knowledge/retrieval/plan" + (string.IsNullOrEmpty(workspace) ? string.Empty : "?workspace=" + Uri.EscapeDataString(workspace)), ct).ConfigureAwait(false));

        internal async Task<KnowledgeRetrievalPlanView> GetReviewedRetrievalPlanAsync(WorkflowQueueIdentity core,
            string? workspace, CancellationToken ct)
        {
            bool noStore = false;
            string path = "/api/v1/knowledge/retrieval/plan?reviewReembed=true"
                + (string.IsNullOrEmpty(workspace) ? string.Empty : "&workspace=" + Uri.EscapeDataString(workspace));
            JsonElement value = await ReadReviewedSearchAsync(core, HttpMethod.Get, path, null, false, ct,
                JsonValueKind.Object, System.Net.HttpStatusCode.OK, maximumResponseBytes: 1024 * 1024,
                observeCachePolicy: observed => noStore = observed).ConfigureAwait(false);
            KnowledgeRetrievalPlanView plan = ParsePlan(value);
            Guid? revision = noStore && plan.ReembedState == "running" ? ReviewedRunControlTransport.ReadReembedRevision(value) : null;
            return revision is Guid exact ? plan with { CancelReview = new(core, exact) } : plan;
        }

        internal async Task CancelReviewedReembedAsync(ReviewedReembedCancellation review, CancellationToken ct)
        {
            if (review.Revision == Guid.Empty) throw new LocalAiException("The reviewed re-embedding run is unavailable.");
            var core = review.Core;
            var peer = new PaRuX.Server.ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
            using var http = new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
                endpoint => endpoint.Port == core.Endpoint.Port ? new[] { peer } : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false))
                { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 };
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(core.Endpoint,
                "/api/v1/knowledge/reembed/cancel-reviewed?revision=" + review.Revision.ToString("D")));
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true };
            request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
            await ReviewedRunControlTransport.SendAsync(http, request,
                () => PaRuXServerController.TryReadReviewedCoreIdentity() == core, ct).ConfigureAwait(false);
        }

        public async Task<KnowledgeRetrievalPlanView> SetRetrievalAsync(string? workspace, string? mode, string? embedderId, CancellationToken ct) =>
            ParsePlan(await SendAsync(HttpMethod.Put, "/api/v1/knowledge/retrieval", ct, new { workspace, mode, embedderId }).ConfigureAwait(false));

        private static KnowledgeAnnView ParseAnn(JsonElement e) => new(
            Bool(e, "active"), Int(e, "vectors"), Int(e, "topK"),
            e.TryGetProperty("recallAtK", out var recall) && recall.ValueKind == JsonValueKind.Number ? recall.GetDouble() : null,
            e.TryGetProperty("speedup", out var speed) && speed.ValueKind == JsonValueKind.Number ? speed.GetDouble() : null,
            Str(e, "reason"), Str(e, "strategy"), Int(e, "partitions"));

        public async Task<KnowledgeAnnView> GetAnnAsync(CancellationToken ct) =>
            ParseAnn(await SendAsync(HttpMethod.Get, "/api/v1/knowledge/ann", ct).ConfigureAwait(false));

        public async Task<KnowledgeAnnView> CompareAnnAsync(IReadOnlyList<string> queries, int topK, CancellationToken ct) =>
            ParseAnn(await SendAsync(HttpMethod.Post, "/api/v1/knowledge/ann/compare", ct, new { queries, topK }).ConfigureAwait(false));

        public Task ReleaseAnnAsync(CancellationToken ct) => SendAsync(HttpMethod.Delete, "/api/v1/knowledge/ann", ct);

        public Task StartReembedAsync(CancellationToken ct) => SendAsync(HttpMethod.Post, "/api/v1/knowledge/reembed", ct);
        public Task CancelReembedAsync(CancellationToken ct) => SendAsync(HttpMethod.Post, "/api/v1/knowledge/reembed/cancel", ct);

        /// <summary>"Check retrieval quality": runs keyword, embedding and hybrid on a synthetic labelled corpus in the Core.</summary>
        public async Task<IReadOnlyList<KnowledgeBenchmarkRow>> RunBenchmarkAsync(CancellationToken ct)
        {
            JsonElement e = await SendAsync(HttpMethod.Post, "/api/v1/knowledge/benchmark", ct, new { documents = 60 }).ConfigureAwait(false);
            var rows = new List<KnowledgeBenchmarkRow>();
            if (e.ValueKind == JsonValueKind.Array)
                foreach (JsonElement r in e.EnumerateArray())
                    rows.Add(new KnowledgeBenchmarkRow(Str(r, "mode"), NullableStr(r, "embedderModel"), Dbl(r, "precisionAtK"), Dbl(r, "recallAtK"), Dbl(r, "meanReciprocalRank"),
                        Dbl(r, "medianLatencyMs"), Dbl(r, "p95LatencyMs"), Dbl(r, "documentsPerSecond"), NullableStr(r, "note")));
            return rows;
        }

        private static KnowledgeRetrievalPlanView ParsePlan(JsonElement e)
        {
            var embedders = new List<KnowledgeEmbedderView>();
            if (e.TryGetProperty("embedders", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (JsonElement x in arr.EnumerateArray())
                    embedders.Add(new KnowledgeEmbedderView(Str(x, "id"), Str(x, "label"), Int(x, "dimensions"), Bool(x, "installed"), Bool(x, "selected"), Str(x, "key")));
            JsonElement emb = e.TryGetProperty("embedding", out JsonElement em) ? em : default;
            JsonElement re = e.TryGetProperty("reembed", out JsonElement r2) ? r2 : default;
            JsonElement rec = e.TryGetProperty("recovery", out JsonElement r3) ? r3 : default;
            return new KnowledgeRetrievalPlanView(Str(e, "workspace"), Str(e, "requestedMode"), Str(e, "effectiveMode"), NullableStr(e, "degradedReason"), embedders,
                Bool(e, "rerankerInstalled"), emb.ValueKind == JsonValueKind.Object ? Int(emb, "totalChunks") : 0, emb.ValueKind == JsonValueKind.Object ? Int(emb, "current") : 0,
                emb.ValueKind == JsonValueKind.Object ? Int(emb, "stale") : 0, emb.ValueKind == JsonValueKind.Object ? Int(emb, "missing") : 0,
                emb.ValueKind == JsonValueKind.Object && Bool(emb, "needsReembed"), re.ValueKind == JsonValueKind.Object ? Str(re, "state") : "idle",
                re.ValueKind == JsonValueKind.Object ? Int(re, "processed") : 0, re.ValueKind == JsonValueKind.Object ? Int(re, "total") : 0,
                re.ValueKind == JsonValueKind.Object ? Int(re, "remaining") : 0,
                rec.ValueKind == JsonValueKind.Object ? Str(rec, "state") : "idle", rec.ValueKind == JsonValueKind.Object ? Int(rec, "missing") : 0,
                rec.ValueKind == JsonValueKind.Object ? NullableStr(rec, "reason") : null, re.ValueKind == JsonValueKind.Object && Bool(re, "automatic"));
        }

        private static double Dbl(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

        /// <summary>Secure "delete everything": folders, index rows, FTS/trigram/vector entries and database files. Documents are never touched.</summary>
        public async Task<(int Files, int Chunks, bool DatabaseFilesRemoved)> DeleteEverythingAsync(CancellationToken ct)
        {
            JsonElement e = await SendAsync(HttpMethod.Post, "/api/v1/knowledge/delete-everything", ct).ConfigureAwait(false);
            return (Int(e, "files"), Int(e, "chunks"), Bool(e, "databaseFilesRemoved"));
        }

        private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.True;
        private static string? NullableStr(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        private static int? NullableInt(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

        private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
        private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

        private static async Task<JsonElement> SendAsync(HttpMethod method, string path, CancellationToken ct, object? payload = null,
            bool enabledSourcesSearch = false)
        {
            ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, bootstrap.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            if (payload != null) request.Content = System.Net.Http.Json.JsonContent.Create(payload);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (enabledSourcesSearch && response.StatusCode == System.Net.HttpStatusCode.Conflict)
                throw new EnabledDocumentSourcesChangedException();
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new LocalAiException("Knowledge request failed (" + (int)response.StatusCode + ").");
            if (string.IsNullOrWhiteSpace(body)) return default;
            using JsonDocument doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
    }
}
