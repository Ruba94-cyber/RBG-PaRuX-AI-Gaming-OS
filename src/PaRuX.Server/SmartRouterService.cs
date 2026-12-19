using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;

namespace PaRuX.Server;

/// <summary>
/// Smart Model Router. Interactive AUTO expands explicit role candidates with the Managed Model
/// Library and evaluates capability, throughput and hardware fit separately. Custom AUTO tuning is
/// loaded only for the Custom profile; exact user overrides still bypass all automatic ranking.
/// </summary>
public sealed class SmartRouterService : IRoleRouter
{
    private readonly RuntimeManagerService _runtimeManager;
    private readonly ModelBenchmarkService _benchmarks;
    private readonly CapabilityProfiler.CapabilityProfilerStore _profilerStore;
    private readonly CandidateEvidenceService? _candidateEvidence;

    // The winning digest is private provenance of this exact decision object.
    // It never becomes a field on the serialized route or its SSE event.
    private sealed record ComparisonWitness(string WinnerSha256);
    private static readonly ConditionalWeakTable<RouteDecisionDto, ComparisonWitness> ComparisonWitnesses = new();
    internal static string? VerifiedComparisonWinnerSha256(RouteDecisionDto route) =>
        ComparisonWitnesses.TryGetValue(route, out ComparisonWitness? witness) ? witness.WinnerSha256 : null;

    // Explicit media requests come first: "create an image of a code editor" is an image task, not a coding one.
    // Use the same Unicode word boundaries as capability-demand scoring. A trailing *
    // explicitly marks a stem, not a blanket exception for every longer keyword.
    private static readonly (string Role, string[] Keywords)[] TaskTypeKeywords =
    {
        ("image_edit", new[] { "edit_image", "image_edit", "edit this photo", "edit the image", "edit this image", "remove background", "remove the background", "inpaint", "outpaint",
            "modifica l'immagine", "modifica questa immagine", "modifica la foto", "rimuovi lo sfondo" }),
        ("image", new[] { "generate_image", "text_to_image", "generate an image", "generate a picture", "create an image", "create a picture", "draw me", "illustration", "illustrations",
            "genera un'immagine", "genera un immagine", "crea un'immagine", "crea un immagine", "disegna" }),
        ("video", new[] { "generate_video", "text_to_video", "generate a video", "create a video", "make a video", "animate",
            "genera un video", "crea un video", "anima" }),
        ("coding", new[] { "coding", "code", "codebase", "codice", "implement", "implementa", "implementare", "refactor", "refactoring", "debug", "debugging", "programming", "programma", "programmare", "script", "scripts", "function", "functions", "funzione", "funzioni" }),
        ("reviewer", new[] { "review", "reviewer", "critique", "audit", "revisione", "revisiona" }),
        ("planner", new[] { "plan", "plans", "planning", "planner", "roadmap", "decompose", "piano", "pianifica", "pianificazione", "pianificare" }),
        ("reasoning", new[] { "reasoning", "reason", "research", "analy*", "analizz*", "ragiona*", "deep", "approfond*" }),
        ("vision", new[] { "vision", "image_understanding", "describe_image", "what you see", "in this image", "in the image", "describe this image", "describe the image", "what is in this image", "descrivi questa immagine" }),
        ("fast", new[] { "fast", "quick", "trivial", "lookup", "veloce", "rapido" }),
    };

    // A direct request to review a code artifact is not an implementation task. Keep this
    // anchored and narrowly phrased: quoted wording and requests to build a review feature
    // continue through the ordinary classifier, and media still has priority.
    private static readonly Regex ExplicitCodeReview = new(
        @"\A\s{0,32}(?:"
        + @"(?:(?:please,?|can\s{1,8}you|could\s{1,8}you)\s{1,8})?review\s{1,8}"
        + @"(?:this|the|my)\s{1,8}(?:code(?:base)?|patch|diff|pull\s{1,8}request)"
        + @"|(?:(?:per\s{1,8}favore,?\s{1,8})?(?:revisiona|rivedi)|puoi\s{1,8}(?:revisionare|rivedere))\s{1,8}"
        + @"(?:questo|il(?:\s{1,8}mio)?|questa|la(?:\s{1,8}mia)?)\s{1,8}(?:codice|patch|diff|pull\s{1,8}request)"
        + @")(?:\z|\s|[.,:;!?](?:\z|\s))",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // The modality router retains its existing shared desktop/Core matching rules.
    internal static bool ContainsKeyword(string text, string keyword)
    {
        keyword = keyword.TrimEnd();
        bool stem = keyword.EndsWith('*');
        if (stem) keyword = keyword.TrimEnd('*');
        bool wholeWord = !stem && (keyword.Length <= 5 || keyword.Contains(' '));
        int from = 0;
        while (from <= text.Length - keyword.Length)
        {
            int at = text.IndexOf(keyword, from, StringComparison.Ordinal);
            if (at < 0) return false;
            bool startOk = at == 0 || !char.IsLetterOrDigit(text[at - 1]);
            int end = at + keyword.Length;
            bool endOk = !wholeWord || end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (startOk && endOk) return true;
            from = at + 1;
        }
        return false;
    }

    private const int MaxDecisionHistory = 50;
    private readonly RouteDecisionMemo _memo = new();
    private readonly RoutingHardwareFitMemo _fitMemo = new();

    /// <summary>Replaceable in tests: the change stamp of every persisted input of an AUTO decision.</summary>
    internal Func<long>? RoutingStampOverride { get; set; }

    /// <summary>The AUTO decision memo (tests inspect hits and invalidate it).</summary>
    internal RouteDecisionMemo DecisionMemo => _memo;

    /// <summary>Drops every remembered AUTO selection, e.g. after a model, role or profile change the stamp cannot see.</summary>
    public void InvalidateRouteMemo()
    {
        _memo.Invalidate();
        _fitMemo.Invalidate();
    }

    internal void InvalidateFitMemo() => _fitMemo.Invalidate();

    /// <summary>
    /// Pre-warms the GGUF header metadata cache for known standard/managed candidates in the background
    /// so Turn 1 candidate scoring pays zero synchronous GGUF file reads.
    /// </summary>
    internal static void PrewarmCandidateMetadata()
    {
        try
        {
            var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var candidates = new List<string>();
            void Add(string? p)
            {
                if (string.IsNullOrWhiteSpace(p)) return;
                try
                {
                    string full = Path.GetFullPath(p);
                    if (seen.Add(full) && File.Exists(full))
                        candidates.Add(full);
                }
                catch { }
            }

            foreach (string p in LocalAiPaths.ListCandidates("standard")) Add(p);
            foreach (string p in ManagedLibraryCandidateExpander.Expand(candidates, ModelDownloadService.ModelsDirectory)) Add(p);
            Add(LocalAiPaths.StandardModel);
            Add(LocalAiPaths.SmallModel);
            Add(LocalAiPaths.UncensoredModel);

            foreach (string path in candidates)
            {
                try { PaRuX.Intelligence.GgufMetadataReader.Read(path); }
                catch { }
            }
        }
        catch { }
    }

    internal async Task<HardwareFitEstimate?> EstimateHardwareFitMemoizedAsync(
        string path,
        bool gpuDetected,
        long routingInputsStamp,
        RoutingFitObservation? observation,
        CancellationToken ct)
    {
        long profileRevision = ExecutionProfileStore.Current.RoutingRevision;
        ct.ThrowIfCancellationRequested();
        bool ModeAllows() => RoutingFitObservation.ModeAllows(observation, CorporateMode.IsActive);
        if (!ModeAllows()) return null;
        RoutingHardwareFitMemo.State fitGeneration = _fitMemo.Capture();
        RoutingHardwareFitMemoKey? key = null;
        RoutingFitBudget? budget = observation is { } captured
            ? _runtimeManager.BuildRoutingFitBudget(path, captured) : null;
        long? fileLength = null;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                string normalized = OperatingSystem.IsWindows() ? info.FullName.ToLowerInvariant() : info.FullName;
                fileLength = info.Length;
                if (ModeAllows() && (budget is { Cacheable: true } || budget is null && CorporateMode.IsActive))
                {
                    key = new RoutingHardwareFitMemoKey(normalized, fileLength.Value, info.LastWriteTimeUtc.Ticks,
                        gpuDetected, routingInputsStamp, profileRevision, budget);
                    if (_fitMemo.TryGet(fitGeneration, key.Value, out HardwareFitEstimate? cached)
                        && ExecutionProfileStore.Current.RoutingRevision == profileRevision && ModeAllows())
                    {
                        return cached;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            key = null;
        }

        RoutingHardwareFitMemo.Probe probe = _fitMemo.BeginProbe();
        if (!ModeAllows()) return null;
        var observed = await ObserveRoutingFitAsync(profileRevision,
            () => ExecutionProfileStore.Current.RoutingRevision,
            token => budget is { } known
                ? Task.FromResult(fileLength is long bytes ? RuntimeManagerService.EstimateRoutingFit(path, bytes, known) : null)
                : _runtimeManager.EstimateHardwareFitAsync(path, token), ct).ConfigureAwait(false);
        if (!observed.Current || !ModeAllows()) return null;
        HardwareFitEstimate? result = _fitMemo.Complete(fitGeneration, key, probe, observed.Fit);
        return ModeAllows() ? result : null;
    }

    // Unknown from telemetry and obsolete because the budget changed are distinct
    // observations. The whole ranking pass checks the revision independently.
    internal static async Task<(bool Current, HardwareFitEstimate? Fit)> ObserveRoutingFitAsync(
        long revision, Func<long> readRevision, Func<CancellationToken, Task<HardwareFitEstimate?>> readFit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (readRevision() != revision) return (false, null);
        HardwareFitEstimate? fit = await readFit(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return readRevision() == revision ? (true, fit) : (false, null);
    }

    private long ComputeRoutingStamp() => RoutingStampOverride?.Invoke() ?? RoutingStamp.Combine(
        LocalAiPaths.RoutingInputsStamp(),
        CapabilityRoutingPreferenceStore.CapabilityModeStamp(CapabilityModeRoot),
        RoutingStamp.OfDirectory(ModelDownloadService.ModelsDirectory));

    private readonly ConcurrentQueue<RouteDecisionDto> _decisions = new();

    public SmartRouterService(
        RuntimeManagerService runtimeManager,
        ModelBenchmarkService benchmarks,
        CapabilityProfiler.CapabilityProfilerStore profilerStore)
    {
        _runtimeManager = runtimeManager;
        _benchmarks = benchmarks;
        _profilerStore = profilerStore;
    }

    internal SmartRouterService(RuntimeManagerService runtimeManager, ModelBenchmarkService benchmarks,
        CapabilityProfiler.CapabilityProfilerStore profilerStore, CandidateEvidenceService candidateEvidence,
        RecommendationRouteConsult? recommendation = null)
        : this(runtimeManager, benchmarks, profilerStore)
    {
        _candidateEvidence = candidateEvidence;
        _recommendation = recommendation;
    }

    private readonly RecommendationRouteConsult? _recommendation;

    /// <summary>Data root of the capability-mode store; null means the product data root (tests override it).</summary>
    internal string? CapabilityModeRoot { get; set; }

    internal static string? CapabilityForTextRole(string? role) => role switch
    {
        "standard" or "fast" or "uncensored" => ModelCapabilityIds.GeneralChat,
        "reasoning" => ModelCapabilityIds.Reasoning,
        "coding" => ModelCapabilityIds.Coding,
        "vision" => ModelCapabilityIds.Vision,
        _ => null
    };

    // Content lanes are an explicit role/profile choice, not a feature of prompt text.
    public static string MapTaskTypeToRole(string? taskType)
    {
        if (string.IsNullOrWhiteSpace(taskType)) return "standard";
        string text = taskType.ToLowerInvariant().Replace('\u2019', '\'');
        foreach ((string role, string[] keywords) in TaskTypeKeywords)
        {
            if (role == "coding" && ExplicitCodeReview.IsMatch(text)) return "reviewer";
            if (keywords.Any(k => CandidatePoolRanker.ContainsTaskSignal(text, k))) return role;
        }
        return "standard";
    }

    internal static string ResolveRequestedRole(RouteRequest request) =>
        !string.IsNullOrWhiteSpace(request.Role)
            ? request.Role.Trim()
            : MapTaskTypeToRole(!string.IsNullOrWhiteSpace(request.TaskType) ? request.TaskType : request.PromptText);

    public Task<List<CandidateEvidenceDto>> GetCandidateEvidenceAsync(string role, CancellationToken ct) =>
        GetCandidateEvidenceAsync(role, includeManagedLibrary: false, ct);

    internal Task<List<CandidateEvidenceDto>> GetCandidateInspectionAsync(string role, CancellationToken ct) =>
        GetCandidateEvidenceAsync(role, includeManagedLibrary: false, ct, includeHistoricalInspection: true);

    internal static IReadOnlyDictionary<string, ModelBenchmarkSummary>? ReadHistoricalBenchmarksForInspection(
        bool includeHistory, Func<IReadOnlyList<ModelBenchmarkSummary>> list)
    {
        if (!includeHistory) return null;
        return list()
            .Where(item => !string.IsNullOrWhiteSpace(item.ModelPath))
            .GroupBy(item => item.ModelPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Take(2).ToArray())
            .Where(group => group.Length == 1 && group[0] is
                {
                    LastMeasuredUtc: { Kind: DateTimeKind.Utc }, MeasuredGeneratedTokens: > 0, MeasuredRepetitions: > 0
                }
                && !string.IsNullOrWhiteSpace(group[0].Backend) && !string.IsNullOrWhiteSpace(group[0].HardwareKey)
                && IsPositiveFiniteSpeed(group[0].AverageTokensPerSecond))
            .ToDictionary(group => group[0].ModelPath, group => group[0], StringComparer.OrdinalIgnoreCase);
    }

    private static ManagedModelInfo? ObserveHistoricalModelFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
            return new ManagedModelInfo { FilePath = path, SizeBytes = info.Length, LastWriteTimeUtc = info.LastWriteTimeUtc };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static double? CurrentHistoricalSpeed(string path, ModelBenchmarkSummary? summary) =>
        summary?.AverageTokensPerSecond is double speed && double.IsFinite(speed) && speed > 0
        && ObserveHistoricalModelFile(path) is { } current
        && ModelBenchmarkService.MatchesCurrentInstalledSpeedObservation(current, summary, DateTime.UtcNow) ? speed : null;

    private static bool IsPositiveFiniteSpeed(double? value) =>
        value is { } speed && double.IsFinite(speed) && speed > 0;

    private async Task<List<CandidateEvidenceDto>> GetCandidateEvidenceAsync(
        string role,
        bool includeManagedLibrary,
        CancellationToken ct,
        bool allowRetrievalReclaim = false,
        bool includeHistoricalInspection = false)
    {
        bool current;
        List<CandidateEvidenceDto> candidates;
        try
        {
            (current, candidates) = await RetryRoutingFitCohortAsync(
                () => ExecutionProfileStore.Current.RoutingRevision,
                (revision, token) => CollectCandidateEvidenceAsync(role, includeManagedLibrary, token,
                    allowRetrievalReclaim, includeHistoricalInspection, revision), ct).ConfigureAwait(false);
        }
        catch (RoutingProfileChangedException) when (!allowRetrievalReclaim)
        {
            // Inspection/other selectors must not get an ordinary cohort that
            // was retired while being read, even without the route refusal DTO.
            return [];
        }
        if (current) return candidates;

        // Null fit alone is not safe for routing (the standard, coding and modality
        // selectors admit unknown). Refuse Smart routing; external selector inputs
        // must not be eligible, while explicit inspection shows unknown estimates.
        if (allowRetrievalReclaim) throw new RoutingProfileChangedException();
        foreach (CandidateEvidenceDto candidate in candidates)
        {
            candidate.HardwareCompatible = includeHistoricalInspection ? null : false;
            candidate.EstimatedNeededMib = null;
            candidate.AvailableMib = null;
        }
        return candidates;
    }

    internal static async Task<(bool Current, T Observation)> RetryRoutingFitCohortAsync<T>(
        Func<long> readRevision, Func<long, CancellationToken, Task<T>> observe, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long revision = readRevision();
        T observation = await observe(revision, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        long after = readRevision();
        if (after == revision) return (true, observation);
        observation = await observe(after, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (readRevision() == after, observation);
    }

    private sealed class RoutingProfileChangedException : Exception;

    private async Task<List<CandidateEvidenceDto>> CollectCandidateEvidenceAsync(
        string role, bool includeManagedLibrary, CancellationToken ct,
        bool allowRetrievalReclaim, bool includeHistoricalInspection, long profileRevision)
    {
        string? normalizedRole = LocalAiPaths.NormalizeTextRole(role);
        if (normalizedRole == null) return new List<CandidateEvidenceDto>();

        ChatPhaseTrace.Current?.Mark("r.enter");
        List<string> paths = LocalAiPaths.ListCandidates(normalizedRole);
        ChatPhaseTrace.Current?.Mark("r.list");
        if (includeManagedLibrary)
            paths = ManagedLibraryCandidateExpander.Expand(paths, ModelDownloadService.ModelsDirectory,
                uncensoredRole: normalizedRole == "uncensored");

        string? currentAssignment = LocalAiPaths.GetRoleModelPathOrNull(normalizedRole);
        ChatPhaseTrace.Current?.Mark("r.paths");
        TextRuntimeResidency status = await _runtimeManager.GetTextResidencyAsync(ct, probeHealth: false).ConfigureAwait(false);
        ChatPhaseTrace.Current?.Mark("r.status");
        // The existing no-heavy-GPU fallback is an AUTO candidate, never a persisted role
        // replacement. Otherwise a fresh iGPU installation can only rank its 27B default,
        // load it into shared RAM, and then reject Chat for exceeding the execution budget.
        if (includeManagedLibrary && !status.GpuDetected)
        {
            string fallback = normalizedRole == "uncensored" ? LocalAiPaths.SmallUncensoredModel : LocalAiPaths.SmallModel;
            if (File.Exists(fallback) && !paths.Any(path => PathsEqual(path, fallback))) paths.Add(fallback);
        }
        // The saved cohort is descriptive; only the explicit inspection endpoint
        // reads it. It cannot authenticate current bytes or the current launch.
        var benchmarkByPath = ReadHistoricalBenchmarksForInspection(includeHistoricalInspection, _benchmarks.ListModels);

        // A static total-RAM fit wrongly ranks the bundled 4B model as launchable on busy
        // 16 GB corporate PCs. Sample once for this AUTO pass, then preserve the final
        // admission check immediately before launch to handle subsequent RAM changes.
        bool corporateAuto = CorporateMode.IsActive && includeManagedLibrary;
        SystemRamSnapshot? corporateRam = corporateAuto ? _runtimeManager.SampleCorporateAutoRam() : null;
        long fitInputsStamp = corporateAuto ? 0 : LocalAiPaths.RoutingInputsStamp();
        RoutingFitObservation? routingFit = CorporateMode.IsActive || paths.Count == 0 ? null
            : await _runtimeManager.CaptureRoutingFitObservationAsync(ct).ConfigureAwait(false);
        RefuseOrdinaryFitAfterEditionChange(routingFit);
        // Candidate file/header reads are independent, but all ordinary estimates use
        // the same captured adapter and RAM observation for this routing cohort.
        Task<HardwareFitEstimate?>[] fitTasks = !corporateAuto && paths.Count > 1
            ? paths.Select(p => Task.Run(() => EstimateHardwareFitMemoizedAsync(
                p, status.GpuDetected, fitInputsStamp, routingFit, ct), ct)).ToArray()
            : Array.Empty<Task<HardwareFitEstimate?>>();

        var results = new List<CandidateEvidenceDto>();
        for (int pathIndex = 0; pathIndex < paths.Count; pathIndex++)
        {
            string path = paths[pathIndex];
            // A per-path profile can outlive the file it was measured on.
            // Only explicit inspection reads this history; it never affects rank.
            CapabilityModelSummaryDto? summary = includeHistoricalInspection ? _profilerStore.GetModelSummary(path) : null;
            string fileName = Path.GetFileName(path);
            ModelCapabilityScorer.Assessment capability = ModelCapabilityScorer.Assess(
                fileName, null, null, summary?.CategoryPassRates, normalizedRole);
            ModelIntelligenceEstimator.Estimate intelligence =
                ModelIntelligenceEstimator.EstimateFrom(fileName, null, capability.ModelCapabilities);

            long sizeBytes = 0;
            try { sizeBytes = new FileInfo(path).Length; } catch { }
            HardwareFitEstimate? fit = corporateAuto
                ? _runtimeManager.EstimateCorporateAutoFit(path, corporateRam)
                : fitTasks.Length > 0
                    ? await fitTasks[pathIndex].ConfigureAwait(false)
                    : await EstimateHardwareFitMemoizedAsync(
                        path, status.GpuDetected, fitInputsStamp, routingFit, ct).ConfigureAwait(false);

            bool isCurrentlyLoaded = status.ActiveModelPath != null && PathsEqual(status.ActiveModelPath, path)
                && string.Equals(status.ActiveRole, normalizedRole, StringComparison.OrdinalIgnoreCase);
            results.Add(new CandidateEvidenceDto
            {
                FilePath = path,
                FileName = fileName,
                ModelCategory = capability.ModelCategory,
                ModelCapabilities = intelligence.ModelCapabilities.ToList(),
                IsCurrentAssignment = currentAssignment != null && PathsEqual(currentAssignment, path),
                IsCurrentlyLoaded = isCurrentlyLoaded,
                HistoricalCapabilityScore = capability.OverallEmpiricalScore,
                HistoricalRoleCapabilityScore = capability.RoleEmpiricalScore,
                IntelligenceScore = intelligence.Score,
                ParameterBillions = intelligence.ParameterBillions,
                IntelligenceEvidence = intelligence.Evidence,
                SizeBytes = sizeBytes,
                HardwareCompatible = ResolveCandidateCompatibility(isCurrentlyLoaded, fit?.Compatible),
                EstimatedNeededMib = fit?.NeededMib,
                AvailableMib = fit?.AvailableMib
            });
        }
        ChatPhaseTrace.Current?.Mark("r.fits");
        RefuseOrdinaryFitAfterEditionChange(routingFit);
        // A cancelled or read-only request must never unload the retrieval cache.
        // On AUTO only, recheck after releasing our own idle caches. A Corporate
        // run with no trustworthy RAM sample must not treat a release as fit.
        if (ExecutionProfileStore.Current.RoutingRevision == profileRevision
            && await RoutingRetrievalMemoryRecovery.WaitForFreshFitAsync(
            allowRetrievalReclaim, !corporateAuto || corporateRam?.IsValid == true, results,
            static () => Knowledge.KnowledgeContextProvider.Current?.ReleaseIdleRetrievalModelsForMemoryPressure() ?? 0,
            ct).ConfigureAwait(false))
        {
            RefuseOrdinaryFitAfterEditionChange(routingFit);
            if (corporateAuto)
            {
                corporateRam = _runtimeManager.SampleCorporateAutoRam();
                foreach (CandidateEvidenceDto candidate in results)
                {
                    ct.ThrowIfCancellationRequested();
                    HardwareFitEstimate? refreshed =
                        _runtimeManager.EstimateCorporateAutoFit(candidate.FilePath, corporateRam);
                    candidate.HardwareCompatible = ResolveCandidateCompatibility(candidate.IsCurrentlyLoaded, refreshed?.Compatible);
                    candidate.EstimatedNeededMib = refreshed?.NeededMib;
                    candidate.AvailableMib = refreshed?.AvailableMib;
                }
            }
            else
            {
                _fitMemo.Invalidate();
                RoutingFitObservation? refreshed = CorporateMode.IsActive ? null
                    : await _runtimeManager.CaptureRoutingFitObservationAsync(ct).ConfigureAwait(false);
                foreach (CandidateEvidenceDto c in results)
                {
                    ct.ThrowIfCancellationRequested();
                    HardwareFitEstimate? again = await EstimateHardwareFitMemoizedAsync(
                        c.FilePath, status.GpuDetected, fitInputsStamp, refreshed, ct).ConfigureAwait(false);
                    c.HardwareCompatible = ResolveCandidateCompatibility(c.IsCurrentlyLoaded, again?.Compatible);
                    c.EstimatedNeededMib = again?.NeededMib;
                    c.AvailableMib = again?.AvailableMib;
                }
            }
        }
        // A file can be replaced while fit is awaiting. Re-match observed metadata
        // after every awaited fit before attaching informational history.
        if (benchmarkByPath is not null)
        {
            foreach (CandidateEvidenceDto candidate in results)
            {
                ct.ThrowIfCancellationRequested();
                if (!benchmarkByPath.TryGetValue(candidate.FilePath, out var saved)) continue;
                candidate.BenchmarkTokensPerSecond = CurrentHistoricalSpeed(candidate.FilePath, saved);
                candidate.BenchmarkIsHistorical = candidate.BenchmarkTokensPerSecond.HasValue;
            }
        }
        ct.ThrowIfCancellationRequested();
        RefuseOrdinaryFitAfterEditionChange(routingFit);
        return results;
    }

    private static void RefuseOrdinaryFitAfterEditionChange(RoutingFitObservation? ordinaryFit)
    {
        if (!RoutingFitObservation.ModeAllows(ordinaryFit, CorporateMode.IsActive))
            throw new RoutingProfileChangedException();
    }

    /// <summary>
    /// A model that is already resident needs no additional memory to be used. The fit estimate counts memory that
    /// other applications currently hold against the execution-profile budget, so on a busy PC it can call the
    /// loaded model "incompatible" and make the router refuse a chat that the running model could answer.
    /// A resident candidate is therefore compatible; every other candidate keeps the estimate.
    /// </summary>
    internal static bool? ResolveCandidateCompatibility(bool isCurrentlyLoaded, bool? estimatedCompatible) =>
        isCurrentlyLoaded ? true : estimatedCompatible;

    /// <summary>Numbers behind a "nothing fits" refusal, so the message explains itself (closest candidate only).</summary>
    internal static string DescribeBestFitShortfall(IReadOnlyList<CandidateEvidenceDto> candidates)
    {
        CandidateEvidenceDto? closest = candidates
            .Where(c => c.EstimatedNeededMib.HasValue && c.AvailableMib.HasValue)
            .OrderBy(c => c.EstimatedNeededMib!.Value - c.AvailableMib!.Value)
            .FirstOrDefault();
        if (closest is null) return string.Empty;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        double needed = closest.EstimatedNeededMib!.Value, available = closest.AvailableMib!.Value;
        double missingGiB = Math.Max(0.1, Math.Ceiling(Math.Max(0, needed - available) / 1024d * 10d) / 10d);
        return " " + closest.FileName + " needs about " + (needed / 1024d).ToString("0.0", inv) + " GB; PaRuX can use about "
            + (available / 1024d).ToString("0.0", inv) + " GB right now. Free about " + missingGiB.ToString("0.0", inv) + " GB more.";
    }

    private CandidateEvidenceDto GetExactManagedModelEvidence(string role, string path)
    {
        string fileName = Path.GetFileName(path);
        ModelCapabilityScorer.Assessment capability = ModelCapabilityScorer.Assess(fileName, null, null, null, role);
        ModelIntelligenceEstimator.Estimate intelligence =
            ModelIntelligenceEstimator.EstimateFrom(fileName, null, capability.ModelCapabilities);
        string? currentAssignment = LocalAiPaths.GetRoleModelPathOrNull(role);
        long sizeBytes = 0;
        try { sizeBytes = new FileInfo(path).Length; } catch { }

        // The exact choice stays the same even when its historical rate is unavailable.
        // Do not list alternatives, rank this history or estimate hardware fit here.
        double? history = _benchmarks.GetCurrentSavedDecodeRate(path);
        return new CandidateEvidenceDto
        {
            FilePath = path,
            FileName = fileName,
            ModelCategory = capability.ModelCategory,
            ModelCapabilities = intelligence.ModelCapabilities.ToList(),
            IsCurrentAssignment = currentAssignment != null && PathsEqual(currentAssignment, path),
            BenchmarkTokensPerSecond = history,
            BenchmarkIsHistorical = history.HasValue,
            IntelligenceScore = intelligence.Score,
            ParameterBillions = intelligence.ParameterBillions,
            IntelligenceEvidence = intelligence.Evidence,
            SizeBytes = sizeBytes
        };
    }

    private static bool PathsEqual(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    public Task<RouteDecisionDto> ResolveAsync(RouteRequest request, CancellationToken ct) =>
        ResolveAsync(request, ct, minimumAutomaticCandidateBytes: 0);

    internal const string NoCandidateForStageSize = "no_candidate_for_stage_size";

    // Internal local worker constraint, not part of RouteRequest or the public route API.
    // It does not relax a Force/Prefer decision or a final runtime admission check.
    internal async Task<RouteDecisionDto> ResolveAsync(RouteRequest request, CancellationToken ct,
        long minimumAutomaticCandidateBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumAutomaticCandidateBytes);
        var stopwatch = Stopwatch.StartNew();
        ChatPhaseTrace.Current?.Mark("r.begin");
        string inferredMode = !string.IsNullOrWhiteSpace(request.Role) ? RouteMode.Manual : RouteMode.Auto;
        string? explicitMode = request.Mode?.Trim().ToLowerInvariant();
        string mode = explicitMode != null && RouteMode.All.Contains(explicitMode) ? explicitMode : inferredMode;
        string requestedRole = ResolveRequestedRole(request);
        string? normalizedTextRole = LocalAiPaths.NormalizeTextRole(requestedRole);
        bool scopedPrefer = !string.IsNullOrWhiteSpace(request.PreferredCandidateKey)
            || !string.IsNullOrWhiteSpace(request.PreferredCandidateRevision)
            || !string.IsNullOrWhiteSpace(request.PreferredManagedFileName);
        bool exactRegisteredForced = !string.IsNullOrWhiteSpace(request.ExactCandidateFileName);
        bool exactManagedForced = !scopedPrefer && !string.IsNullOrWhiteSpace(request.ExactManagedModelFileName);
        bool scopedForce = !scopedPrefer && (!string.IsNullOrWhiteSpace(request.ScopedCandidateKey)
            || !string.IsNullOrWhiteSpace(request.ScopedCandidateRevision));
        bool exactForced = exactRegisteredForced || exactManagedForced || scopedForce;
        if (normalizedTextRole == "standard" && !exactForced && !scopedPrefer
            && LocalAiPaths.CorporatePortableChatPinUnavailable())
        {
            var unavailable = new RouteDecisionDto
            {
                Mode = mode, RequestedRole = request.Role, TaskType = request.TaskType, ResolvedRole = normalizedTextRole,
                Success = false, FellBackToStandard = false, Swapped = false,
                Message = LocalAiPaths.CorporatePortableChatPinRecovery,
                DurationMs = stopwatch.ElapsedMilliseconds, DecidedUtc = DateTime.UtcNow,
                FailureReasonCode = "portable_chat_model_unavailable"
            };
            _decisions.Enqueue(unavailable);
            while (_decisions.Count > MaxDecisionHistory) _decisions.TryDequeue(out _);
            return unavailable;
        }
        string autoProfile = AutoIntelligenceProfile.Normalize(request.AutoProfile);
        AutoRoutingTuningDto? autoTuning = mode == RouteMode.Auto
            && autoProfile == AutoIntelligenceProfile.Custom
                ? AutoRoutingTuningStore.Get()
                : null;
        double? requiredIntelligence = mode == RouteMode.Auto
            ? CandidatePoolRanker.EstimateTaskIntelligenceDemand(request.PromptText ?? request.TaskType, requestedRole)
            : null;

        bool managedLibraryExpanded = mode == RouteMode.Auto
            && string.IsNullOrWhiteSpace(request.Role)
            && !exactForced;

        ChatPhaseTrace.Current?.Mark("r.features");
        // Warm turn: the same request features against unchanged persisted inputs, the same model still resident and no
        // evidence-qualified recommendation to apply -> reuse the earlier AUTO selection instead of re-collecting evidence.
        RouteMemoKey? memoKey = null;
        RouteMemoEntry? memoHit = null;
        string? memoRecommendationSkip = null;
        RuntimeLoadResult? memoReuse = null;
        long memoStamp = 0;
        if (mode == RouteMode.Auto && minimumAutomaticCandidateBytes == 0
            && string.IsNullOrWhiteSpace(request.Role) && !exactForced && !scopedPrefer
            && normalizedTextRole != null && autoProfile != AutoIntelligenceProfile.Custom && !CorporateMode.IsActive)
        {
            memoKey = new RouteMemoKey(mode, requestedRole, normalizedTextRole, autoProfile, requiredIntelligence ?? 0,
                AutoTrivialTurnPolicy.IsTrivial(request.PromptText ?? request.TaskType, requestedRole, autoProfile),
                managedLibraryExpanded, ExecutionProfileStore.Current.RoutingRevision);
            ChatPhaseTrace.Current?.Mark("r.memo_key");
            memoStamp = ComputeRoutingStamp();
            ChatPhaseTrace.Current?.Mark("r.memo_stamp");
            // A single-candidate pool is remembered without the prompt features (nothing was ranked), so different prompts share it.
            if ((_memo.TryGet(memoKey, memoStamp, out RouteMemoEntry? remembered)
                    || _memo.TryGet(memoKey.WithoutPromptFeatures(), memoStamp, out remembered)) && remembered is not null
                && await _runtimeManager.TryReuseActiveExactCandidateAsync(
                    remembered.Role, remembered.SelectedPath, ct).ConfigureAwait(false) is { } reusedResult)
            {
                RecommendedRoute? recommendedNow = null;
                if (_recommendation is not null && normalizedTextRole == "standard" && autoProfile == AutoIntelligenceProfile.Balanced)
                    (recommendedNow, memoRecommendationSkip) = await _recommendation.ConsultAsync(ct).ConfigureAwait(false);
                // The resident probe and recommendation consultation both await.
                // Recheck the exact entry and persisted choices before bypassing a fresh route.
                if (recommendedNow is null
                    && _memo.IsCurrentAfterProbe(remembered, ComputeRoutingStamp())
                    && memoKey.MatchesExecutionProfile(ExecutionProfileStore.Current.RoutingRevision))
                {
                    ChatPhaseTrace.Current?.Mark("r.memo_reuse");
                    memoHit = remembered;
                    memoReuse = reusedResult;
                }
            }
        }

        // An exact managed-model lock cannot select from alternatives. Avoid collecting
        // per-candidate hardware and capability evidence on this latency-sensitive path;
        // EnsureExactCandidateLoadedAsync still applies the strict live admission checks.
        List<CandidateEvidenceDto> candidates;
        try
        {
            candidates = memoHit is not null
                ? new List<CandidateEvidenceDto>(memoHit.Candidates)
                : normalizedTextRole != null && !scopedForce
                && (!exactManagedForced || exactRegisteredForced)
                ? await GetCandidateEvidenceAsync(normalizedTextRole, managedLibraryExpanded, ct, allowRetrievalReclaim: true)
                : new List<CandidateEvidenceDto>();
        }
        catch (RoutingProfileChangedException) { return RefuseUnstableExecutionProfile(); }
        ChatPhaseTrace.Current?.Mark("r.evidence");
        int candidatesConsidered = candidates.Count;
        CandidateEvidenceDto? selectedEvidence = null;
        RuntimeLoadResult result;
        string? recommendationSkip = null;
        string? escalationNote = null;
        bool recommendedApplied = false;
        string? admittedWinnerSha256 = null;
        bool noCandidateForStageSize = false;
        Action? markStageSizeRefusal = minimumAutomaticCandidateBytes > 0
            ? () => noCandidateForStageSize = true : null;
        bool scopedPreferApplied = false;
        string? scopedPreferenceFallbackReason = null;
        if (memoHit is not null)
        {
            selectedEvidence = memoHit.Selected;
            escalationNote = memoHit.EscalationNote;
            recommendationSkip = memoRecommendationSkip;
        }

        string? capabilityContentProfile = null;

        async Task<RuntimeLoadResult> ResolveAutomaticallyAsync()
        {
            if (memoHit is not null)
            {
                ChatPhaseTrace.Current?.Mark("r.memo_hit");
                return memoReuse!;
            }
            // Evidence-qualified recommendation: explicit AUTO only, Standard x Balanced only, after every lock,
            // Force and Prefer attempt. Any doubt falls through to the ordinary ranker, and the reason is reported.
            RuntimeLoadResult? recommended = null;
            // Corporate AUTO must never bypass the same live CPU admission ranking with
            // a performance-recommendation whose evidence could predate this RAM sample.
            if (capabilityContentProfile is null && minimumAutomaticCandidateBytes == 0
                && !CorporateMode.IsActive && _recommendation is not null
                && mode == RouteMode.Auto && string.IsNullOrWhiteSpace(request.Role)
                && normalizedTextRole == "standard" && autoProfile == AutoIntelligenceProfile.Balanced)
            {
                (RecommendedRoute? route, string? skip) = await _recommendation.ConsultAsync(ct).ConfigureAwait(false);
                recommendationSkip = skip;
                // The consult is repeated once the exclusive writer is held; if the winner changed while we
                // waited (promote/rollback in between), the stale one is never loaded and we re-consult once.
                for (int attempt = 0; route is not null && attempt < 2; attempt++)
                {
                    RecommendedRoute current = route;
                    bool changed = false;
                    async Task<bool> SameAsync(CancellationToken token)
                    {
                        (RecommendedRoute? now, _) = await _recommendation.ConsultAsync(token).ConfigureAwait(false);
                        // A newer Active comparison, even for these same bytes, must be consulted afresh.
                        bool same = now == current;
                        if (!same) changed = true;
                        return same;
                    }
                    RuntimeLoadResult attemptResult = await LoadScopedForceAsync(new RouteRequest
                    {
                        Role = "standard", Mode = RouteMode.Manual, ExactManagedModelFileName = current.ManagedFileName,
                        ScopedCandidateKey = current.CandidateKey, ScopedCandidateRevision = current.Revision
                    }, normalizedTextRole, ct, SameAsync, current).ConfigureAwait(false);
                    if (attemptResult.Success)
                    {
                        recommended = attemptResult;
                        recommendedApplied = true;
                        admittedWinnerSha256 = ModelDiscoveryIdentity.NormalizeSha256(current.Sha256);
                        break;
                    }
                    if (changed && attempt == 0)
                    {
                        (route, recommendationSkip) = await _recommendation.ConsultAsync(ct).ConfigureAwait(false);
                        continue;
                    }
                    recommendationSkip = changed ? "recommendation_changed_during_load" : "recommended_winner_not_admitted";
                    break;
                }
            }

            return recommended ?? await SelectAndLoadAsync(
                requestedRole, normalizedTextRole, requestedRole, candidates, mode,
                request.PromptText ?? request.TaskType, autoProfile, autoTuning, ct,
                evidence => selectedEvidence = evidence, note => escalationNote = note,
                minimumAutomaticCandidateBytes, markStageSizeRefusal, capabilityContentProfile);
        }

        // Per-capability Automatic / Prefer / Force (stored). Explicit locks, scoped overrides and manual roles win.
        CapabilityModeOverride? capOverride = null;
        CapabilityRouteOutcome? capGate = null;
        string? capabilityId = CapabilityForTextRole(normalizedTextRole);
        var capTrace = new List<string>();
        if (capabilityId is not null && mode == RouteMode.Auto && string.IsNullOrWhiteSpace(request.Role)
            && !exactForced && !scopedPrefer && memoHit is null)
        {
            try { capOverride = CapabilityRoutingPreferenceStore.GetCapabilityMode(capabilityId, CapabilityModeRoot); }
            catch (InvalidDataException)
            {
                // Fail closed: a corrupt override store is never silently treated as Automatic.
                var broken = new RouteDecisionDto
                {
                    Mode = mode, RequestedRole = null, TaskType = request.TaskType, ResolvedRole = normalizedTextRole!,
                    FellBackToStandard = false, Success = false, Swapped = false,
                    Message = "The capability routing overrides need repair before routing can continue; no model was loaded.",
                    DurationMs = stopwatch.ElapsedMilliseconds, DecidedUtc = DateTime.UtcNow,
                    FailureReasonCode = "override_store_corrupt", EffectiveOverrideMode = ScopedRouteMode.Force,
                    SelectionReason = "capability_override_store_corrupt"
                };
                broken.FallbackTrace.Add("force_refused:override_store_corrupt:no_substitution");
                _decisions.Enqueue(broken);
                return broken;
            }
            if (capOverride.Mode != ScopedRouteMode.Automatic)
            {
                List<CandidateEvidenceDto> pool = new(candidates);
                if (capOverride.ModelId is { } wanted
                    && pool.All(c => !string.Equals(c.FileName, wanted, StringComparison.OrdinalIgnoreCase))
                    && IsSafeManagedFileName(wanted))
                {
                    try
                    {
                        string managed = ModelDownloadService.ResolveManagedModelPath(wanted);
                        if (File.Exists(managed)) pool.Add(GetExactManagedModelEvidence(normalizedTextRole!, managed));
                    }
                    catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException) { }
                }
                bool gaming = (await _runtimeManager.GetTextResidencyAsync(ct, probeHealth: false).ConfigureAwait(false)).GamingActive;
                string profile = normalizedTextRole == "uncensored"
                    ? ModelContentProfileIds.Uncensored : ModelContentProfileIds.Standard;
                capabilityContentProfile = profile;
                var facts = pool.Select(c => LocalCapabilityRoutingFact(c, capabilityId)).ToList();
                CapabilityRouteOutcome proposed = CapabilityRouteResolver.Resolve(new CapabilityRouteContext(capabilityId, profile,
                    gaming, LocalOnly: true, CloudConsent: false,
                    new InstalledRuntime(null, ComponentOwnership.SYSTEM_DETECTED)), capOverride, facts);
                capTrace.AddRange(proposed.FallbackTrace);
                var proposedEvidence = pool.FirstOrDefault(c => c.FileName == proposed.ChosenModelId);
                (capGate, selectedEvidence) = ConstrainLocalCapabilityOverride(
                    proposed, proposedEvidence, minimumAutomaticCandidateBytes, capTrace);
            }
        }

        ChatPhaseTrace.Current?.Mark("r.capmode");
        if (capGate is { Success: false })
        {
            result = Failure(normalizedTextRole!, capGate.Explanation);
        }
        else if (capGate is { Success: true })
        {
            string chosenPath = selectedEvidence?.FilePath ?? ModelDownloadService.ResolveManagedModelPath(capGate.ChosenModelId!);
            try { result = await _runtimeManager.EnsureExactCandidateLoadedAsync(normalizedTextRole!, chosenPath, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = Failure(normalizedTextRole!, "The model could not be loaded safely (" + ex.GetType().Name + ").");
            }
            if (!result.Success && capOverride!.Mode == ScopedRouteMode.Force)
            {
                capTrace.Add("force_refused:load_failed:no_substitution");
                result = Failure(normalizedTextRole!, "Forced model \"" + capOverride.ModelId
                    + "\" could not be loaded safely; no model was substituted. " + result.Message);
            }
            else if (!result.Success)
            {
                capTrace.Add("prefer_unavailable:" + (ClassifyCapabilityPreferenceReason(result.Message) ?? "reliability"));
                selectedEvidence = null;
                result = await ResolveAutomaticallyAsync().ConfigureAwait(false);
            }
        }
        else if (scopedForce)
        {
            result = await LoadScopedForceAsync(request, normalizedTextRole, ct).ConfigureAwait(false);
        }

        else if (scopedPrefer)
        {
            RuntimeLoadResult preferred = await LoadScopedForceAsync(new RouteRequest
            {
                Role = normalizedTextRole,
                Mode = RouteMode.Manual,
                ExactManagedModelFileName = request.PreferredManagedFileName,
                ScopedCandidateKey = request.PreferredCandidateKey,
                ScopedCandidateRevision = request.PreferredCandidateRevision,
                ScopedInstalledFilePin = request.ScopedInstalledFilePin
            }, normalizedTextRole, ct).ConfigureAwait(false);
            if (preferred.Success)
            {
                result = preferred;
                scopedPreferApplied = true;
            }
            else if (ClassifyCapabilityPreferenceReason(preferred.Message) is { } fallbackReason)
            {
                scopedPreferenceFallbackReason = fallbackReason;
                result = await ResolveAutomaticallyAsync().ConfigureAwait(false);
            }
            else
            {
                result = preferred;
            }
        }
        else if (exactRegisteredForced)
        {
            string requestedFile = request.ExactCandidateFileName!.Trim();
            bool safeSimpleName = IsSafeManagedFileName(requestedFile);
            selectedEvidence = safeSimpleName
                ? candidates.FirstOrDefault(candidate =>
                    string.Equals(candidate.FileName, requestedFile, StringComparison.OrdinalIgnoreCase))
                : null;

            if (normalizedTextRole == null)
                result = Failure(requestedRole, "Exact candidate override is supported only for text-model roles.");
            else if (selectedEvidence == null)
                result = Failure(normalizedTextRole,
                    "The forced model \"" + requestedFile + "\" is not a registered candidate for role \""
                    + normalizedTextRole + "\". PaRuX did not substitute another model.");
            else if (!ToolModelRouteObservation.MatchesPreloadObservation(request, normalizedTextRole, selectedEvidence))
                result = Failure(normalizedTextRole, "The reviewed tool model no longer matches the current file or hardware fit. No model was substituted.");
            else
                result = await _runtimeManager.EnsureExactCandidateLoadedAsync(
                    normalizedTextRole, selectedEvidence.FilePath, ct);
        }
        else if (exactManagedForced)
        {
            string requestedFile = request.ExactManagedModelFileName!.Trim();
            if (normalizedTextRole == null)
                result = Failure(requestedRole, "Exact managed-model override is supported only for text-model roles.");
            else if (!IsSafeManagedFileName(requestedFile))
                result = Failure(normalizedTextRole,
                    "The manual model lock is not a safe managed GGUF file name. PaRuX did not substitute another model.");
            else
            {
                try
                {
                    string managedPath = ModelDownloadService.ResolveManagedModelPath(requestedFile);
                    selectedEvidence = GetExactManagedModelEvidence(normalizedTextRole, managedPath);
                    result = await _runtimeManager.EnsureExactCandidateLoadedAsync(normalizedTextRole, managedPath, ct);
                }
                catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
                {
                    result = Failure(normalizedTextRole,
                        "The manually locked model \"" + requestedFile + "\" is unavailable: " + ex.Message
                        + " PaRuX did not substitute another model.");
                }
            }
        }
        else
        {
            result = await ResolveAutomaticallyAsync().ConfigureAwait(false);
        }

        bool fellBack = false;
        List<CandidateEvidenceDto>? fallbackEvidence = null;
        CandidateEvidenceDto? fallbackRankedCandidate = null;
        bool wasTextRoleRequest = normalizedTextRole != null;
        if (capabilityContentProfile != ModelContentProfileIds.Uncensored
            && ShouldFallBackToStandard(exactForced || capOverride?.Mode == ScopedRouteMode.Force, scopedPrefer,
                scopedPreferenceFallbackReason is not null, result.Success, wasTextRoleRequest, result.Role))
        {
            fellBack = true;
            noCandidateForStageSize = false;
            try
            {
                fallbackEvidence = await GetCandidateEvidenceAsync(
                    "standard", managedLibraryExpanded, ct, allowRetrievalReclaim: true).ConfigureAwait(false);
            }
            catch (RoutingProfileChangedException) { return RefuseUnstableExecutionProfile(); }
            candidatesConsidered += fallbackEvidence.Count;
            result = await SelectAndLoadAsync(
                "standard", "standard", requestedRole, fallbackEvidence, mode,
                request.PromptText ?? request.TaskType, autoProfile, autoTuning, ct,
                evidence => selectedEvidence = fallbackRankedCandidate = evidence, note => escalationNote = note,
                minimumAutomaticCandidateBytes, markStageSizeRefusal, capabilityContentProfile);
        }

        // A selected proposal is not evidence that the operation loaded it.
        // On SMART role fallback, never reuse the failed role's proposal.
        CandidateEvidenceDto? smartEvidence = mode == RouteMode.Smart
            ? BindSmartRouteEvidence(result, fellBack ? fallbackRankedCandidate : selectedEvidence)
            : null;

        // A post-load path lookup can identify a configured role model, but cannot prove it won ranking.
        bool regularPerformance = mode == RouteMode.Performance && !exactForced && !scopedForce
            && !scopedPreferApplied && !recommendedApplied;
        CandidateEvidenceDto? performanceEvidence = regularPerformance
            ? BindRankedRouteEvidence(result, fellBack ? fallbackRankedCandidate : selectedEvidence)
            : null;

        bool regularFitRanking = mode is (RouteMode.Quality or RouteMode.LowVram) && !exactForced && !scopedForce
            && !scopedPreferApplied && !recommendedApplied;
        CandidateEvidenceDto? fitRankedEvidence = regularFitRanking
            ? BindRankedRouteEvidence(result, fellBack ? fallbackRankedCandidate : selectedEvidence)
            : null;

        if (selectedEvidence == null && result.ModelPath != null)
        {
            selectedEvidence = candidates.FirstOrDefault(candidate => PathsEqual(candidate.FilePath, result.ModelPath));
            if (selectedEvidence == null && fallbackEvidence is not null)
                selectedEvidence = fallbackEvidence.FirstOrDefault(candidate => PathsEqual(candidate.FilePath, result.ModelPath));
        }

        if (memoKey is not null)
        {
            if (memoHit is null && memoKey.MatchesExecutionProfile(ExecutionProfileStore.Current.RoutingRevision)
                && result.Success && !fellBack && !recommendedApplied && !scopedPreferApplied
                && selectedEvidence is not null && result.ModelPath is not null
                && PathsEqual(selectedEvidence.FilePath, result.ModelPath)
                && (capOverride is null || capOverride.Mode == ScopedRouteMode.Automatic)
                && candidates.Count > 0)
            {
                _memo.Store(new RouteMemoEntry
                {
                    Key = candidates.Count <= 1 ? memoKey.WithoutPromptFeatures() : memoKey, Stamp = memoStamp, CreatedTicks = _memo.NowTicks,
                    SelectedPath = result.ModelPath, Role = normalizedTextRole!,
                    Candidates = candidates, Selected = selectedEvidence, EscalationNote = escalationNote
                });
            }
            else if (!result.Success) _memo.Invalidate();
        }

        stopwatch.Stop();
        CandidateEvidenceDto? reportedEvidence = mode == RouteMode.Smart ? smartEvidence : selectedEvidence;
        if (regularPerformance) reportedEvidence = performanceEvidence;
        if (regularFitRanking) reportedEvidence = fitRankedEvidence;
        string? smartOutcomeNote = mode == RouteMode.Smart && !scopedForce && !scopedPreferApplied && !exactForced
            ? DescribeUnverifiedSmartEvidence(result, smartEvidence) : null;
        string selectionReason = scopedForce ? "explicit_user_scoped_force_fresh_exact_candidate"
            : scopedPreferApplied ? "explicit_user_scoped_prefer_fresh_exact_candidate"
            : recommendedApplied ? ChatModelSelectionBasisWire.LegacyRecommendationReason
            : smartOutcomeNote ?? (regularPerformance ? DescribeUnverifiedPerformanceEvidence(result, performanceEvidence) : null)
            ?? (regularFitRanking ? DescribeUnverifiedFitRankingEvidence(result, fitRankedEvidence, mode) : null)
            ?? (ExplainSelection(
            mode, requestedRole, exactRegisteredForced, exactManagedForced,
            candidatesConsidered, reportedEvidence, autoProfile, requiredIntelligence,
            managedLibraryExpanded, autoTuning)
            + (recommendationSkip is null ? string.Empty : " (recommendation not used: " + recommendationSkip + ")")
            + (escalationNote is null ? string.Empty : " " + escalationNote));
        string decisionMessage = fellBack
            ? "Requested role \"" + requestedRole + "\" unavailable; fell back to standard. " + result.Message
            : result.Message;
        var decision = new RouteDecisionDto
        {
            Mode = mode,
            RequestedRole = !string.IsNullOrWhiteSpace(request.Role) ? requestedRole : null,
            TaskType = string.IsNullOrWhiteSpace(request.Role) ? request.TaskType : null,
            ResolvedRole = result.Role,
            FellBackToStandard = fellBack,
            Success = result.Success,
            Swapped = WasRuntimeSwapped(result.Success, result.Message),
            ModelPath = result.ModelPath,
            Message = decisionMessage,
            DurationMs = stopwatch.ElapsedMilliseconds,
            DecidedUtc = DateTime.UtcNow,
            CandidatesConsidered = candidatesConsidered,
            ExactCandidateForced = exactRegisteredForced,
            ExactManagedModelForced = exactManagedForced,
            AutoProfile = mode == RouteMode.Auto ? autoProfile : null,
            RequiredIntelligenceScore = requiredIntelligence,
            SelectedIntelligenceScore = reportedEvidence?.IntelligenceScore,
            SelectedBenchmarkTokensPerSecond = reportedEvidence?.BenchmarkTokensPerSecond,
            SelectedBenchmarkIsHistorical = reportedEvidence?.BenchmarkIsHistorical == true,
            SelectionReason = selectionReason,
            SelectionBasis = recommendedApplied && admittedWinnerSha256 is not null && result.Success && !fellBack && !scopedPrefer
                && (capOverride is null || capOverride.Mode == ScopedRouteMode.Automatic)
                ? ChatModelSelectionBasis.VerifiedLocalComparison : null,
            FailureReasonCode = result.Success ? null
                : noCandidateForStageSize ? NoCandidateForStageSize
                : scopedForce ? ClassifyCapabilityPreferenceReason(result.Message) ?? "safety"
                : null
        };
        if (scopedPreferenceFallbackReason is { } reason)
            ApplyCapabilityPreferenceFallback(decision, reason, result.ModelPath ?? selectedEvidence?.FilePath);
        decision.EffectiveOverrideMode = scopedForce || exactManagedForced || exactRegisteredForced ? ScopedRouteMode.Force
            : scopedPrefer ? ScopedRouteMode.Prefer
            : capOverride?.Mode ?? ScopedRouteMode.Automatic;
        if (capOverride is { Mode: not ScopedRouteMode.Automatic })
        {
            decision.FallbackTrace.AddRange(capTrace);
            if (!decision.Success && decision.FailureReasonCode != NoCandidateForStageSize)
                decision.FailureReasonCode = capGate is { Success: false } ? capGate.RefusalCode : "load_failed";
            if (capGate is not null && capOverride.Mode == ScopedRouteMode.Prefer && (capTrace.Count > 0 || !capGate.Success))
                decision.Message = capGate.Explanation + " " + decision.Message;
            decision.SelectionReason = capGate is { Success: false } ? "capability_override_refused_" + capGate.RefusalCode
                : capOverride.Mode == ScopedRouteMode.Force
                    ? (decision.Success ? "capability_force_applied" : "capability_force_load_failed")
                    : "capability_prefer_" + (capTrace.Count > 0 ? "fallback" : "applied");
        }
        if (decision.PreferenceFallbackReason is { } fallbackCode)
            decision.FallbackTrace.Add("prefer_unavailable:" + fallbackCode + "->" + (decision.PreferenceFallbackModel ?? "none"));
        if (decision.FellBackToStandard) decision.FallbackTrace.Add("role_fallback:standard");
        if (!decision.Success && decision.EffectiveOverrideMode == ScopedRouteMode.Force)
            decision.FallbackTrace.Add("force_refused:" + (decision.FailureReasonCode ?? "unavailable") + ":no_substitution");

        if (decision.SelectionBasis == ChatModelSelectionBasis.VerifiedLocalComparison && admittedWinnerSha256 is not null)
            ComparisonWitnesses.Add(decision, new(admittedWinnerSha256));

        _decisions.Enqueue(decision);
        while (_decisions.Count > MaxDecisionHistory) _decisions.TryDequeue(out _);
        return decision;

        RouteDecisionDto RefuseUnstableExecutionProfile()
        {
            var refused = new RouteDecisionDto
            {
                Mode = mode, RequestedRole = string.IsNullOrWhiteSpace(request.Role) ? null : request.Role,
                TaskType = string.IsNullOrWhiteSpace(request.Role) ? request.TaskType : null,
                ResolvedRole = normalizedTextRole ?? requestedRole,
                FellBackToStandard = false, Success = false, Swapped = false,
                Message = "The Execution Profile or edition changed while checking model fit. Retry when the configuration is stable.",
                DurationMs = stopwatch.ElapsedMilliseconds, DecidedUtc = DateTime.UtcNow,
                FailureReasonCode = "execution_profile_changed"
            };
            _decisions.Enqueue(refused);
            while (_decisions.Count > MaxDecisionHistory) _decisions.TryDequeue(out _);
            return refused;
        }
    }

    // A scheduled stage's private size floor is an admission constraint, not
    // a change to the registered override, its authority, or general routing.
    // A named local-file lane marker can reject a cross-lane choice. Its
    // absence preserves existing Standard model behavior without asserting
    // publisher provenance or inferring the lane from the requested role.
    internal static string LocalCapabilityRoutingLane(CandidateEvidenceDto candidate) =>
        ModelLaneClassifier.Assign(null, Path.GetFileName(candidate.FilePath), null).Lane;

    internal static CapabilityRouteCandidate LocalCapabilityRoutingFact(CandidateEvidenceDto candidate, string capabilityId) =>
        new(candidate.FileName, new[] { capabilityId }, LocalCapabilityRoutingLane(candidate),
            candidate.HardwareCompatible != false, candidate.IntelligenceScore ?? 0);

    internal static IReadOnlyList<CandidateEvidenceDto> FilterLocalCapabilityRoutingLane(
        IReadOnlyList<CandidateEvidenceDto> candidates, string requiredProfile) =>
        candidates.Where(candidate => LocalCapabilityRoutingLane(candidate) == requiredProfile).ToArray();

    internal static (CapabilityRouteOutcome? Gate, CandidateEvidenceDto? Selected) ConstrainLocalCapabilityOverride(
        CapabilityRouteOutcome gate, CandidateEvidenceDto? selected, long minimumBytes, List<string> trace)
    {
        if (minimumBytes == 0 || !gate.Success
            || (selected is not null && string.Equals(gate.ChosenModelId, selected.FileName, StringComparison.Ordinal)
                && selected.SizeBytes >= minimumBytes && HasObservedStageModelSize(selected.FilePath, minimumBytes)))
            return (gate, selected);

        if (gate.Mode == ScopedRouteMode.Prefer)
        {
            trace.Add("prefer_unavailable:" + NoCandidateForStageSize);
            return (null, null); // resume the ordinary, size-qualified automatic path
        }

        return (gate with
        {
            Success = false, ChosenModelId = null, RefusalCode = NoCandidateForStageSize,
            Explanation = "The forced model does not meet the stage's size requirement. No other model was substituted."
        }, null);
    }

    // Point-in-time local file metadata only, not a fingerprint, model quality,
    // load success, or proof that the same bytes will remain on disk.
    internal static bool HasObservedStageModelSize(string? path, long minimumBytes)
    {
        if (minimumBytes == 0) return true;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        try { return new FileInfo(path).Length >= minimumBytes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException) { return false; }
    }

    internal static bool WasRuntimeSwapped(bool success, string message) =>
        success && !message.Contains("reused, no swap", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldFallBackToStandard(bool exactForced, bool scopedPrefer,
        bool preferenceFallbackAllowed, bool resultSuccess, bool wasTextRoleRequest, string? resolvedRole) =>
        !exactForced && (!scopedPrefer || preferenceFallbackAllowed) && !resultSuccess && wasTextRoleRequest
        && !string.Equals(resolvedRole, "standard", StringComparison.OrdinalIgnoreCase);

    internal static string? ClassifyCapabilityPreferenceReason(string message)
    {
        if (message.Contains("Gaming hard-off", StringComparison.OrdinalIgnoreCase)) return null;
        if (message.Contains("hardware budget", StringComparison.OrdinalIgnoreCase)
            || message.Contains("memory and Execution Profile budget", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not loadable on current hardware", StringComparison.OrdinalIgnoreCase))
            return "resource";
        if (message.Contains("identity is invalid", StringComparison.OrdinalIgnoreCase)
            || message.Contains("no longer active or exact", StringComparison.OrdinalIgnoreCase))
            return "compatibility";
        if (message.Contains("could not be safely loaded", StringComparison.OrdinalIgnoreCase))
            return "reliability";
        return null;
    }

    internal static void ApplyCapabilityPreferenceFallback(RouteDecisionDto automaticDecision,
        string reason, string? fallbackModelPath)
    {
        ArgumentNullException.ThrowIfNull(automaticDecision);
        if (reason is not ("compatibility" or "resource" or "reliability"))
            throw new ArgumentOutOfRangeException(nameof(reason), "Unsupported capability preference fallback reason.");

        string? fallbackModel = ModelFileDisplayName.GetLeaf(automaticDecision.ModelPath ?? fallbackModelPath);
        automaticDecision.PreferenceFallbackReason = reason;
        automaticDecision.PreferenceFallbackModel = fallbackModel;
        automaticDecision.SelectionReason = "scoped_preference_fallback_" + reason
            + (fallbackModel is null ? string.Empty : "_to_" + fallbackModel);
        automaticDecision.Message = "Preferred candidate was unavailable for " + reason + "; automatic fallback selected "
            + (fallbackModel ?? "no model") + ". " + automaticDecision.Message;
    }

    private async Task<RuntimeLoadResult> LoadScopedForceAsync(RouteRequest request,
        string? normalizedRole, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? stillWanted = null, RecommendedRoute? recommended = null)
    {
        if (normalizedRole is null || _candidateEvidence is null
            || !ModelDiscoveryIdentity.IsSafeKey(request.ScopedCandidateKey)
            || string.IsNullOrWhiteSpace(request.ScopedCandidateRevision)
            || !IsSafeManagedFileName(request.ExactManagedModelFileName ?? string.Empty))
            return Failure(normalizedRole ?? request.Role ?? string.Empty, "The scoped Force identity is invalid; no model was substituted.");

        string file = request.ExactManagedModelFileName!;
        CandidateEvidenceIdentity? initial = _candidateEvidence.TryCaptureProvenanceSnapshot(
            request.ScopedCandidateKey!, file);
        // A saved byte pin expires rather than becoming a different user's choice by location.
        // This refusal is terminal even for Prefer; automatic routing could select the same changed file.
        if (request.ScopedInstalledFilePin is { } pin && !pin.Matches(initial))
            return Failure(normalizedRole, ScopedInstalledFileChangedMessage);
        if (initial is null || initial.Revision != request.ScopedCandidateRevision)
            return Failure(normalizedRole, "The scoped Force Candidate is no longer active or exact; no model was substituted.");
        // The key describes the publisher location, not the current file bytes.
        // Never load fresh provenance under an older measured comparison.
        if (recommended is not null && !recommended.MatchesCandidate(initial))
            return Failure(normalizedRole, "The measured recommendation no longer matches the managed Candidate bytes.");

        string path = Path.Combine(_candidateEvidence.ModelsDirectory, file);
        try
        {
            RuntimeLoadResult loaded = await _runtimeManager.EnsureFreshExactCandidateLoadedAsync(
                normalizedRole, path, initial.LocalSha256,
                () => _candidateEvidence.TryOpenManagedFileReadLease(file, initial.SizeBytes),
                async token =>
                {
                    token.ThrowIfCancellationRequested();
                    // Evaluated after the writer is held: a recommendation that changed while we waited is not loaded.
                    bool wanted = stillWanted is null || await stillWanted(token).ConfigureAwait(false);
                    return wanted
                        && _candidateEvidence.IsProvenanceSnapshotCurrent(initial)
                        && _candidateEvidence.IsManagedFilePathCurrent(file, initial.SizeBytes);
                }, ct).ConfigureAwait(false);
            if (!loaded.Success && request.ScopedInstalledFilePin is { } saved
                && (!saved.Matches(_candidateEvidence.TryCaptureProvenanceSnapshot(request.ScopedCandidateKey!, file))
                    || IsScopedByteIdentityChange(loaded.Message)
                    || loaded.Message.Contains("Candidate file is missing or unsafe", StringComparison.OrdinalIgnoreCase)
                    || loaded.Message.Contains("Candidate file or runtime is unavailable", StringComparison.OrdinalIgnoreCase)
                    || loaded.Message.Contains("verification failed", StringComparison.OrdinalIgnoreCase)
                    || loaded.Message.Contains("changed during fresh load", StringComparison.OrdinalIgnoreCase)))
                return Failure(normalizedRole, ScopedInstalledFileChangedMessage);
            return loaded.Success ? loaded : Failure(normalizedRole,
                "The scoped Force Candidate could not be safely loaded because "
                + ExplainScopedForceFailure(loaded.Message) + ". No model was substituted.");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            return Failure(normalizedRole, request.ScopedInstalledFilePin is not null
                ? ScopedInstalledFileChangedMessage
                : "The scoped Force Candidate could not be safely loaded; no model was substituted.");
        }
    }

    internal const string ScopedInstalledFileChangedMessage =
        "The installed model could not be verified against the saved selection. Review it in Model Routing. No model was substituted. / "
        + "Non è stato possibile verificare che il modello installato corrisponda alla scelta salvata. Controllalo in Instradamento modelli. Nessun modello è stato sostituito.";

    private static bool IsScopedByteIdentityChange(string message) =>
        message.Contains("Candidate bytes changed", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Candidate identity changed", StringComparison.OrdinalIgnoreCase);

    private static string ExplainScopedForceFailure(string message)
    {
        if (message.Contains("Gaming hard-off", StringComparison.OrdinalIgnoreCase)) return "Gaming hard-off is active";
        if (IsScopedByteIdentityChange(message))
            return "the Candidate identity or bytes changed after selection";
        if (message.Contains("not loadable on current hardware", StringComparison.OrdinalIgnoreCase))
            return "the Candidate does not fit the current hardware budget";
        if (message.Contains("runtime could not be stopped", StringComparison.OrdinalIgnoreCase)
            || message.Contains("could not be confirmed stopped", StringComparison.OrdinalIgnoreCase))
            return "the resident runtime could not be stopped and verified safely";
        if (message.Contains("verification failed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("changed during fresh load", StringComparison.OrdinalIgnoreCase))
            return "post-load checks did not confirm the exact resident bytes";
        if (message.Contains("unavailable", StringComparison.OrdinalIgnoreCase))
            return "the local model file or runtime is unavailable";
        return "the exact local runtime load failed";
    }

    private async Task<RuntimeLoadResult> SelectAndLoadAsync(
        string roleToLoad,
        string? normalizedTextRole,
        string rankingRole,
        IReadOnlyList<CandidateEvidenceDto> candidates,
        string mode,
        string? promptText,
        string autoProfile,
        AutoRoutingTuningDto? autoTuning,
        CancellationToken ct,
        Action<CandidateEvidenceDto?> capture,
        Action<string?>? explainEscalation = null,
        long minimumAutomaticCandidateBytes = 0,
        Action? noteMissingStageCandidate = null,
        string? requiredCapabilityProfile = null)
    {
        bool automaticMode = CandidatePoolRanker.IsAutomaticallyRanked(mode);
        if (requiredCapabilityProfile is not null)
        {
            candidates = FilterLocalCapabilityRoutingLane(candidates, requiredCapabilityProfile);
            if (candidates.Count == 0)
            {
                capture(null);
                return Failure(normalizedTextRole ?? roleToLoad,
                    "No installed fallback matches the capability's content profile; no default model was started.");
            }
        }
        bool requireQualifiedCandidate = automaticMode && normalizedTextRole is not null && minimumAutomaticCandidateBytes > 0;
        if (requireQualifiedCandidate)
        {
            candidates = FilterObservedAutomaticStageCandidates(candidates, minimumAutomaticCandidateBytes, ct);
            if (candidates.Count == 0)
            {
                capture(null);
                noteMissingStageCandidate?.Invoke();
                return Failure(normalizedTextRole!, "No installed model meets the stage's current size requirement; no model was started.");
            }
        }
        IReadOnlyList<CandidateEvidenceDto>? corporateAllCandidates = null;
        if (automaticMode && normalizedTextRole != null && CorporateMode.IsActive && mode == RouteMode.Auto)
        {
            corporateAllCandidates = candidates;
            // A manual lock or explicit role never reaches this automatic pool. Unknown
            // OS RAM and candidates that cannot fit must not be promoted as successful
            // AUTO suggestions. No model installation, profile widening or forced swap.
            IReadOnlyList<CandidateEvidenceDto> beforeFit = candidates;
            candidates = EligibleCorporateAutoCandidates(candidates);
            if (candidates.Count == 0)
                return Failure(normalizedTextRole,
                    "No installed Corporate CPU model fits the memory available right now."
                    + DescribeBestFitShortfall(beforeFit)
                    + " Close a heavy application or browser tabs you do not need and try again, or choose a smaller installed model in Model Hub. "
                    + "No other application was stopped.");
        }
        if (automaticMode && normalizedTextRole != null && candidates.Count > 0)
        {
            IReadOnlyList<CandidateEvidenceDto> fitPool = CandidatePoolRanker.ExcludeIncompatible(candidates);
            if (fitPool.Count == 0)
                return Failure(normalizedTextRole, "No candidate fits the current memory and Execution Profile budget. Free memory or choose a smaller model."
                    + DescribeBestFitShortfall(candidates));
            IReadOnlyList<CandidateEvidenceDto> pool = mode == RouteMode.Auto
                ? AutoTrivialTurnPolicy.Narrow(fitPool, promptText, rankingRole, autoProfile)
                : fitPool;
            // PERF-003b: bound and explain a move from the loaded model to a larger one. AUTO only; every explicit choice
            // (manual role, exact/scoped override, Quality/Performance/LowVram) skips this block.
            AutoEscalationPolicy.Outcome escalation = AutoEscalationPolicy.Outcome.Unchanged(pool);
            if (AutoEscalationPolicy.AppliesTo(mode) && pool.Any(candidate => candidate.IsCurrentlyLoaded))
            {
                bool constrained = CorporateMode.IsActive || !await _runtimeManager.IsHeavyGpuDetectedAsync(ct).ConfigureAwait(false);
                escalation = AutoEscalationPolicy.Apply(pool, autoProfile, constrained);
                pool = escalation.Pool;
            }
            ChatPhaseTrace.Current?.Mark("r.escalation");
            CandidateEvidenceDto? selected = CandidatePoolRanker.Rank(
                pool, mode, rankingRole, promptText, autoProfile, autoTuning);
            capture(selected);
            explainEscalation?.Invoke(escalation.Describe(selected));
            if (selected != null)
            {
                if (requireQualifiedCandidate && !HasObservedStageModelSize(selected.FilePath, minimumAutomaticCandidateBytes))
                {
                    capture(null);
                    noteMissingStageCandidate?.Invoke();
                    return Failure(normalizedTextRole!, "The selected model no longer meets the stage's size requirement; no model was started.");
                }
                ChatPhaseTrace.Current?.Mark("r.rank");
                RuntimeLoadResult loaded = await _runtimeManager.EnsureExactCandidateLoadedAsync(normalizedTextRole, selected.FilePath, ct);
                ChatPhaseTrace.Current?.Mark("r.ensure_loaded");
                if (corporateAllCandidates != null) RecordCorporateAutoMemoryFallback(corporateAllCandidates, selected, loaded);
                return loaded;
            }
        }

        capture(null);
        if (requireQualifiedCandidate || requiredCapabilityProfile is not null)
            return Failure(normalizedTextRole ?? roleToLoad, "No qualified candidate could be selected; the default model was not started.");
        return await _runtimeManager.EnsureRoleLoadedAsync(roleToLoad, ct);
    }

    internal static IReadOnlyList<CandidateEvidenceDto> FilterAutomaticStageCandidates(
        IReadOnlyList<CandidateEvidenceDto> candidates, long minimumBytes) =>
        minimumBytes == 0 ? candidates : candidates.Where(candidate => candidate.SizeBytes >= minimumBytes).ToArray();

    internal static IReadOnlyList<CandidateEvidenceDto> FilterObservedAutomaticStageCandidates(
        IReadOnlyList<CandidateEvidenceDto> candidates, long minimumBytes, CancellationToken ct)
    {
        if (minimumBytes == 0) return candidates;
        // Remove stale size evidence before ranking so a now-small favorite
        // cannot hide another candidate with a valid observation.
        var observed = new List<CandidateEvidenceDto>();
        foreach (CandidateEvidenceDto candidate in FilterAutomaticStageCandidates(candidates, minimumBytes))
        {
            ct.ThrowIfCancellationRequested();
            if (HasObservedStageModelSize(candidate.FilePath, minimumBytes)) observed.Add(candidate);
        }
        return observed;
    }

    /// <summary>
    /// Corporate AUTO already excludes a model the live memory plan refuses. When that excluded model is the package default and
    /// a smaller one answers instead, say so (Runtime Manager status, chat route event) without touching any saved setting.
    /// </summary>
    internal static void RecordCorporateAutoMemoryFallback(
        IReadOnlyList<CandidateEvidenceDto> allCandidates, CandidateEvidenceDto selected, RuntimeLoadResult loaded)
    {
        if (!loaded.Success) return;
        string? bundled = LocalAiPaths.FindBundledCorporateModel();
        CandidateEvidenceDto? packageDefault = bundled == null ? null : allCandidates.FirstOrDefault(c => PathsEqual(c.FilePath, bundled));
        if (bundled == null || packageDefault == null || PathsEqual(selected.FilePath, bundled)
            || packageDefault.HardwareCompatible != false)
        {
            CorporateSmallModelFallback.ClearPublished();
            return;
        }
        CorporateSmallModelFallback.Publish(CorporateSmallModelFallback.BuildNotice(
            bundled, selected.FilePath, packageDefault.EstimatedNeededMib ?? 0, packageDefault.AvailableMib ?? 0));
    }

    /// <summary>Pure AUTO-only gate: unknown fit is not a confirmed fit on constrained corporate CPU.</summary>
    internal static IReadOnlyList<CandidateEvidenceDto> EligibleCorporateAutoCandidates(
        IReadOnlyList<CandidateEvidenceDto> candidates) =>
        candidates.Where(candidate => candidate.HardwareCompatible == true).ToList();

    private static bool IsSafeManagedFileName(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal)
        && !value.Contains('/') && !value.Contains('\\')
        && value.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

    private static RuntimeLoadResult Failure(string role, string message) => new()
    {
        Success = false,
        Role = role,
        Message = message
    };

    internal static CandidateEvidenceDto? BindSmartRouteEvidence(RuntimeLoadResult result, CandidateEvidenceDto? proposed) =>
        BindRankedRouteEvidence(result, proposed);

    internal static CandidateEvidenceDto? BindRankedRouteEvidence(RuntimeLoadResult result, CandidateEvidenceDto? proposed) =>
        result.Success && !string.IsNullOrWhiteSpace(result.ModelPath) && proposed is not null
            && !string.IsNullOrWhiteSpace(proposed.FilePath) && PathsEqual(result.ModelPath, proposed.FilePath)
        ? proposed : null;

    internal static string? DescribeUnverifiedSmartEvidence(RuntimeLoadResult result, CandidateEvidenceDto? matched) =>
        !result.Success ? "SMART did not confirm a local model for this operation."
        : matched is null ? "The runtime reported success, but no ranked candidate evidence matched this operation."
        : null;

    internal static string? DescribeUnverifiedPerformanceEvidence(RuntimeLoadResult result, CandidateEvidenceDto? matched) =>
        !result.Success ? "PERFORMANCE did not confirm a local model for this operation."
        : matched is null ? "The runtime supplied a model without matching ranked evidence. PERFORMANCE cannot report a ranking winner for this operation."
        : null;

    internal static string? DescribeUnverifiedFitRankingEvidence(RuntimeLoadResult result,
        CandidateEvidenceDto? matched, string mode)
    {
        string label = mode == RouteMode.LowVram ? "LOW_VRAM" : "QUALITY";
        return !result.Success ? label + " did not confirm a local model for this operation."
            : matched is null ? "The runtime supplied a model without matching ranked evidence. "
                + label + " cannot report a ranking winner for this operation."
            : null;
    }

    internal static string DescribePerformanceFallback(CandidateEvidenceDto selected)
    {
        string speed = selected.BenchmarkIsHistorical && selected.BenchmarkTokensPerSecond is { } saved
            && double.IsFinite(saved) && saved > 0
            ? "PERFORMANCE did not use this model's saved historical benchmark as current speed evidence."
            : "PERFORMANCE has no verified current speed for this selection.";
        return speed + (selected.SizeBytes > 0
            ? " Its fallback favors smaller observed files among eligible candidates, with capability as a tie-break. File size is not a speed measurement."
            : " The selected file has no observed size. PERFORMANCE falls back to capability and file-name order within the eligible pool when size does not distinguish candidates.");
    }

    private static string ExplainSelection(
        string mode,
        string? role,
        bool exactRegisteredForced,
        bool exactManagedForced,
        int candidateCount,
        CandidateEvidenceDto? selected,
        string autoProfile,
        double? requiredIntelligence,
        bool managedLibraryExpanded,
        AutoRoutingTuningDto? autoTuning)
    {
        if (exactManagedForced)
            return selected == null
                ? "Persistent manual model lock requested; automatic substitution was disabled."
                : "Persistent manual model lock bypassed role ranking and automatic intelligence routing.";
        if (exactRegisteredForced)
            return selected == null
                ? "Exact user override requested; no substitution was allowed."
                : "Exact user override bypassed automatic model selection.";
        if (candidateCount <= 1)
            return candidateCount == 0
                ? "No candidate pool exists; using the configured role assignment."
                : "Only one candidate exists for this role; no ranking was necessary.";
        if (selected == null) return "No ranked candidate produced a loadable selection.";

        string quality = selected.IntelligenceScore.HasValue
            ? (string.Equals(selected.IntelligenceEvidence, "scale-prior-unmeasured", StringComparison.Ordinal)
                ? "unmeasured filename size heuristic "
                : mode == RouteMode.Smart ? "capability ranking score " : "measured capability score ")
                + selected.IntelligenceScore.Value.ToString("0.000")
                + " (" + selected.IntelligenceEvidence + ")"
            : "capability unmeasured";
        double? verifiedSpeed = CandidatePoolRanker.RoutingSpeed(selected);
        string speed = verifiedSpeed.HasValue
            ? verifiedSpeed.Value.ToString("0.0") + " tok/s"
            : "no verified speed";
        string scope = managedLibraryExpanded
            ? " across the registered role pool plus the Managed Model Library"
            : string.Empty;
        string custom = autoProfile == AutoIntelligenceProfile.Custom && autoTuning != null
            ? "; custom floor " + autoTuning.MinimumCapabilityRatio.ToString("0.00")
                + " + complexity×" + autoTuning.ComplexityFloorBoost.ToString("0.00")
                + ", base capability/performance " + autoTuning.BaseCapabilityWeight.ToString("0.00")
                + "/" + autoTuning.BasePerformanceWeight.ToString("0.00")
            : string.Empty;
        return mode switch
        {
            RouteMode.Auto => "AUTO/" + autoProfile + " estimated task intelligence demand "
                + (requiredIntelligence ?? 0).ToString("0.00") + " for " + (role ?? "standard")
                + scope + ", applied a capability floor first, then balanced " + quality + ", " + speed
                + ", hardware fit and swap cost" + custom + "."
                + (requiredIntelligence is <= AutoTrivialTurnPolicy.TrivialDemandCeiling && autoProfile is not (AutoIntelligenceProfile.MaxIntelligence or AutoIntelligenceProfile.Custom)
                    ? " Trivial turn: preferred the already-loaded or fast-loading adequate model over swapping to a larger one."
                    : string.Empty),
            RouteMode.Quality => "QUALITY selected by " + quality + "; speed is only a tie-break (" + speed + ").",
            RouteMode.Performance => verifiedSpeed.HasValue
                ? "PERFORMANCE selected by verified throughput (" + speed + "); capability remains separate (" + quality + ")."
                : DescribePerformanceFallback(selected),
            RouteMode.LowVram => "LOW_VRAM selected the smallest hardware-compatible candidate; " + quality + ".",
            RouteMode.Smart => "SMART used role-aware weights for " + (role ?? "standard") + ": " + quality + ", " + speed + ", hardware fit and swap cost.",
            _ => "Using the configured manual role assignment."
        };
    }

    public List<RouteDecisionDto> ListDecisions() => _decisions.Reverse().ToList();
}
