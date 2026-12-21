using PaRuX.Server.DesktopIntegration;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using PaRuX.Server.Orchestration;

namespace PaRuX.Server;

public sealed class ChatProxyService
{
    internal const int MaxMcpToolCallsPerRound = 4;
    internal const int MaxMcpToolCallsPerTurn = 8;
    internal const int MaxMcpToolResultCharactersPerTurn = 16_000;
    private static readonly HttpClient Http = new(ManagedRuntimePeers.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int ReplyReserveTokens = 1024;
    private const int MaxExactPromptReplans = 4;
    internal const int MaxPendingRefusalLines = 512;
    internal const int MaxPendingRefusalCharacters = 1024 * 1024;
    private const int MaxCompareResponseCharacters = 2 * 1024 * 1024;

    // Keep the refusal probe bounded without turning ordinary streaming replies into a blank
    // 600-ms prelude. Refusal markers appear in the first few dozen characters; 100 ms is enough
    // to observe them on a local provider while keeping the user-visible first frame inside the
    // transport overhead budget.
    internal static TimeSpan FallbackDecisionWindow { get; private set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Releases a reply early once it shows 32 cue-free characters (see <see cref="RefusalHold"/>). Off restores the fixed window.</summary>
    internal static bool AdaptiveFallbackHold { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("PARUX_ADAPTIVE_REFUSAL_HOLD"), "0", StringComparison.Ordinal);

    internal static IDisposable OverrideFallbackDecisionWindowForTests(TimeSpan window)
    {
        TimeSpan previous = FallbackDecisionWindow;
        FallbackDecisionWindow = window;
        return new WindowOverride(() => FallbackDecisionWindow = previous);
    }

    private sealed class WindowOverride : IDisposable
    {
        private readonly Action _restore;
        public WindowOverride(Action restore) => _restore = restore;
        public void Dispose() => _restore();
    }

    private static readonly string SwitchedEventLine =
        "data: " + JsonSerializer.Serialize(new { parux_event = "switched_uncensored" }) + "\n\n";

    private readonly LocalRuntimeService _runtime;
    private readonly IModalityChatBackend? _modality;
    private readonly IRoleRouter _router;
    private readonly AiProfileService _profiles;
    private readonly ContextEngineService _context;
    private readonly SkillRouter _skills;
    private readonly PersonaService _personas;
    private readonly McpClientRegistry _mcp;
    private readonly LocalInferenceChatBridge _engineBridge;
    private readonly CloudFallbackService _cloudFallback;
    private readonly OpenAiCompatibleProviderService? _openAiProvider;
    private readonly PromptCacheScopePolicy _promptCache = new();
    private readonly RuntimeTokenCounter _tokenCounter = new(Http);

    public ChatProxyService(
        LocalRuntimeService runtime, IRoleRouter router, AiProfileService profiles,
        ContextEngineService context, SkillRouter skills, PersonaService personas, McpClientRegistry mcp,
        ModelDownloadService models, LocalAiProcessManager process, CloudFallbackService cloudFallback,
        IModalityChatBackend? modality = null,
        OpenAiCompatibleProviderService? openAiProvider = null)
    {
        _modality = modality;
        _openAiProvider = openAiProvider;
        _runtime = runtime;
        _cloudFallback = cloudFallback;
        _router = router;
        _profiles = profiles;
        _context = context;
        _skills = skills;
        _personas = personas;
        _mcp = mcp;
        _engineBridge = new LocalInferenceChatBridge(
            LocalInferenceEngineSharedServices.GetOrCreateCoordinator(models, process),
            runtime);
    }

    public async Task ProxyAsync(ChatCompletionRequest request, HttpResponse downstream, CancellationToken cancellationToken)
    {
        ChatPhaseTrace? trace = ChatPhaseTrace.Start();
        if (trace != null) downstream.HttpContext.Items[nameof(ChatPhaseTrace)] = trace;
        try { await ProxyCoreAsync(request, downstream, trace, cancellationToken).ConfigureAwait(false); }
        catch (McpRouteChangedException changed)
        {
            if (!downstream.HasStarted)
            {
                downstream.StatusCode = StatusCodes.Status409Conflict;
                await downstream.WriteAsJsonAsync(new { error = new { message = changed.Message, code = McpRouteChangedException.ErrorCode } },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await WriteEventAsync(downstream, new
                {
                    error = new { message = changed.Message, type = "provider_error", code = McpRouteChangedException.ErrorCode }
                }, cancellationToken).ConfigureAwait(false);
                await downstream.WriteAsync("data: [DONE]\n\n", cancellationToken).ConfigureAwait(false);
                await downstream.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (SseLineTooLongException oversized)
        {
            if (!await TryReportStartedStreamFailureAsync(downstream, oversized, cancellationToken).ConfigureAwait(false)) throw;
        }
        finally { trace?.Flush(); }
    }

    private async Task ProxyCoreAsync(ChatCompletionRequest request, HttpResponse downstream, ChatPhaseTrace? trace, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.PresetId) && !SamplingPresetStore.Default.TryApply(request, request.PresetId))
        {
            downstream.StatusCode = StatusCodes.Status400BadRequest;
            await downstream.WriteAsJsonAsync(new
            {
                error = new { message = "Unknown sampling preset.", type = "invalid_request_error" }
            }, cancellationToken);
            return;
        }

        if (ChatSamplingOptions.Validate(request) is { } invalidSampling)
        {
            downstream.StatusCode = StatusCodes.Status400BadRequest;
            await downstream.WriteAsJsonAsync(new
            {
                error = new { message = invalidSampling, type = "invalid_request_error" }
            }, cancellationToken);
            return;
        }

        // Audio / tool-use / computer-use turns are routed before any text runtime is touched. A handled turn is already
        // answered (or refused with a typed error); tool use continues below pinned to a model with verified tool calling.
        trace?.Mark("validated");
        ModalityChatResult modality = await ModalityChatGate.TryHandleAsync(request, _modality, downstream, cancellationToken);
        if (modality.Handled) return;

        // Document chat: deterministic lookup / explicit "not enough information" are answered here without a model; otherwise
        // the normal pipeline runs with the passages and a grounding instruction.
        bool documentMode = IsDocumentChat(request);
        if (documentMode)
        {
            string documentQuestion = request.Messages.LastOrDefault(m => m.Role == "user")?.Content ?? string.Empty;
            // Slash commands (/diff, /contradictions) are document skills; they never reach the model unless --explain is given.
            PaRuX.Server.Knowledge.DocumentSkillInvocation? skill = PaRuX.Server.Knowledge.DocumentSkills.TryParse(documentQuestion);
            PaRuX.Server.Knowledge.DocumentChatPlan documentPlan = skill != null
                ? PaRuX.Server.Knowledge.DocumentSkills.Run(skill, request.Documents!.SourceIds)
                : PaRuX.Server.Knowledge.DocumentChatPlanner.Plan(documentQuestion, request.Documents!.SourceIds, ct: cancellationToken);
            if (documentPlan.Kind != PaRuX.Server.Knowledge.DocumentChatKind.NeedsModel)
            {
                await PaRuX.Server.Knowledge.DocumentChatResponder.WriteAsync(downstream, request.Stream, documentPlan, cancellationToken);
                return;
            }
            if (documentPlan.RewrittenQuestion != null)
            {
                ChatCompletionMessage? skillUser = request.Messages.LastOrDefault(m => m.Role == "user");
                if (skillUser != null) skillUser.Content = documentPlan.RewrittenQuestion;
            }
        }

        trace?.Mark("modality");
        bool hasVisualInput = ContainsVisualInput(request);
        string? forcedRouteIneligibility = GetForcedRouteIneligibility(
            request.ForcedModelRoute, _runtime.UsesExternalProvider, hasVisualInput);
        if (forcedRouteIneligibility != null)
        {
            downstream.StatusCode = StatusCodes.Status409Conflict;
            await downstream.WriteAsJsonAsync(new
            {
                error = new { message = forcedRouteIneligibility }
            }, cancellationToken);
            return;
        }

        // Explicit opt-in: the user pointed chat at a USER_MANAGED OpenAI-compatible server. Per-turn forced routes and
        // structured-output turns (internal features) keep using PaRuX's own runtime.
        // A verified tool-use turn arrives pinned to a local tool model (ForcedModelRoute set by the modality gate); with
        // the external server switched on it is refused instead of silently running somewhere else.
        bool toolUseTurn = modality.Route is { Capability: var capability }
            && string.Equals(capability, PaRuX.Server.ModalityRoles.CapabilityFor(PaRuX.Server.ModalityRoles.ToolUse), StringComparison.Ordinal);
        bool canSelectConfiguredChat = _openAiProvider != null && (request.ForcedModelRoute == null || toolUseTurn)
            && StructuredOutputRequestTransport.TryRead(request) == null;
        bool ConfiguredChatSelected() => canSelectConfiguredChat && _openAiProvider!.IsActiveForChat();
        if (ConfiguredChatSelected())
        {
            await ServeFromOpenAiCompatibleAsync(request, hasVisualInput, documentMode, toolUseTurn, downstream, cancellationToken);
            return;
        }

        if (!_runtime.ManagedRuntimeOwned && (_runtime.UsesExternalProvider || hasVisualInput))
        {
            if (!await EnsureManagedRuntimeReadyOrWrite503Async(downstream, cancellationToken).ConfigureAwait(false))
                return;
        }

        trace?.Mark("runtime_ready");
        if (request.ContinueFinalMessage)
            ApplyContinuation(new JsonObject(), request, _runtime.UsesExternalProvider);

        ChatCompletionMessage? lastUser = request.Messages.LastOrDefault(m => m.Role == "user");
        // A document question is grounded question answering, whatever words it contains. Skill
        // triggers are substring matches: "What is the access CODE for the RECORDS vault?" selected
        // a document-authoring skill and the model offered to "create a Word document" instead of
        // answering (measured on the Corporate package). An explicitly chosen skill is still honoured.
        string? skillForTurn = documentMode && string.IsNullOrWhiteSpace(request.SkillId) ? "general" : request.SkillId;
        SkillRouteResult routed = _skills.Route(lastUser?.Content ?? string.Empty, skillForTurn);
        if (routed.Skill != null) ApplySkillPromptShaping(request, routed.Skill, request.SkillParameters);

        LocalStructuredOutputRequest? structuredOutput = StructuredOutputRequestTransport.TryRead(request);
        bool structuredOutputRequested = structuredOutput != null;
        string? structuredOutputFallbackReason = null;

        if (structuredOutput != null && _runtime.UsesExternalProvider)
        {
            ExternalTextProviderService.StructuredOutputProbeEvidence evidence =
                await ExternalTextProviderService.ProbeStructuredOutputAsync(
                    _runtime.ProviderEndpoint, cancellationToken).ConfigureAwait(false);
            if (!evidence.Supported)
            {
                StructuredOutputRequestTransport.RemoveReserved(request.SkillParameters);
                structuredOutputFallbackReason = evidence.Detail;
                structuredOutput = null;
            }
        }

        if (request.ForcedModelRoute == null && !request.ContinueFinalMessage && structuredOutput == null
            && LocalClockAnswer.TryCreate(lastUser?.Content, DateTimeOffset.Now, TimeZoneInfo.Local, out string clockAnswer))
        {
            await WriteDirectAnswerAsync(clockAnswer, downstream, cancellationToken);
            return;
        }
        if (request.ForcedModelRoute == null && !request.ContinueFinalMessage
            && LocalArithmeticAnswer.TryCreate(lastUser?.Content, out string arithmeticAnswer))
        {
            await WriteDirectAnswerAsync(arithmeticAnswer, downstream, cancellationToken);
            return;
        }

        trace?.Mark("skills_shortcuts");
        // The status probe (health round trip) is independent of routing, which needs only the persisted text profile:
        // run them concurrently and join before anything reads the status.
        Task<AiProfileStatus> profileTask = Task.Run(() => _profiles.GetStatusAsync(cancellationToken), CancellationToken.None);
        string persistedTextProfile = _profiles.ReadTextProfile();
        ChatRoutingPreferenceStore.Preference routingPreference = ChatRoutingPreferenceStore.ResolveAndPersist(request.Model);
        trace?.Mark("pref_resolved");
        RouteDecisionDto? modelRoute = null;
        ComparisonLaunchSelection? comparisonLaunch = null;
        bool scopedForce = false;

        if (!_runtime.UsesExternalProvider && !hasVisualInput)
        {
            string? profileRole = string.Equals(persistedTextProfile, "UNCENSORED", StringComparison.OrdinalIgnoreCase)
                ? "uncensored" : null;
            ScopedRoutingOverrideDto? scoped = null;
            if (routingPreference.Mode != RouteMode.Manual && profileRole is null)
            {
                // The scope key is exactly the router's existing prompt mapping; unknown/future
                // scoped state fails closed to the original AUTO request.
                string mapped = SmartRouterService.MapTaskTypeToRole(lastUser?.Content);
                if (LocalAiPaths.NormalizeTextRole(mapped) is { } role)
                {
                    try { scoped = CapabilityRoutingPreferenceStore.Get(role, routingPreference.AutoProfile); }
                    catch (InvalidDataException) { }
                }
            }
            RouteRequest routeRequest = BuildRouteRequest(
                routingPreference, profileRole, lastUser?.Content, scoped, request);
            scopedForce = request.ForcedModelRoute != null || scoped?.Mode == ScopedRouteMode.Force;
            trace?.Mark("route_request");

            try { modelRoute = await _router.ResolveAsync(routeRequest, cancellationToken); }
            catch { _ = profileTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); throw; }
            if (!modelRoute.Success)
            {
                if (!_runtime.ManagedRuntimeOwned && modelRoute.EffectiveOverrideMode is not ("force" or "prefer"))
                {
                    if (!await EnsureManagedRuntimeReadyOrWrite503Async(downstream, cancellationToken).ConfigureAwait(false))
                    {
                        _ = profileTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        return;
                    }
                }
                _ = profileTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw new InvalidOperationException("PaRuX model routing failed"
                    + (modelRoute.EffectiveOverrideMode is "force" or "prefer" && modelRoute.FailureReasonCode is { } routeFailureCode
                        ? " [" + routeFailureCode + "]" : string.Empty) + ": " + modelRoute.Message);
            }
            if (modelRoute.SelectionBasis == ChatModelSelectionBasis.VerifiedLocalComparison
                && !_runtime.UsesExternalProvider && !HotModelPoolCatalog.IsActive
                && LocalAiProcessManager.GetVerifiedTextLaunchBinding() is { } launch)
                comparisonLaunch = ComparisonLaunchSelection.Capture(modelRoute.ModelPath, launch,
                    LocalAiProcessManager.VerifiedTextModelDigestForLaunch(launch),
                    SmartRouterService.VerifiedComparisonWinnerSha256(modelRoute), _runtime.ProviderEndpoint);
        }

        // When cold, SmartRouterService.ResolveAsync loads the resolved target model directly above
        // so PaRuX never cold-starts StandardModel only to kill it and cold-start a different candidate.
        // If no router-started runtime owns the port yet (e.g. a test router or external port conflict),
        // fall through to the managed readiness + ownership check now.
        if (!_runtime.ManagedRuntimeOwned
            && !await EnsureManagedRuntimeReadyOrWrite503Async(downstream, cancellationToken).ConfigureAwait(false))
        {
            _ = profileTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return;
        }

        AiProfileStatus profile = await profileTask;
        trace?.Mark("profile");
        trace?.Mark("route");
        request.Model = ResolveProviderModel(modelRoute);

        bool manualModelLock = routingPreference.Mode == RouteMode.Manual || scopedForce;
        bool considerFallback = CanConsiderUncensoredFallback(
            profile,
            manualModelLock,
            _runtime.UsesExternalProvider,
            modelRoute?.ModelPath,
            LocalAiPaths.UncensoredModel);

        bool useLowLatencyPath = ShouldUseLowLatencyPath(request, routed, hasVisualInput);
        int replyReserveTokens = ReplyReserve(ChatSamplingOptions.EffectiveMaxTokens(request));
        if (useLowLatencyPath) considerFallback = false;
        ApplyPersonaPrompt(request, _personas.GetActive());

        // Model routing itself may choose a new managed port. Pin it now, after
        // that decision but before retrieving/projecting an eventual MCP prompt.
        McpTurnRoute? mcpRoute = null;
        McpRouteSnapshot ReadMcpRoute(bool configuredChatSelected)
        {
            string endpoint = _runtime.ProviderEndpoint;
            bool external = _runtime.UsesExternalProvider;
            // Observe only the identity already published by Core at launch, without a process or
            // listener probe. A route that started without this evidence keeps endpoint-only fencing.
            ExpectedPeerIdentity? launch = !external && LocalAiProcessManager.TryGetTextLaunchIdentity(out var recorded)
                ? recorded : null;
            return new(endpoint, external, configuredChatSelected, launch);
        }
        McpTurnRoute RouteCandidate() => new(ReadMcpRoute(configuredChatSelected: false),
            () => ReadMcpRoute(ConfiguredChatSelected()));
        List<string> sources;
        JsonArray mcpTools;
        int? capturedWindow = null;
        if (useLowLatencyPath)
        {
            sources = new List<string>();
            mcpTools = new JsonArray();
        }
        else
        {
            // Size the retrieved context to the window of the model that will answer: a fixed
            // 12,000-character pack overflowed the 4,096-token CPU profile on one document question.
            McpTurnRoute? candidate = documentMode || request.ContinueFinalMessage ? null : RouteCandidate();
            int windowForContext = await ChatContextWindowSnapshot.CaptureAsync(
                Http, candidate?.Endpoint ?? _runtime.ProviderEndpoint, modelRoute, cancellationToken).ConfigureAwait(false);
            capturedWindow = windowForContext;
            if (windowForContext > 0) PromptLimitOrThrow(windowForContext, replyReserveTokens);
            trace?.Mark("ctx_window");
            ChatContextResult context = await _context.BuildForChatAsync(
                lastUser?.Content ?? string.Empty, routed.Skill, request.ConversationId,
                request.IncludeConversationHistory, cancellationToken, request.Documents,
                ContextEngineService.CharactersForContextWindow(windowForContext, replyReserveTokens));
            trace?.Mark("retrieval");
            if (documentMode)
            {
                if (!await TryApplyDocumentContextAsync(request, context.Pack, downstream, cancellationToken))
                    return;
            }
            else ApplyContextPack(request, context.Pack);
            sources = DisplaySources(context.Pack);
            // Document questions are answered from the cited passages only. Tool definitions (about 1,200 tokens) add nothing there and, on a
            // 2,048-token window chosen under memory pressure, left no room for the passages and the reply.
            mcpTools = documentMode || request.ContinueFinalMessage ? new JsonArray() : context.ToolSchemas;
            if (mcpTools.Count > 0)
            {
                mcpRoute = candidate!;
                mcpRoute.RequireCurrent(cancellationToken);
            }
        }

        // Workbook review is available only to the local desktop owner and a scoped conversation.
        bool workbookReviewAvailable = DesktopOwnerRouteExtensions.IsDesktopOwner(downstream.HttpContext)
            && WorkbookEditProposalService.ValidConversation(request.ConversationId)
            && !(mcpRoute?.UsesExternalProvider ?? _runtime.UsesExternalProvider);
        if (!workbookReviewAvailable)
        {
            for (int i = mcpTools.Count - 1; i >= 0; i--)
                if (string.Equals(mcpTools[i]?["function"]?["name"]?.GetValue<string>(), DocumentWriteTools.EditWorkbookToolName, StringComparison.Ordinal))
                    mcpTools.RemoveAt(i);
        }

        if (mcpTools.Count == 0) mcpRoute = null;

        // Snapshot the physical context while the baseline resident is still available. A direct
        // engine transition may legitimately stop llama.cpp before prompt fitting; querying /props
        // afterwards would turn a known context into zero and silently skip the safety gate.
        int contextWindowSnapshot = capturedWindow
            ?? await ChatContextWindowSnapshot.CaptureAsync(
                Http, _runtime.ProviderEndpoint, modelRoute, cancellationToken).ConfigureAwait(false);
        if (contextWindowSnapshot > 0) PromptLimitOrThrow(contextWindowSnapshot, replyReserveTokens);

        trace?.Mark("context_applied");
        LocalInferenceChatPreparation enginePreparation;
        try
        {
            enginePreparation = await _engineBridge.PrepareAsync(
                request,
                modelRoute?.ModelPath,
                manualModelLock,
                hasVisualInput,
                requiresToolCalling: mcpTools.Count > 0,
                requiresProviderFallback: considerFallback,
                hasRetrievalContext: sources.Count > 0,
                requiresStructuredOutput: structuredOutput != null,
                cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception localFailure)
        {
            mcpRoute?.RequireCurrent(cancellationToken);
            if (mcpRoute == null && !manualModelLock && await TryServeFromCloudFallbackAsync(request, downstream, localFailure, cancellationToken))
                return;
            throw;
        }

        trace?.Mark("engine_prepare");
        var renderedToolPrompt = mcpTools.Count > 0 ? new RenderedToolPromptReuse() : null;
        TextLaunchBinding? promptCountLaunch = ManagedPromptCountAvailable()
            ? LocalAiProcessManager.ReadTextLaunchBinding() : null;
        if (modelRoute?.ModelPath is { Length: > 0 } selectedPath
            && !ExactTextModelProof.SameAbsolutePath(promptCountLaunch?.Descriptor?.ModelPath, selectedPath))
            promptCountLaunch = null;
        ConversationWindowPlanner.WindowPlan? window = await FitConversationWindowAsync(
            request, mcpTools, structuredOutput, contextWindowSnapshot, enginePreparation, renderedToolPrompt,
            promptCountLaunch, cancellationToken, modelRoute?.ModelPath, mcpRoute)
            .ConfigureAwait(false);

        trace?.Mark("window_fit");
        HashSet<string> advertisedToolNames = mcpTools
            .Select(tool => tool?["function"]?["name"]?.GetValue<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        StreamingMcpToolLoop? toolLoop = null;
        HttpResponseMessage? toolLoopFirstTurn = null;
        if (mcpTools.Count > 0)
        {
            toolLoop = await CreateMcpToolLoopAsync(
                request, mcpTools, advertisedToolNames, contextWindowSnapshot, downstream, renderedToolPrompt, promptCountLaunch, mcpRoute!, cancellationToken)
                .ConfigureAwait(false);
            // Opened before the response starts so growth / transport failures keep their real status code.
            trace?.Mark("toolloop_created");
            toolLoopFirstTurn = await toolLoop.OpenFirstAsync(cancellationToken).ConfigureAwait(false);
            trace?.Mark("upstream_headers");
        }

        downstream.StatusCode = StatusCodes.Status200OK;
        downstream.ContentType = "text/event-stream";
        downstream.Headers.CacheControl = "no-cache";
        downstream.Headers.Append("X-Accel-Buffering", "no");

        JsonObject? pendingVerifiedRoute = null;
        JsonObject? routeEvent = null;
        string? routeProof = null;
        if (modelRoute != null)
        {
            string routedEndpoint = mcpRoute?.Endpoint ?? _runtime.ProviderEndpoint;
            JsonObject routedEvent = BuildModelRoutedEvent(
                modelRoute, enginePreparation, manualModelLock, structuredOutput != null,
                request.Model, mcpRoute?.UsesExternalProvider ?? _runtime.UsesExternalProvider,
                routedEndpoint, modality.Route,
                allowComparisonBasis: toolLoop == null && !considerFallback && mcpRoute == null
                    && comparisonLaunch is { } admission && admission.MatchesRequestModel(request.Model)
                    && string.Equals(routedEndpoint, admission.Endpoint, StringComparison.Ordinal));
            // The comparison remains private until the same local dispatch
            // produces visible assistant output, never for a possible fallback.
            routeEvent = routedEvent;
            if (routedEvent.ContainsKey("selectionBasis"))
            {
                pendingVerifiedRoute = routedEvent.DeepClone().AsObject();
                routedEvent.Remove("selectionBasis");
                routeProof = System.Security.Cryptography.RandomNumberGenerator.GetHexString(32);
                downstream.Headers.CacheControl = "no-cache, no-store";
                downstream.Headers[ChatModelSelectionBasisWire.VerifiedReplyHeader] = routeProof;
            }
        }

        if (structuredOutputRequested)
        {
            string structuredLine = "data: " + JsonSerializer.Serialize(new
            {
                parux_event = "structured_output",
                applied = structuredOutput != null,
                name = structuredOutput?.Name,
                provider = (mcpRoute?.UsesExternalProvider ?? _runtime.UsesExternalProvider) ? "user-managed" : "parux-managed-llama",
                fallbackReason = structuredOutputFallbackReason
            }) + "\n\n";
            await downstream.WriteAsync(structuredLine, cancellationToken);
            await downstream.Body.FlushAsync(cancellationToken);
        }

        if (routeEvent is not null)
            await WriteEventAsync(downstream, routeEvent, cancellationToken);

        if (routed.Skill != null)
        {
            string skillLine = "data: " + JsonSerializer.Serialize(new
            {
                parux_event = "skill_selected",
                skillId = routed.Skill.Id,
                displayName = routed.Skill.DisplayName,
                mode = routed.Mode,
                reason = routed.Reason
            }) + "\n\n";
            await downstream.WriteAsync(skillLine, cancellationToken);
            await downstream.Body.FlushAsync(cancellationToken);
        }

        if (sources.Count > 0)
        {
            string sourcesLine = "data: " + JsonSerializer.Serialize(new { parux_event = "rag_sources", files = sources }) + "\n\n";
            await downstream.WriteAsync(sourcesLine, cancellationToken);
            await downstream.Body.FlushAsync(cancellationToken);
        }

        if (window is { Compacted: true })
        {
            string compactedLine = "data: " + JsonSerializer.Serialize(new
            {
                parux_event = "context_compacted",
                keptMessages = window.KeptTurns,
                summarisedMessages = window.CompactedTurns,
                usedTokens = window.EstimatedTokens,
                availableTokens = window.AvailableTokens,
                detail = window.Explanation
            }) + "\n\n";
            await downstream.WriteAsync(compactedLine, cancellationToken);
            await downstream.Body.FlushAsync(cancellationToken);
        }

        trace?.Mark("events_sent");
        if (toolLoop != null && toolLoopFirstTurn != null)
        {
            bool succeeded = await toolLoop.RunAsync(toolLoopFirstTurn, cancellationToken).ConfigureAwait(false);
            downstream.HttpContext.Items["WorkbookTurnSucceeded"] = succeeded;
            return;
        }

        if (enginePreparation.Selection != null)
        {
            mcpRoute?.RequireCurrent(cancellationToken);
            LocalInferenceChatStreamResult engineResult = await _engineBridge.StreamAsync(
                enginePreparation, request, downstream, cancellationToken);
            if (engineResult.Completed || !engineResult.CanFallbackToBaseline) return;

            mcpRoute?.RequireCurrent(cancellationToken);
            await _runtime.EnsureReadyAsync(cancellationToken);
            mcpRoute?.RequireCurrent(cancellationToken);
            string fallbackLine = "data: " + JsonSerializer.Serialize(new
            {
                parux_event = "engine_fallback",
                from = enginePreparation.Selection.Engine.Descriptor.Id,
                to = "llama.cpp",
                reason = Trim(engineResult.Error ?? "Direct engine failed before first output.")
            }) + "\n\n";
            await downstream.WriteAsync(fallbackLine, cancellationToken);
            await downstream.Body.FlushAsync(cancellationToken);

            HttpResponseMessage baseline;
            try { baseline = await OpenUpstreamAsync(request, cancellationToken, mcpRoute); }
            catch (OperationCanceledException) { throw; }
            catch (McpRouteChangedException) { throw; }
            catch (Exception localFailure)
            {
                mcpRoute?.RequireCurrent(cancellationToken);
                if (mcpRoute == null && await TryServeFromCloudFallbackAsync(request, downstream, localFailure, cancellationToken))
                    return;
                if (await TryReportStartedStreamFailureAsync(downstream, localFailure, cancellationToken)) return;
                throw;
            }
            using (baseline)
            {
                await using Stream baselineStream = await baseline.Content.ReadAsStreamAsync(cancellationToken);
                using var baselineReader = new StreamReader(baselineStream, Encoding.UTF8);
                await PumpRawAsync(baselineReader, downstream, cancellationToken);
            }
            return;
        }

        HttpResponseMessage upstream;
        string? dispatchedComparisonModel = null;
        Action<string?>? observeWireModel = pendingVerifiedRoute is null ? null : model => dispatchedComparisonModel = model;
        try
        {
            upstream = await OpenUpstreamAsync(request, cancellationToken, mcpRoute, observeWireModel);
            trace?.Mark("upstream_headers");
        }
        catch (OperationCanceledException) { throw; }
        catch (McpRouteChangedException) { throw; }
        catch (Exception localFailure)
        {
            mcpRoute?.RequireCurrent(cancellationToken);
            if (mcpRoute == null && await TryServeFromCloudFallbackAsync(request, downstream, localFailure, cancellationToken))
                return;
            if (await TryReportStartedStreamFailureAsync(downstream, localFailure, cancellationToken)) return;
            throw;
        }

        using (upstream)
        {
            bool SameComparisonDispatch()
            {
                TextLaunchBinding? current = LocalAiProcessManager.GetVerifiedTextLaunchBinding();
                return comparisonLaunch?.MatchesDispatch(current,
                    current is null ? null : LocalAiProcessManager.VerifiedTextModelDigestForLaunch(current),
                    dispatchedComparisonModel, _runtime.ProviderEndpoint, upstream.RequestMessage?.RequestUri,
                    _runtime.UsesExternalProvider, HotModelPoolCatalog.IsActive) == true;
            }

            bool observeAnswer = pendingVerifiedRoute is not null && SameComparisonDispatch();
            await using Stream stream = await upstream.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            if (considerFallback && mcpRoute == null)
                await StreamWithFallbackAsync(reader, downstream,
                    ct => TryEscalateAndRestartAsync(request, downstream, ct), cancellationToken);
            else if (observeAnswer && pendingVerifiedRoute is not null && routeProof is not null)
                await PumpComparisonAnswerAsync(reader, downstream, pendingVerifiedRoute,
                    routeProof, SameComparisonDispatch, cancellationToken);
            else await PumpRawAsync(reader, downstream, cancellationToken);
        }
    }

    private Task<ConversationWindowPlanner.WindowPlan?> FitConversationWindowAsync(
        ChatCompletionRequest request,
        JsonArray toolSchemas,
        LocalStructuredOutputRequest? structuredOutput,
        int contextTokens,
        LocalInferenceChatPreparation enginePreparation,
        RenderedToolPromptReuse? renderedToolPrompt,
        TextLaunchBinding? promptCountLaunch,
        CancellationToken cancellationToken,
        string? modelPath = null,
        McpTurnRoute? mcpRoute = null) =>
        FitConversationWindowCoreAsync(
            request, toolSchemas, structuredOutput, contextTokens,
            directEngine: enginePreparation.Selection != null,
            (texts, token) =>
            {
                mcpRoute?.RequireCurrent(token);
                return _tokenCounter.PrepareWithBasisAsync(
                    mcpRoute?.Endpoint ?? _runtime.ProviderEndpoint, request.Model ?? string.Empty, texts, token, modelPath);
            },
            token => TryCountFinalRenderedPromptAsync(request, toolSchemas, enginePreparation, renderedToolPrompt, promptCountLaunch, mcpRoute, token),
            cancellationToken,
            directOutputCap: enginePreparation.Selection is not null
                ? LocalInferenceChatBridge.EffectiveDirectOutputCap(enginePreparation, request) : null);

    /// <summary>
    /// Plans the conversation window and, near the window, re-plans against the runtime's exact
    /// rendered-prompt count (tokenizer, tools, template) until it fits or provably cannot, in which
    /// case the typed 413 is thrown. Dependencies are injected so the budget logic is testable with
    /// fake tokenizers.
    /// </summary>
    internal static async Task<ConversationWindowPlanner.WindowPlan?> FitConversationWindowCoreAsync(
        ChatCompletionRequest request,
        JsonArray toolSchemas,
        LocalStructuredOutputRequest? structuredOutput,
        int contextTokens,
        bool directEngine,
        Func<IEnumerable<string>, CancellationToken, Task<RuntimeTokenCounter.PreparedCounter>> prepareCounter,
        Func<CancellationToken, Task<int?>> countFinalRendered,
        CancellationToken cancellationToken,
        int? directOutputCap = null)
    {
        if (request.Messages == null || request.Messages.Count == 0 || contextTokens <= 0) return null;

        // The baseline request keeps its original cap, including on an eligible
        // direct-engine fallback. Also reserve the exact cap in the selected
        // direct request; its workload default can exceed the baseline reserve.
        int replyReserveTokens = ReplyReserve(ChatSamplingOptions.EffectiveMaxTokens(request));
        if (directEngine && directOutputCap is { } directCap)
            replyReserveTokens = Math.Max(replyReserveTokens, directCap);
        int maximumRenderedPromptTokens = PromptLimitOrThrow(contextTokens, replyReserveTokens);

        List<ChatCompletionMessage> originalMessages = request.Messages.ToList();
        var turns = originalMessages
            .Select(message => new ConversationWindowPlanner.Turn(message.Role, message.Content))
            .ToList();
        IReadOnlyList<string> fixedPromptFragments = ChatPromptBudget.BuildFixedFragments(toolSchemas, structuredOutput);
        string[] pricingCorpus = turns.Select(turn => turn.Content)
            .Concat(fixedPromptFragments)
            .Where(text => !string.IsNullOrEmpty(text))
            .ToArray();

        // Use UTF-8 byte proximity so multibyte input can trigger exact verification.
        // This is a heuristic, not a token limit or a guarantee about any template.
        long byteProximity = turns.Sum(turn => (long)Encoding.UTF8.GetByteCount(turn.Content ?? string.Empty))
            + ((long)turns.Count * RuntimeTokenCounter.PerMessageTemplateOverheadTokens)
            + fixedPromptFragments.Sum(fragment => (long)Encoding.UTF8.GetByteCount(fragment));

        Func<string, int>? count = null;
        RuntimeTokenCounter.CountBasis countBasis = RuntimeTokenCounter.CountBasis.Estimated;
        if (!directEngine
            && (fixedPromptFragments.Count > 0 || byteProximity > maximumRenderedPromptTokens))
        {
            RuntimeTokenCounter.PreparedCounter prepared = await prepareCounter(pricingCorpus, cancellationToken)
                .ConfigureAwait(false);
            count = prepared.Count;
            countBasis = prepared.Basis;
        }

        int fixedPromptTokens = fixedPromptFragments.Count == 0
            ? 0
            : ChatPromptBudget.CountFixedTokens(
                fixedPromptFragments,
                count ?? ConversationWindowPlanner.EstimateTokens);
        int effectiveContextTokens = ChatProxyFailureResponse.GetEffectiveMessageContextTokensOrThrowTypedFailure(
            contextTokens, fixedPromptTokens, replyReserveTokens);

        ConversationWindowPlanner.WindowPlan plan = ConversationWindowPlanner.Fit(
            turns, effectiveContextTokens, replyReserveTokens, count);
        ApplyWindowPlan(request, originalMessages, plan);

        // The digest/virtual-memory text was synthesized after the corpus above was tokenized, so
        // the planner priced it with an observed characters-per-token ratio. Tokenize the plan's
        // actual messages (cached afterwards) so the budget uses real counts for what is sent.
        bool pricedOverBudget = false;
        if (count != null && plan.Compacted)
        {
            for (int pricing = 0; pricing <= 2; pricing++)
            {
                RuntimeTokenCounter.PreparedCounter repriced = await prepareCounter(
                        plan.Messages.Select(message => message.Content), cancellationToken)
                    .ConfigureAwait(false);
                count = repriced.Count;
                countBasis = repriced.Basis;
                int priced = plan.Messages.Sum(message => count(message.Content)) + fixedPromptTokens;
                pricedOverBudget = priced > maximumRenderedPromptTokens;
                // The pass after the last refit only measures; it never refits.
                if (!pricedOverBudget || pricing == 2) break;
                try
                {
                    effectiveContextTokens = ChatPromptBudget.TightenMessageContextTokens(
                        effectiveContextTokens, priced, maximumRenderedPromptTokens, replyReserveTokens);
                }
                catch (InvalidDataException) { break; } // pricedOverBudget stays true
                plan = ConversationWindowPlanner.Fit(
                    turns, effectiveContextTokens, replyReserveTokens, count);
                ApplyWindowPlan(request, originalMessages, plan);
            }
        }

        bool verifyExact = pricedOverBudget
            || fixedPromptFragments.Count > 0
            || plan.Compacted
            || byteProximity >= Math.Max(1, maximumRenderedPromptTokens - 512);
        if (!verifyExact) return plan;

        bool estimatorPriced = count == null;
        for (int attempt = 0; attempt < MaxExactPromptReplans; attempt++)
        {
            int? exactRendered = await countFinalRendered(cancellationToken).ConfigureAwait(false);
            if (!exactRendered.HasValue)
            {
                return LabelUnverifiedPlan(request, originalMessages, turns, plan, effectiveContextTokens,
                    fixedPromptTokens, maximumRenderedPromptTokens, replyReserveTokens, count, countBasis, pricedOverBudget);
            }
            if (exactRendered.Value <= maximumRenderedPromptTokens) return plan;

            effectiveContextTokens = ChatProxyFailureResponse.TightenExactContextOrThrowTypedFailure(
                effectiveContextTokens,
                exactRendered.Value,
                maximumRenderedPromptTokens,
                replyReserveTokens,
                plan,
                fixedPromptTokens,
                pricedOverBudget);
            // An estimator-priced plan (no per-message tokenizer count) can under-price
            // the runtime's rendering by a large factor, in which case
            // shaving a few tokens off the budget never changes the plan. Calibrate the estimator
            // to the runtime's exact count so each re-plan actually converges.
            if (estimatorPriced)
            {
                int planned = Math.Max(1, plan.EstimatedTokens + fixedPromptTokens);
                double scale = (double)exactRendered.Value / planned;
                if (scale > 1.0)
                {
                    Func<string, int> baseCount = count ?? ConversationWindowPlanner.EstimateTokens;
                    count = text => (int)Math.Ceiling(baseCount(text) * scale);
                }
            }
            plan = ConversationWindowPlanner.Fit(
                turns, effectiveContextTokens, replyReserveTokens, count);
            ApplyWindowPlan(request, originalMessages, plan);
        }

        int? finalCount = await countFinalRendered(cancellationToken).ConfigureAwait(false);
        if (!finalCount.HasValue)
        {
            return LabelUnverifiedPlan(request, originalMessages, turns, plan, effectiveContextTokens,
                fixedPromptTokens, maximumRenderedPromptTokens, replyReserveTokens, count, countBasis, pricedOverBudget);
        }
        PromptExceedsContextException? failure = ChatProxyFailureResponse.CreatePromptExceedsContextFailure(
            plan,
            fixedPromptTokens,
            maximumRenderedPromptTokens,
            exactRenderedPromptTokens: finalCount.Value,
            pricedOverBudget,
            tightened: false);
        if (failure is not null) throw failure;
        return plan;
    }

    /// <summary>
    /// No exact rendered-prompt count was available for a near-window prompt. Reserve a window-scaled
    /// margin against the estimate and say plainly that the size is not exact.
    /// </summary>
    private static ConversationWindowPlanner.WindowPlan LabelUnverifiedPlan(
        ChatCompletionRequest request,
        List<ChatCompletionMessage> originalMessages,
        List<ConversationWindowPlanner.Turn> turns,
        ConversationWindowPlanner.WindowPlan plan,
        int effectiveContextTokens,
        int fixedPromptTokens,
        int maximumRenderedPromptTokens,
        int replyReserveTokens,
        Func<string, int>? count,
        RuntimeTokenCounter.CountBasis basis,
        bool pricedOverBudget)
    {
        bool tightened = ChatPromptBudget.TryTightenForUnverifiedCount(
            effectiveContextTokens, plan.EstimatedTokens + fixedPromptTokens,
            maximumRenderedPromptTokens, replyReserveTokens, out int tighterContext);
        if (tightened)
        {
            plan = ConversationWindowPlanner.Fit(turns, tighterContext, replyReserveTokens, count);
            ApplyWindowPlan(request, originalMessages, plan);
        }

        // A label is not a licence to ship an over-budget prompt: without an exact count to
        // overrule it, tokenizer/estimate pricing that still exceeds the window is an error.
        PromptExceedsContextException? failure = ChatProxyFailureResponse.CreatePromptExceedsContextFailure(
            plan,
            fixedPromptTokens,
            maximumRenderedPromptTokens,
            exactRenderedPromptTokens: null,
            pricedOverBudget,
            tightened);
        if (failure is not null) throw failure;
        return plan with
        {
            Explanation = plan.Explanation + " " + ChatPromptBudget.DescribeUnverifiedCount(
                basis, ChatPromptBudget.UnverifiedSafetyMarginTokens(maximumRenderedPromptTokens), tightened)
        };
    }

    private async Task<int?> TryCountFinalRenderedPromptAsync(
        ChatCompletionRequest request,
        JsonArray toolSchemas,
        LocalInferenceChatPreparation preparation,
        RenderedToolPromptReuse? renderedToolPrompt,
        TextLaunchBinding? promptCountLaunch,
        McpTurnRoute? mcpRoute,
        CancellationToken cancellationToken)
    {
        mcpRoute?.RequireCurrent(cancellationToken);
        if (preparation.Selection != null)
        {
            return await CountDirectRenderedPromptAsync(
                request, toolSchemas, preparation, cancellationToken).ConfigureAwait(false);
        }

        string endpoint = mcpRoute?.Endpoint ?? _runtime.ProviderEndpoint;
        ExpectedPeerIdentity? before = renderedToolPrompt is not null ? ReadPromptCountLaunch(promptCountLaunch) : null;
        JsonObject payload;
        if (toolSchemas.Count > 0)
        {
            payload = await PrepareMcpProviderPayloadAsync(request, mcpRoute!, cancellationToken).ConfigureAwait(false);
            payload["tools"] = toolSchemas.DeepClone();
        }
        else payload = await PrepareProviderPayloadAsync(request, stream: false, cancellationToken).ConfigureAwait(false);
        mcpRoute?.RequireCurrent(cancellationToken);
        int? count = await _tokenCounter.TryCountRenderedChatPromptAsync(endpoint, payload, cancellationToken,
            promptCountLaunch, () => ManagedPromptCountAvailable() && mcpRoute?.IsCurrent() != false).ConfigureAwait(false);
        mcpRoute?.RequireCurrent(cancellationToken);
        renderedToolPrompt?.Observe(endpoint, before, ReadPromptCountLaunch(promptCountLaunch), payload, count);
        return count;
    }

    private bool ManagedPromptCountAvailable() =>
        !_runtime.UsesExternalProvider && !_runtime.GamingMode && !_runtime.IsGamingEpochClosed;

    private ExpectedPeerIdentity? ReadPromptCountLaunch(TextLaunchBinding? expectedLaunch) =>
        expectedLaunch is not null && ManagedPromptCountAvailable()
            && ReferenceEquals(expectedLaunch, LocalAiProcessManager.ReadTextLaunchBinding()) ? expectedLaunch.Identity : null;

    private ExpectedPeerIdentity? VerifyPromptCountLaunch(TextLaunchBinding? expectedLaunch) =>
        ReadPromptCountLaunch(expectedLaunch) is { } recorded && !GamingHardOffWatch.MarkerActive()
            && !HotModelPoolCatalog.IsActive && expectedLaunch!.OwnsContextProbeCredential(LocalAiPaths.TextPort)
            && expectedLaunch.VerifyStillCurrent(LocalAiProcessManager.ReadTextLaunchBinding) ? recorded : null;

    internal static async Task<int?> CountDirectRenderedPromptAsync(
        ChatCompletionRequest request,
        JsonArray availableToolSchemas,
        LocalInferenceChatPreparation preparation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(availableToolSchemas);
        ArgumentNullException.ThrowIfNull(preparation);
        if (preparation.Selection is not { } selection
            || selection.Engine is not ILocalInferencePromptTokenCounter counter)
            return null;

        // Direct-engine generation receives LocalInferenceRequest, not MCP schemas. The MCP
        // provider loop separately counts its own provider payload including tools; still count
        // this exact final request when tools were available but unused or the tool loop failed.
        LocalInferenceRequest localRequest = LocalInferenceChatBridge.BuildEngineRequest(
            preparation, request, stream: false);
        try
        {
            int count = await counter.CountPromptTokensAsync(localRequest, cancellationToken).ConfigureAwait(false);
            return count > 0 ? count : null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static void ApplyWindowPlan(
        ChatCompletionRequest request,
        IReadOnlyList<ChatCompletionMessage> originalMessages,
        ConversationWindowPlanner.WindowPlan plan)
    {
        var rebuilt = new List<ChatCompletionMessage>(plan.Messages.Count);
        var used = new bool[originalMessages.Count];
        foreach (ConversationWindowPlanner.Turn turn in plan.Messages)
        {
            int match = -1;
            for (int i = 0; i < originalMessages.Count; i++)
            {
                if (used[i]) continue;
                ChatCompletionMessage candidate = originalMessages[i];
                if (string.Equals(candidate.Role, turn.Role, StringComparison.Ordinal)
                    && string.Equals(candidate.Content, turn.Content, StringComparison.Ordinal))
                {
                    match = i;
                    break;
                }
            }

            if (match >= 0)
            {
                used[match] = true;
                rebuilt.Add(originalMessages[match]);
            }
            else
            {
                rebuilt.Add(new ChatCompletionMessage { Role = turn.Role, Content = turn.Content });
            }
        }
        request.Messages = rebuilt;
    }

    internal static RouteRequest BuildRouteRequest(ChatRoutingPreferenceStore.Preference preference,
        string? profileRole, string? lastUserPrompt, ScopedRoutingOverrideDto? scoped,
        ChatCompletionRequest? chatRequest = null)
    {
        RouteRequest? forcedNextChatRoute = chatRequest?.ForcedModelRoute;
        if (forcedNextChatRoute != null)
        {
            // An exact registered candidate and an exact managed-library model are distinct contracts.
            // Synthesizing both from one field routes a managed-only GGUF through the registered-candidate
            // gate and falsely rejects a perfectly valid local model on a clean install.
            return ToolModelRouteObservation.CopyTo(forcedNextChatRoute, new RouteRequest
            {
                Role = forcedNextChatRoute.Role,
                Mode = RouteMode.Manual,
                ExactCandidateFileName = forcedNextChatRoute.ExactCandidateFileName,
                ExactManagedModelFileName = forcedNextChatRoute.ExactManagedModelFileName,
                ScopedCandidateKey = forcedNextChatRoute.ScopedCandidateKey,
                ScopedCandidateRevision = forcedNextChatRoute.ScopedCandidateRevision
            });
        }

        if (preference.Mode == RouteMode.Manual)
            return new RouteRequest
            {
                Role = profileRole ?? "standard", Mode = RouteMode.Manual,
                ExactManagedModelFileName = preference.ManualModelFileName
            };
        if (profileRole is null && scoped?.Mode == ScopedRouteMode.Force)
            return new RouteRequest
            {
                Role = scoped.RouteRole, Mode = RouteMode.Manual,
                ExactManagedModelFileName = scoped.ManagedFileName,
                ScopedCandidateKey = scoped.CandidateKey,
                ScopedCandidateRevision = scoped.Revision,
                ScopedInstalledFilePin = scoped.InstalledFilePin
            };
        if (profileRole is null && scoped?.Mode == ScopedRouteMode.Prefer)
            return new RouteRequest
            {
                Mode = RouteMode.Auto, AutoProfile = preference.AutoProfile, PromptText = lastUserPrompt,
                PreferredCandidateKey = scoped.CandidateKey,
                PreferredCandidateRevision = scoped.Revision,
                PreferredManagedFileName = scoped.ManagedFileName,
                ScopedInstalledFilePin = scoped.InstalledFilePin
            };
        // An absent or Automatic row retains the original Role=null AUTO pool behavior.
        return new RouteRequest
        {
            Role = profileRole, Mode = RouteMode.Auto,
            AutoProfile = preference.AutoProfile, PromptText = lastUserPrompt
        };
    }

    internal static string? GetForcedRouteIneligibility(
        RouteRequest? forcedModelRoute, bool usesExternalProvider, bool hasVisualInput)
    {
        if (forcedModelRoute == null) return null;
        if (usesExternalProvider)
            return "The forced model is a local model and cannot be used with the configured external provider.";
        if (hasVisualInput)
            return "The forced text model cannot be used for a visual chat turn.";
        return null;
    }

    internal static bool ContainsVisualInput(ChatCompletionRequest request) =>
        request.Messages.Any(message => message.Images?.Count > 0);

    internal static string ResolveProviderModel(RouteDecisionDto? route)
    {
        if (route?.Success == true && !string.IsNullOrWhiteSpace(route.ModelPath)
            && HotModelPoolCatalog.TryGetActiveAlias(route.ModelPath, out string alias))
            return alias;

        // A resident pool exposes only its hashed aliases, so "local-default" is not a model the
        // provider knows and the request comes back as HTTP 400 "model 'local-default' not found".
        // Any caller that did not resolve to a specific pool entry - the coding agent among them -
        // still has to address something that exists, so fall back to the pool's own default
        // rather than a logical id that is only valid for a single-model launch.
        if (HotModelPoolCatalog.TryGetDefaultAlias(out string poolDefault)) return poolDefault;

        return "local-default";
    }

    /// <summary>
    /// The model_routed control event: which model was selected and where it runs. Every field that existed before is
    /// unchanged; provider and locality are always present, endpointHost only for a remote destination, and fallbackReason
    /// only when this turn did not run on the route first requested. None of them can carry a credential or a file path.
    /// </summary>
    internal static JsonObject BuildModelRoutedEvent(
        RouteDecisionDto modelRoute,
        LocalInferenceChatPreparation enginePreparation,
        bool manualModelLock,
        bool structuredOutput,
        string? requestModel,
        bool usesExternalProvider,
        string providerEndpoint,
        ModalityRouteOutcome? modality = null,
        bool allowComparisonBasis = true)
    {
        LocalInferenceEngineSelection? selectedEngine = enginePreparation.Selection;
        ChatRouteDestination destination = ChatRouteDestination.Describe(usesExternalProvider, providerEndpoint);
        string? fallbackReason = modelRoute.PreferenceFallbackReason is { } preferenceFallbackReason
            ? "Preferred candidate was unavailable for " + preferenceFallbackReason + "; automatic routing selected "
                + (modelRoute.PreferenceFallbackModel ?? "no model") + "."
            : !string.IsNullOrWhiteSpace(enginePreparation.FallbackReason)
            ? Trim(enginePreparation.FallbackReason)
            : modelRoute.FellBackToStandard
                ? "The requested role was unavailable, so PaRuX used the Standard role."
                : CorporateMode.IsActive
                    ? CorporateSmallModelFallback.CurrentFor(modelRoute.ModelPath)?.Combined
                    : null;

        string? selectedModel = ModelFileDisplayName.GetLeaf(modelRoute.ModelPath);
        JsonObject routed = JsonSerializer.SerializeToNode(new
        {
            parux_event = "model_routed",
            mode = modelRoute.Mode,
            autoProfile = modelRoute.AutoProfile,
            requiredIntelligence = modelRoute.RequiredIntelligenceScore,
            selectedModel,
            selectedIntelligence = modelRoute.SelectedIntelligenceScore,
            tokensPerSecond = modelRoute.SelectedBenchmarkTokensPerSecond,
            fellBackToStandard = modelRoute.FellBackToStandard,
            reasoningEffort = enginePreparation.Reasoning.Effort,
            reasoningBudget = enginePreparation.Reasoning.Budget,
            workload = enginePreparation.Workload,
            engineId = selectedEngine?.Engine.Descriptor.Id
                ?? (usesExternalProvider ? ChatRouteDestination.ExternalProvider : "llama.cpp"),
            engineVersion = selectedEngine?.Evidence.Request.CandidateEngineVersion,
            engineVariant = selectedEngine?.Variant.VariantId,
            engineReason = selectedEngine?.Reason,
            engineFallback = enginePreparation.FallbackReason,
            hotPool = selectedEngine == null && !string.Equals(requestModel, "local-default", StringComparison.Ordinal),
            manualLock = manualModelLock,
            structuredOutput,
            reason = modelRoute.SelectionReason,
            overrideMode = modelRoute.EffectiveOverrideMode,
            fallbackTrace = modelRoute.FallbackTrace,
            provider = destination.Provider,
            locality = destination.Locality
        })!.AsObject();

        // A verified comparison explains selection of the exact managed baseline
        // model. Do not copy it onto a manual, substituted or external execution.
        if (allowComparisonBasis && modelRoute.SelectionBasis == ChatModelSelectionBasis.VerifiedLocalComparison
            && modelRoute.Success && !usesExternalProvider && !manualModelLock
            && modelRoute.Mode == RouteMode.Auto && modelRoute.AutoProfile == AutoIntelligenceProfile.Balanced
            && modelRoute.ResolvedRole == "standard" && modelRoute.EffectiveOverrideMode == ScopedRouteMode.Automatic
            && !modelRoute.ExactCandidateForced && !modelRoute.ExactManagedModelForced
            && !modelRoute.FellBackToStandard && modelRoute.FallbackTrace.Count == 0
            && selectedEngine is null && fallbackReason is null && selectedModel is not null)
            routed["selectionBasis"] = ChatModelSelectionBasisWire.VerifiedLocalComparison;

        if (destination.EndpointHost is { } endpointHost) routed["endpointHost"] = endpointHost;
        if (fallbackReason is not null) routed["fallbackReason"] = fallbackReason;
        if (modality is not null) ModalityChatGate.Annotate(routed, modality);
        return routed;
    }

    // Bound to one verified single-file launch. This is presentation provenance,
    // not a process lease or a claim that the provider generated a complete answer.
    internal sealed record ComparisonLaunchSelection(TextLaunchBinding Launch, string Digest, string Endpoint)
    {
        internal static ComparisonLaunchSelection? Capture(string? modelPath, TextLaunchBinding launch, string? digest,
            string? winnerSha256, string endpoint)
        {
            // The owned text launch uses the local-compare argv alias, while
            // this endpoint sends local-default as its single-model selector.
            // Neither relationship is assumed for pool or arbitrary aliases.
            if (launch.Descriptor is not { ModelAlias: "local-compare" } descriptor
                || ModelDiscoveryIdentity.NormalizeSha256(digest) is not { } exactDigest
                || exactDigest != ModelDiscoveryIdentity.NormalizeSha256(winnerSha256)
                || !ExactTextModelProof.SameAbsolutePath(modelPath, descriptor.ModelPath)) return null;
            return new(launch, exactDigest, endpoint);
        }

        internal bool MatchesRequestModel(string? model) =>
            string.Equals(model, "local-default", StringComparison.Ordinal);

        internal bool MatchesDispatch(TextLaunchBinding? current, string? digest, string? wireModel,
            string currentEndpoint, Uri? requestUri, bool externalNow, bool poolActive) =>
            ReferenceEquals(Launch, current) && Digest == digest && MatchesRequestModel(wireModel)
            && !poolActive && !externalNow && Endpoint == currentEndpoint && requestUri is { IsAbsoluteUri: true }
            && !requestUri.IsFile && requestUri.UserInfo.Length == 0 && requestUri.Fragment.Length == 0
            && Uri.TryCreate(Endpoint + "/v1/chat/completions", UriKind.Absolute, out Uri? expected)
            && expected.IsLoopback && (expected.Scheme is "http" or "https") && expected.UserInfo.Length == 0
            && expected.Equals(requestUri);
    }

    /// <summary>
    /// Why a turn may not go to the external OpenAI-compatible server, or null when it may. Gaming Mode comes first and
    /// applies to loopback and LAN targets alike: no request is made while a game owns the PC.
    /// </summary>
    internal static (string Type, string Message)? OpenAiCompatibleRefusal(
        bool gamingActive, bool hasVisualInput, bool toolUse, bool documentMode, bool continueFinalMessage)
    {
        if (gamingActive)
            return (OpenAiCompatibleStates.GamingActive,
                "Gaming Mode is active, so PaRuX does not contact the external server. Chat returns when the game closes.");
        string? unsupported = hasVisualInput ? "Images are not sent to an external OpenAI-compatible server."
            : toolUse ? "Tool use needs PaRuX's own verified tool-calling model, so it is not sent to an external server."
            : documentMode ? "Document questions stay on PaRuX's own model, so your files are not sent to an external server."
            : continueFinalMessage ? "Continuing an edited answer needs PaRuX's own runtime."
            : null;
        return unsupported == null ? null
            : ("openai_compatible_unsupported",
               unsupported + " Switch chat back to PaRuX's own model in Settings > Models, or send this without it.");
    }

    /// <summary>
    /// Plain chat to the OpenAI-compatible server the user switched on. Retrieval context, tools and images are not
    /// forwarded to a server PaRuX does not manage: a turn that needs them is refused with a clear message instead of
    /// being sent without them or silently answered by another model. Persona and skill prompts still apply.
    /// </summary>
    private async Task ServeFromOpenAiCompatibleAsync(
        ChatCompletionRequest request, bool hasVisualInput, bool documentMode, bool toolUse, HttpResponse downstream, CancellationToken cancellationToken)
    {
        OpenAiCompatibleProviderService provider = _openAiProvider!;
        (string Type, string Message)? refusal = OpenAiCompatibleRefusal(
            _runtime.GamingMode || provider.GamingActive(), hasVisualInput, toolUse, documentMode, request.ContinueFinalMessage);
        if (refusal is { } refused)
        {
            downstream.StatusCode = StatusCodes.Status409Conflict;
            await downstream.WriteAsJsonAsync(new { error = new { message = refused.Message, type = refused.Type } }, cancellationToken);
            return;
        }

        ChatCompletionMessage? lastUser = request.Messages.LastOrDefault(m => m.Role == "user");
        SkillRouteResult routed = _skills.Route(lastUser?.Content ?? string.Empty, request.SkillId);
        if (routed.Skill != null) ApplySkillPromptShaping(request, routed.Skill, request.SkillParameters);
        ApplyPersonaPrompt(request, _personas.GetActive());

        OpenAiCompatibleProviderService.ChatTarget target;
        try
        {
            target = await provider.ResolveChatTargetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OpenAiCompatibleProviderException failure)
        {
            downstream.StatusCode = failure.HttpStatus;
            await downstream.WriteAsJsonAsync(new { error = new { message = failure.Message, type = failure.State } }, cancellationToken);
            return;
        }

        LocalInferenceRequest externalRequest = LocalInferenceChatBridge.BuildExternalProviderRequest(request, target.Model);
        int? renderedPromptTokens = await provider.TryCountVllmRenderedPromptAsync(target, externalRequest, cancellationToken)
            .ConfigureAwait(false);
        if (target.VllmRenderConsent is not null && !provider.IsVllmTargetCurrent(target))
        {
            downstream.StatusCode = StatusCodes.Status409Conflict;
            await downstream.WriteAsJsonAsync(new { error = new
            {
                message = "The selected vLLM provider changed. Review Settings and retry.", type = "openai_compatible_route_changed"
            } }, cancellationToken);
            return;
        }

        downstream.StatusCode = StatusCodes.Status200OK;
        downstream.ContentType = "text/event-stream";
        downstream.Headers.CacheControl = "no-cache";
        downstream.Headers.Append("X-Accel-Buffering", "no");
        string routeLine = "data: " + JsonSerializer.Serialize(new
        {
            parux_event = "model_routed",
            mode = "external",
            selectedModel = target.Model,
            engineId = OpenAiCompatibleProviderService.EngineId,
            engineReason = "The user switched chat to " + target.DisplayName + ".",
            provider = ChatRouteDestination.ExternalProvider,
            locality = "local",
            ownership = "USER_MANAGED",
            network = target.IsLan ? "lan" : "loopback",
            providerPromptTokens = renderedPromptTokens,
            providerPromptCountBasis = renderedPromptTokens.HasValue ? "provider_rendered" : "unverified"
        }) + "\n\n";
        await downstream.WriteAsync(routeLine, cancellationToken);
        await downstream.Body.FlushAsync(cancellationToken);

        await LocalInferenceChatBridge.StreamExternalProviderAsync(
            provider.CreateEngine(target),
            externalRequest,
            downstream,
            cancellationToken);
    }

    private static async Task WriteDirectAnswerAsync(string answer, HttpResponse downstream, CancellationToken cancellationToken)
    {
        downstream.StatusCode = StatusCodes.Status200OK;
        downstream.ContentType = "text/event-stream";
        downstream.Headers.CacheControl = "no-cache";
        string chunk = "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = answer } } } }) + "\n\n";
        await downstream.WriteAsync(chunk, cancellationToken);
        await downstream.WriteAsync("data: [DONE]\n\n", cancellationToken);
        await downstream.Body.FlushAsync(cancellationToken);
    }

    internal static bool ShouldUseLowLatencyPath(
        ChatCompletionRequest request, SkillRouteResult routed, bool hasVisualInput) =>
        request.PreferLowLatency
        && !IsDocumentChat(request)
        && !hasVisualInput
        && string.IsNullOrWhiteSpace(request.SkillId)
        && (routed.Skill == null || string.Equals(routed.Skill.Id, "general", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Enables the adaptive refusal buffer only when an actual distinct local uncensored model file
    /// exists on disk; otherwise tokens stream immediately without the ~45-55 ms hold overhead.
    /// </summary>
    internal static bool CanConsiderUncensoredFallback(
        AiProfileStatus profile,
        bool manualModelLock,
        bool usesExternalProvider,
        string? activeModelPath,
        string? uncensoredModelPath,
        Func<string, bool>? fileExists = null)
    {
        if (!profile.AutoUncensoredFallback
            || !string.Equals(profile.TextProfile, "STANDARD", StringComparison.Ordinal)
            || profile.GamingMode
            || manualModelLock
            || usesExternalProvider)
            return false;

        if (string.IsNullOrWhiteSpace(uncensoredModelPath))
            return false;

        Func<string, bool> exists = fileExists ?? File.Exists;
        if (!exists(uncensoredModelPath))
            return false;

        if (!string.IsNullOrWhiteSpace(activeModelPath))
        {
            try
            {
                if (string.Equals(
                    Path.GetFullPath(activeModelPath),
                    Path.GetFullPath(uncensoredModelPath),
                    StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch { }
        }

        return true;
    }

    private async Task<JsonObject> PrepareMcpProviderPayloadAsync(
        ChatCompletionRequest request, McpTurnRoute route, CancellationToken ct)
    {
        route.RequireCurrent(ct);
        var payload = await PrepareProviderPayloadAsync(request, stream: true, ct,
            token => ReasoningEffortCompatibility.GetCompatibilityAsync(Http, route.Endpoint, token), route).ConfigureAwait(false);
        route.RequireCurrent(ct);
        // This exact request also supplies the first rendered-count proof.
        if (!route.UsesExternalProvider)
            payload["stream_options"] = new JsonObject { ["include_usage"] = true };
        return payload;
    }

    private async Task<StreamingMcpToolLoop> CreateMcpToolLoopAsync(
        ChatCompletionRequest request,
        JsonArray tools,
        IReadOnlyCollection<string> advertisedToolNames,
        int contextTokens,
        HttpResponse downstream,
        RenderedToolPromptReuse? renderedToolPrompt,
        TextLaunchBinding? promptCountLaunch,
        McpTurnRoute route,
        CancellationToken cancellationToken)
    {
        JsonObject payload = await PrepareMcpProviderPayloadAsync(request, route, cancellationToken).ConfigureAwait(false);
        bool localDesktopOwner = DesktopOwnerRouteExtensions.IsDesktopOwner(downstream.HttpContext)
            && !route.UsesExternalProvider;
        return new StreamingMcpToolLoop(
            payload,
            tools,
            open: (body, ct) =>
            {
                route.RequireCurrent(ct);
                string endpoint = route.Endpoint;
                return OpenMcpRoundWithinBudgetAsync(body, contextTokens,
                    async (candidate, token) =>
                    {
                        route.RequireCurrent(token);
                        int? reused = renderedToolPrompt is { HasProof: true }
                            ? renderedToolPrompt.Take(endpoint, VerifyPromptCountLaunch(promptCountLaunch), candidate, token) : null;
                        if (reused.HasValue) ChatPhaseTrace.Current?.MarkOnce("toolloop_count_reused");
                        return reused ?? await _tokenCounter.TryCountRenderedChatPromptAsync(endpoint, candidate, token,
                            promptCountLaunch, () => ManagedPromptCountAvailable() && route.IsCurrent()).ConfigureAwait(false);
                    },
                    async (candidate, token) =>
                    {
                        string wireJson = candidate.ToJsonString(JsonOptions);
                        using var upstreamRequest = new HttpRequestMessage(HttpMethod.Post, endpoint + "/v1/chat/completions")
                        {
                            Content = new StringContent(wireJson, Encoding.UTF8, "application/json")
                        };
                        bool observedUserText = StreamingMcpToolLoop.ObservesSentUserText(wireJson);
                        ExternalTextProviderService.ApplyRemoteAuthorization(upstreamRequest, endpoint);
                        route.RequireCurrent(token);
                        var response = await Http.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                        StreamingMcpToolLoop.BindSentUserText(response, observedUserText);
                        return response;
                    }, ct, routeStillCurrent: route.IsCurrent);
            },
            invokeTool: (name, args, ct) => route.InvokeToolAsync(() =>
                _mcp.CallToolAsync(name, args, ct, advertisedToolNames,
                    localDesktopOwner ? request.ConversationId : null, downstream.HttpContext.Items["WorkbookTurnId"] as string,
                    // Earlier-chat search is allowed only for the desktop owner on the admitted local lane.
                    localDesktopOwner ? new PaRuX.Server.AgentSkills.ChatHistoryScope(request.ConversationId,
                        request.SkillParameters.TryGetValue(PromptCacheScopePolicy.ProjectScopeParameter, out string? historyProject) ? historyProject : null)
                        : null), ct),
            writeFrame: async (frame, ct) =>
            {
                if (ChatPhaseTrace.Enabled) (downstream.HttpContext.Items[nameof(ChatPhaseTrace)] as ChatPhaseTrace)?.MarkOnce("first_frame");
                await downstream.WriteAsync(frame, ct).ConfigureAwait(false);
                await downstream.Body.FlushAsync(ct).ConfigureAwait(false);
            },
            MaxMcpToolCallsPerRound,
            MaxMcpToolCallsPerTurn,
            MaxMcpToolResultCharactersPerTurn,
            verifyRoute: route.RequireCurrent);
    }

    private static int ReplyReserve(int? normalizedOutputCap) =>
        Math.Max(ReplyReserveTokens, normalizedOutputCap.GetValueOrDefault());

    private static int PromptLimitOrThrow(int contextTokens, int replyReserveTokens)
    {
        if (replyReserveTokens >= contextTokens)
            throw new PromptExceedsContextException(
                "The requested reply reserve leaves no room for input in the active context window. "
                + "Reduce the output token limit or choose a larger-context model.");
        return contextTokens - replyReserveTokens;
    }

    internal static async Task<HttpResponseMessage> OpenMcpRoundWithinBudgetAsync(
        JsonObject body, int contextTokens,
        Func<JsonObject, CancellationToken, Task<int?>> tryCountRendered,
        StreamingMcpToolLoop.OpenRound dispatch,
        CancellationToken ct,
        Func<bool>? routeStillCurrent = null)
    {
        ct.ThrowIfCancellationRequested();
        if (contextTokens > 0)
        {
            // Every round, including a final round whose tools were removed, uses
            // the canonical output cap actually carried by the normalized body.
            int? outputCap = body["max_tokens"] is JsonValue cap && cap.TryGetValue(out int max) && max > 0 ? max : null;
            int maximum = PromptLimitOrThrow(contextTokens, ReplyReserve(outputCap));
            int? exact = await tryCountRendered(body, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            int? estimate = exact.HasValue ? null : ChatPromptBudget.EstimateMcpRoundTokens(body);
            PromptExceedsContextException? refusal = ChatProxyFailureResponse.CreateToolLoopGrowthFailure(exact, maximum, estimate);
            if (refusal is not null) throw refusal;
            ChatPhaseTrace.Current?.MarkOnce("toolloop_count");
        }
        ct.ThrowIfCancellationRequested();
        if (routeStillCurrent?.Invoke() == false)
            throw new McpRouteChangedException();
        return await dispatch(body, ct).ConfigureAwait(false);
    }

    internal static async Task StreamWithFallbackAsync(
        TextReader reader, HttpResponse downstream, Func<CancellationToken, Task<bool>> tryEscalateAndRestart,
        CancellationToken cancellationToken)
    {
        var pending = new List<string>();
        var plainText = new StringBuilder();
        long firstDeltaTimestamp = 0;
        int pendingCharacters = 0;
        var bounded = new BoundedSseLineReader(reader);

        while (await bounded.ReadFramedLineAsync(cancellationToken) is { } frame)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Do not enqueue an unframed [DONE]: FlushPendingAsync and the
            // raw handoff normalize newlines for ordinary chunks.
            if (IsUnterminatedDone(frame)) break;
            string line = frame.Text;
            if (pending.Count == MaxPendingRefusalLines || line.Length + 1 > MaxPendingRefusalCharacters - pendingCharacters)
            {
                // Uninformative prelude traffic must not pin unbounded memory before the first token.
                // Give up the optional heuristic, not the ordered provider stream.
                await FlushPendingAsync(pending, downstream, cancellationToken);
                await ForwardRawLineAsync(line, downstream, cancellationToken);
                await PumpRawAsync(bounded, downstream, cancellationToken);
                return;
            }
            bool done = false;
            bool textChanged = false;
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                string data = line[5..].Trim();
                if (data == "[DONE]") { pending.Add(line); done = true; }
                else if (data.Length > 0)
                {
                    (string? fragment, bool isError, bool isReasoning) = TryExtractDelta(data);
                    if (isError)
                    {
                        pending.Add(line);
                        await FlushPendingAsync(pending, downstream, cancellationToken);
                        await PumpRawAsync(bounded, downstream, cancellationToken);
                        return;
                    }
                    if (isReasoning)
                    {
                        await downstream.WriteAsync(line + "\n\n", cancellationToken);
                        await downstream.Body.FlushAsync(cancellationToken);
                        continue;
                    }
                    pending.Add(line);
                    if (!string.IsNullOrEmpty(fragment))
                    {
                        if (firstDeltaTimestamp == 0) firstDeltaTimestamp = Stopwatch.GetTimestamp();
                        plainText.Append(fragment);
                        textChanged = true;
                    }
                }
                else pending.Add(line);
            }
            else pending.Add(line);
            pendingCharacters += line.Length + 1;

            bool windowElapsed = firstDeltaTimestamp != 0
                && Stopwatch.GetElapsedTime(firstDeltaTimestamp) >= FallbackDecisionWindow;

            // The verdict is a pure function of (text, windowElapsed, done) and the previous evaluation returned Hold, so a
            // blank/keep-alive/non-text SSE line with no new text, no elapsed window and no [DONE] cannot change it.
            if (!RefusalHold.ShouldEvaluate(textChanged, windowElapsed, done)) continue;
            RefusalHold.Verdict verdict = RefusalHold.Evaluate(plainText.ToString(), windowElapsed, done, AdaptiveFallbackHold);
            if (verdict != RefusalHold.Verdict.Hold)
            {
                if (verdict == RefusalHold.Verdict.Escalate
                    && await tryEscalateAndRestart(cancellationToken)) return;
                await FlushPendingAsync(pending, downstream, cancellationToken);
                await PumpRawAsync(bounded, downstream, cancellationToken);
                return;
            }
        }

        if (plainText.Length > 0
            && RefusalHeuristic.IsLikelyRefusal(plainText.ToString())
            && await tryEscalateAndRestart(cancellationToken)) return;
        await FlushPendingAsync(pending, downstream, cancellationToken);
    }

    private async Task<bool> TryEscalateAndRestartAsync(
        ChatCompletionRequest request, HttpResponse downstream, CancellationToken cancellationToken)
    {
        try { await _profiles.EscalateToUncensoredAsync(cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch { return false; }

        request.Model = "local-default";
        await downstream.WriteAsync(SwitchedEventLine, cancellationToken);
        await downstream.Body.FlushAsync(cancellationToken);

        using HttpResponseMessage retryUpstream = await OpenUpstreamAsync(request, cancellationToken);
        await using Stream retryStream = await retryUpstream.Content.ReadAsStreamAsync(cancellationToken);
        using var retryReader = new StreamReader(retryStream, Encoding.UTF8);
        await PumpRawAsync(retryReader, downstream, cancellationToken);
        return true;
    }

    internal Task<string> CompleteOnceAsync(string prompt, CancellationToken cancellationToken) =>
        CompleteOnceAsync(prompt, preferLowLatency: false, cancellationToken: cancellationToken);

    internal async Task<string> CompleteOnceAsync(string prompt, bool preferLowLatency, CancellationToken cancellationToken)
    {
        var request = new ChatCompletionRequest
        {
            Model = "local-compare",
            PreferLowLatency = preferLowLatency,
            Messages = new List<ChatCompletionMessage> { new() { Role = "user", Content = prompt } }
        };
        using HttpResponseMessage upstream = await OpenUpstreamAsync(request, cancellationToken);
        await using Stream stream = await upstream.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await ReadComparisonReplyAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> ReadComparisonReplyAsync(TextReader reader, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var bounded = new BoundedSseLineReader(reader);
        while (await bounded.ReadFramedLineAsync(cancellationToken) is { } frame)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string line = frame.Text;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]")
            {
                if (frame.IsTerminated) return text.ToString();
                break;
            }
            if (data.Length == 0) continue;
            (string? fragment, bool isError, bool isReasoning) = TryExtractDelta(data);
            if (isError) throw new InvalidOperationException("The model provider returned an error while generating.");
            if (!isReasoning && !string.IsNullOrEmpty(fragment))
            {
                if (fragment.Length > MaxCompareResponseCharacters - text.Length)
                    throw new InvalidDataException("The comparison response exceeded its text budget.");
                text.Append(fragment);
            }
        }
        throw new IOException("The model comparison ended before the provider confirmed a complete reply.");
    }

    internal static bool IsAttestationRefusal(Exception? failure)
    {
        for (int depth = 0; failure != null && depth < 16; depth++)
        {
            if (failure is PeerAttestationException) return true;
            if (failure is AggregateException aggregate && aggregate.InnerExceptions.Any(IsAttestationRefusal)) return true;
            failure = failure.InnerException;
        }
        return false;
    }

    private async Task<bool> TryServeFromCloudFallbackAsync(
        ChatCompletionRequest request,
        HttpResponse downstream,
        Exception localFailure,
        CancellationToken cancellationToken)
    {
        // A refused peer means something other than PaRuX's runtime holds the endpoint. That is an
        // integrity failure, not an availability one, so it must never be turned into a reason to
        // send the prompt anywhere else.
        if (IsAttestationRefusal(localFailure)) return false;
        if (_runtime.GamingMode || _runtime.UsesExternalProvider || request.ContinueFinalMessage) return false;
        if (!_cloudFallback.IsArmed(out _)) return false;

        string localReason = Trim(localFailure.Message);
        CloudFallbackStatus status = _cloudFallback.GetStatus();

        HttpResponseMessage response;
        try
        {
            response = await _cloudFallback.OpenStreamAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception fallbackFailure)
        {
            if (!downstream.HasStarted) return false;
            await WriteEventAsync(downstream, new
            {
                parux_event = "cloud_fallback_failed",
                localReason,
                detail = Trim(fallbackFailure.Message)
            }, cancellationToken);
            await WriteEventAsync(downstream, new
            {
                error = new
                {
                    message = "Local inference failed (" + localReason + ") and the cloud fallback also failed: "
                        + Trim(fallbackFailure.Message)
                }
            }, cancellationToken);
            await downstream.WriteAsync("data: [DONE]\n\n", cancellationToken);
            await downstream.Body.FlushAsync(cancellationToken);
            return true;
        }

        using (response)
        {
            if (!downstream.HasStarted)
            {
                downstream.StatusCode = StatusCodes.Status200OK;
                downstream.ContentType = "text/event-stream";
                downstream.Headers.CacheControl = "no-cache";
                downstream.Headers.Append("X-Accel-Buffering", "no");
            }

            await WriteEventAsync(downstream, new
            {
                parux_event = "cloud_fallback",
                provider = status.ProviderDisplayName,
                providerId = status.ProviderId,
                model = status.Model,
                reason = localReason,
                notice = "Local inference was unavailable for this turn, so it was answered by "
                    + status.ProviderDisplayName + " and left this device."
            }, cancellationToken);

            _cloudFallback.RecordUse(localReason);
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await PumpRawAsync(reader, downstream, cancellationToken);
        }
        return true;
    }

    private static async Task WriteEventAsync(HttpResponse downstream, object payload, CancellationToken cancellationToken)
    {
        await downstream.WriteAsync("data: " + JsonSerializer.Serialize(payload) + "\n\n", cancellationToken);
        await downstream.Body.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Reports a provider failure that happened after the SSE response already began. Rethrowing at
    /// that point cannot change a status code that is already on the wire, so the caller saw a
    /// successful stream that simply stopped - which is how a runtime rejecting PaRuX's own sampling
    /// grammar ("failed to parse grammar", HTTP 400) reached the coding agent as an empty answer and
    /// was spent, nine times over, being blamed on the model. Returns false when nothing has been
    /// written yet, so that path can still fail with a real status code.
    /// </summary>
    private static async Task<bool> TryReportStartedStreamFailureAsync(
        HttpResponse downstream, Exception failure, CancellationToken cancellationToken)
    {
        if (!downstream.HasStarted) return false;
        try
        {
            await WriteEventAsync(
                downstream,
                new { error = new { message = Trim(failure.Message), type = "provider_error" } },
                cancellationToken);
            await downstream.WriteAsync("data: [DONE]\n\n", cancellationToken);
            await downstream.Body.FlushAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // The connection is already gone; the original failure still propagates to the caller.
            return false;
        }
    }

    private async Task<HttpResponseMessage> OpenUpstreamAsync(ChatCompletionRequest request, CancellationToken cancellationToken,
        McpTurnRoute? mcpRoute = null, Action<string?>? observeWireModel = null)
    {
        mcpRoute?.RequireCurrent(cancellationToken);
        request.Stream = true;
        string endpoint = mcpRoute?.Endpoint ?? _runtime.ProviderEndpoint;
        using var upstreamRequest = new HttpRequestMessage(HttpMethod.Post, endpoint + "/v1/chat/completions");
        JsonObject streamPayload = mcpRoute == null
            ? await PrepareProviderPayloadAsync(request, stream: true, cancellationToken).ConfigureAwait(false)
            : await PrepareMcpProviderPayloadAsync(request, mcpRoute, cancellationToken).ConfigureAwait(false);
        ChatPhaseTrace.Current?.Mark("payload_built");
        // Real per-reply token usage for the chat indicator and /usage: ask the managed local server for
        // its terminal usage frame. Relayed untouched; the desktop parses it (ChatTokenUsageParser).
        if (!(mcpRoute?.UsesExternalProvider ?? _runtime.UsesExternalProvider))
            streamPayload["stream_options"] = new JsonObject { ["include_usage"] = true };
        if (observeWireModel is not null)
            observeWireModel(streamPayload["model"] is JsonValue model && model.TryGetValue<string>(out string? alias)
                ? alias : null);
        upstreamRequest.Content = new StringContent(
            streamPayload.ToJsonString(JsonOptions), Encoding.UTF8, "application/json");
        ExternalTextProviderService.ApplyRemoteAuthorization(upstreamRequest, mcpRoute?.Endpoint ?? _runtime.ProviderEndpoint);
        mcpRoute?.RequireCurrent(cancellationToken);
        HttpResponseMessage upstream = await Http.SendAsync(
            upstreamRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!upstream.IsSuccessStatusCode)
        {
            string detail = await upstream.Content.ReadAsStringAsync(cancellationToken);
            upstream.Dispose();
            throw new HttpRequestException($"The model provider returned HTTP {(int)upstream.StatusCode}: {Trim(detail)}");
        }
        if (!(mcpRoute?.UsesExternalProvider ?? _runtime.UsesExternalProvider)) LocalAiProcessManager.NoteTextHealthyFromTraffic();
        return upstream;
    }

    private async Task<bool> EnsureManagedRuntimeReadyOrWrite503Async(HttpResponse downstream, CancellationToken cancellationToken)
    {
        // A cold PaRuX runtime has no listener yet, which is different from an external
        // listener occupying the port. Give the managed lifecycle one chance to start its
        // configured resident before deciding that the port belongs to somebody else. This
        // keeps cold chat/concurrent first-use functional while the ownership check below
        // remains the final prompt-egress boundary.
        try
        {
            await _runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (TextRuntimeStateUnavailableException unavailable)
        {
            ChatProxyFailureResponse.AddRetryHint(downstream);
            await TextRuntimeUnavailableResponse.TryWriteAsync(downstream, unavailable, cancellationToken);
            return false;
        }
        catch (Exception exception)
        {
            await ChatProxyFailureResponse.WriteRuntimeUnavailableAsync(
                downstream, exception.Message, cancellationToken);
            return false;
        }

        if (_runtime.ManagedRuntimeOwned) return true;

        downstream.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await downstream.WriteAsJsonAsync(new
        {
            error = new
            {
                message = "Something else is using PaRuX's runtime port (127.0.0.1:" + LocalAiPaths.TextPort + ") and PaRuX "
                    + "did not start it, so it will not send your message there. Close the other "
                    + "program using that port - LM Studio serves on 1234 by default - then load "
                    + "a model again in Runtime. To use a runtime you manage yourself on purpose, "
                    + "configure it as an external provider instead."
            }
        }, cancellationToken);
        return false;
    }

    /// <summary>
    /// PrepareProviderPayload plus the served template's reasoning-effort vocabulary: an effort the
    /// template does not accept is a hard HTTP 500 from llama.cpp, not a hint it ignores.
    /// </summary>
    internal Task<JsonObject> PrepareProviderPayloadAsync(ChatCompletionRequest request, bool stream, CancellationToken cancellationToken) =>
        PrepareProviderPayloadAsync(request, stream, cancellationToken, ct =>
            ReasoningEffortCompatibility.GetCompatibilityAsync(Http, _runtime.ProviderEndpoint, ct));

    // Isolates payload policy from the production attested transport in portable tests.
    internal async Task<JsonObject> PrepareProviderPayloadAsync(ChatCompletionRequest request, bool stream,
        CancellationToken cancellationToken, Func<CancellationToken, Task<ReasoningEffortCompatibility.TemplateCompatibility>> readCompatibility,
        McpTurnRoute? mcpRoute = null)
    {
        JsonObject payload = PrepareProviderPayload(request, stream, mcpRoute);
        if (payload["chat_template_kwargs"] is JsonObject kwargs
            && kwargs["reasoning_effort"] is JsonValue effortValue
            && effortValue.TryGetValue(out string? effort)
            && !string.IsNullOrWhiteSpace(effort))
        {
            bool thinkingDisabled = kwargs["enable_thinking"] is JsonValue thinkingValue
                && thinkingValue.TryGetValue(out bool enableThinking)
                && !enableThinking;
            ReasoningEffortCompatibility.TemplateCompatibility compat = await readCompatibility(cancellationToken).ConfigureAwait(false);
            if (thinkingDisabled
                && compat.SupportsEnableThinking
                && string.Equals(effort, "minimal", StringComparison.OrdinalIgnoreCase)
                && !ReasoningEffortCompatibility.HasZeroThinkingEffort(compat.SupportedEfforts))
            {
                kwargs.Remove("reasoning_effort");
            }
            else
            {
                kwargs["reasoning_effort"] = ReasoningEffortCompatibility.Resolve(effort, compat.SupportedEfforts);
            }
        }
        return payload;
    }

    private JsonObject PrepareProviderPayload(ChatCompletionRequest request, bool stream, McpTurnRoute? mcpRoute = null)
    {
        JsonObject payload = BuildProviderPayload(request);
        payload["stream"] = stream;

        LocalStructuredOutputRequest? structuredOutput = StructuredOutputRequestTransport.TryRead(request);
        if (structuredOutput != null)
            payload["response_format"] = StructuredOutputJson.BuildOpenAiResponseFormat(structuredOutput);

        if (!(mcpRoute?.UsesExternalProvider ?? _runtime.UsesExternalProvider))
        {
            PromptCacheDecision cache = _promptCache.Decide(request, mcpRoute?.Endpoint ?? _runtime.ProviderEndpoint);
            payload["cache_prompt"] = cache.Reuse;
            payload["n_cache_reuse"] = cache.ReuseChunkTokens;

            AdaptiveReasoningPolicy.Decision reasoning = AdaptiveReasoningPolicy.Decide(request);
            // A caller-capped reply that is too small to hold hidden thinking plus an answer must not
            // be starved into an empty "length" completion: mirror LocalApiServerService's guard.
            // An explicit client setting is the caller's own contract and is never rewritten here.
            if (!reasoning.Explicit && ChatSamplingOptions.EffectiveMaxTokens(request) is { } cap && cap < 512 && reasoning.Budget > 0)
                reasoning = new AdaptiveReasoningPolicy.Decision("minimal", 0, reasoning.Demand);
            // AdaptiveReasoningPolicy already accounts for low latency after checking explicit
            // per-request controls. Reapplying it here would veto a caller's explicit choice.
            bool zeroThinking = reasoning.Budget <= 0;
            payload["reasoning_format"] = "auto";
            payload["reasoning_control"] = true;
            payload["thinking_budget_tokens"] = zeroThinking ? 0 : reasoning.Budget;
            if (zeroThinking)
                payload["reasoning_budget"] = 0;
            var templateKwargs = new JsonObject();
            // Preserve any other template arguments the client supplied (custom templates read them).
            if (request.ChatTemplateKwargs is { ValueKind: JsonValueKind.Object } clientKwargs)
                foreach (JsonProperty property in clientKwargs.EnumerateObject())
                    templateKwargs[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            templateKwargs["enable_thinking"] = !zeroThinking;
            templateKwargs["reasoning_effort"] = reasoning.Effort;
            payload["chat_template_kwargs"] = templateKwargs;

            ApplyContinuation(payload, request, usesExternalProvider: false);
        }
        else if (request.ContinueFinalMessage)
        {
            ApplyContinuation(payload, request, usesExternalProvider: true);
        }
        return payload;
    }

    internal static void ApplyContinuation(JsonObject payload, ChatCompletionRequest request, bool usesExternalProvider)
    {
        if (!request.ContinueFinalMessage) return;

        if (usesExternalProvider)
            throw new InvalidOperationException(
                "Continuing an edited reply is only supported on PaRuX's managed local runtime, not an external provider.");

        if (request.Messages.Count == 0
            || !string.Equals(request.Messages[^1].Role, "assistant", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "ContinueFinalMessage requires the final message to be the edited assistant turn to resume from.");

        payload["continue_final_message"] = true;
        payload["add_generation_prompt"] = false;
    }

    private static async Task FlushPendingAsync(List<string> pending, HttpResponse downstream, CancellationToken cancellationToken)
    {
        foreach (string line in pending)
        {
            await downstream.WriteAsync(line + "\n", cancellationToken);
            if (line.Length == 0) await downstream.Body.FlushAsync(cancellationToken);
        }
        pending.Clear();
    }

    internal static Task PumpRawAsync(TextReader reader, HttpResponse downstream, CancellationToken cancellationToken) =>
        PumpRawAsync(new BoundedSseLineReader(reader), downstream, cancellationToken);

    internal static async Task PumpRawAsync(BoundedSseLineReader reader, HttpResponse downstream, CancellationToken cancellationToken)
    {
        while (await reader.ReadFramedLineAsync(cancellationToken) is { } frame)
        {
            // A downstream reader must not see a newline invented by this
            // proxy as proof that the provider finished an otherwise partial turn.
            if (IsUnterminatedDone(frame)) break;
            await ForwardRawLineAsync(frame.Text, downstream, cancellationToken);
        }
    }

    // Send the ordinary route at admission, then upgrade it only for visible
    // answer evidence. Forward a complete provider event before adding our own
    // control event so it never splits a provider message or delays first text.
    internal static async Task PumpComparisonAnswerAsync(TextReader input, HttpResponse downstream,
        JsonObject route, string routeProof, Func<bool> sameDispatch, CancellationToken ct)
    {
        var reader = new BoundedSseLineReader(input);
        var observation = new ComparisonAnswerObservation();
        while (await reader.ReadFramedLineAsync(ct) is { } frame)
        {
            if (IsUnterminatedDone(frame)) return;
            bool visible = observation.Observe(frame);
            await ForwardRawLineAsync(frame.Text, downstream, ct);
            if (visible)
            {
                ct.ThrowIfCancellationRequested();
                if (sameDispatch())
                {
                    ct.ThrowIfCancellationRequested();
                    route["parux_event"] = ChatModelSelectionBasisWire.VerifiedReplyEvent;
                    route["selectionBasis"] = ChatModelSelectionBasisWire.VerifiedLocalComparison;
                    route["routeProof"] = routeProof;
                    await WriteEventAsync(downstream, route, ct);
                }
            }
            if (!observation.Pending)
            {
                await PumpRawAsync(reader, downstream, ct);
                return;
            }
        }
    }

    private static bool IsUnterminatedDone(BoundedSseLineReader.SseLine line)
    {
        if (line.IsTerminated || !line.Text.StartsWith("data:", StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> data = line.Text.AsSpan(5);
        // Android/Kotlin also trims the four C0 separator characters. Use
        // the superset here so normalization cannot create proof for it.
        static bool Trimmable(char c) => char.IsWhiteSpace(c) || c is >= '\u001c' and <= '\u001f';
        while (!data.IsEmpty && Trimmable(data[0])) data = data[1..];
        while (!data.IsEmpty && Trimmable(data[^1])) data = data[..^1];
        return data.SequenceEqual("[DONE]");
    }

    private static async Task ForwardRawLineAsync(string line, HttpResponse downstream, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ChatPhaseTrace.Enabled) (downstream.HttpContext.Items[nameof(ChatPhaseTrace)] as ChatPhaseTrace)?.MarkOnce("first_frame");
        await downstream.WriteAsync(line + "\n", cancellationToken);
        if (line.Length != 0) return;
        await downstream.Body.FlushAsync(cancellationToken);
        if (ChatPhaseTrace.Enabled) (downstream.HttpContext.Items[nameof(ChatPhaseTrace)] as ChatPhaseTrace)?.MarkOnce("first_flushed");
    }

    private static (string? fragment, bool isError, bool isReasoning) TryExtractDelta(string dataJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(dataJson);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("error", out _)) return (null, true, false);
            if (!root.TryGetProperty("choices", out JsonElement choices)
                || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return (null, false, false);
            JsonElement first = choices[0];
            if (first.TryGetProperty("delta", out JsonElement delta))
            {
                if (delta.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.String)
                    return (content.GetString(), false, false);
                if (delta.TryGetProperty("reasoning_content", out JsonElement reasoning) && reasoning.ValueKind == JsonValueKind.String)
                    return (reasoning.GetString(), false, true);
            }
            return (null, false, false);
        }
        catch (JsonException) { return (null, false, false); }
    }

    // SourceLabels describe every prompt ingredient, including conversation history, memory and
    // graph hints. The chat footer promises actual retrievable sources, so expose only documents
    // and web pages there. Keep the full pack for diagnostics and API users.
    internal static List<string> DisplaySources(ContextPackDto pack) => pack.Items
        .Where(item => item.Kind is "rag" or "rag_web" or "web" or "repository_file")
        .Select(item => item.Kind == "web" ? item.Source : item.Title)
        .Where(label => !string.IsNullOrWhiteSpace(label))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    internal const string DocumentPromptEvidenceUnavailable =
        "PaRuX could not confirm any usable passage in the selected documents for this reply, so it did not send the question to a model. "
        + "Try again or check that the right folders are selected and indexed.";

    private static bool IsDocumentChat(ChatCompletionRequest request) =>
        !request.ContinueFinalMessage && request.Documents is { Enabled: true };

    internal static async Task<bool> TryApplyDocumentContextAsync(
        ChatCompletionRequest request, ContextPackDto pack, HttpResponse downstream, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The preliminary plan authorized reasoning, not sending its old passages. Require evidence in the
        // actual second-pass prompt after budgeting: history, ledger entries and empty excerpts do not qualify.
        if (string.IsNullOrWhiteSpace(pack.PromptText) || !pack.Items.Any(item =>
            (item.Kind is "rag" or "rag_web") && !string.IsNullOrWhiteSpace(item.Content) && item.Content.Trim() != "…"))
        {
            await PaRuX.Server.Knowledge.DocumentChatResponder.WriteAsync(downstream, request.Stream,
                new(PaRuX.Server.Knowledge.DocumentChatKind.NotEnoughInformation,
                    DocumentPromptEvidenceUnavailable, Array.Empty<string>(), []),
                cancellationToken);
            return false;
        }

        ApplyContextPack(request, pack);
        PaRuX.Server.Knowledge.DocumentChatPlanner.ApplyGrounding(request);
        return true;
    }

    internal static void ApplyContextPack(ChatCompletionRequest request, ContextPackDto pack)
    {
        if (string.IsNullOrWhiteSpace(pack.PromptText)) return;
        ChatCompletionMessage? firstSystem = request.Messages.FirstOrDefault(m => m.Role == "system");
        if (firstSystem != null) firstSystem.Content += "\n\n" + pack.PromptText;
        else request.Messages.Insert(0, new ChatCompletionMessage { Role = "system", Content = pack.PromptText });
    }

    internal const string GrillMeStructuredOutputName = "parux_grill_me_turn";

    internal static void ApplySkillPromptShaping(ChatCompletionRequest request, SkillManifest skill, Dictionary<string, string> parameters)
    {
        if (skill.Id != "grill-me") return;
        string difficulty = parameters.GetValueOrDefault("difficulty", "Medium");
        string style = parameters.GetValueOrDefault("style", "Quiz");
        string questions = parameters.GetValueOrDefault("questions", "Auto");
        bool customQuestions = string.Equals(questions, "Custom", StringComparison.OrdinalIgnoreCase);

        string instruction = "You are running PaRuX's Grill Me skill. Quiz the user on the topic of their message. "
            + "Difficulty: " + difficulty + ". Style: " + style + ". "
            + (customQuestions
                ? "The user will supply their own questions; ask them to."
                : "Generate the questions yourself, one at a time.")
            + " Ask exactly one question, wait for the user's answer before giving feedback and asking the next one. "
            + "Never answer your own question. Match the requested difficulty honestly - Brutal should actually be hard.";

        if (!customQuestions)
        {
            instruction += " For every turn, respond with a single JSON object matching the required "
                + "schema: \"feedback\" (empty string for the very first question, since there is no "
                + "prior answer yet - otherwise honest feedback on the user's previous answer), "
                + "\"question\" (the next quiz question), \"options\" (2 to 6 short, mutually "
                + "exclusive candidate answers - exactly one correct unless the style calls for open "
                + "discussion), and \"allowOther\" (true only when a free-text answer is genuinely "
                + "more appropriate than the listed options, e.g. an open-ended Socratic or Interview "
                + "question).";

            StructuredOutputRequestTransport.Set(request, new LocalStructuredOutputRequest(
                GrillMeStructuredOutputName,
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["feedback"] = new JsonObject { ["type"] = "string" },
                        ["question"] = new JsonObject { ["type"] = "string" },
                        ["options"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["type"] = "string" },
                            ["minItems"] = 2,
                            ["maxItems"] = 6
                        },
                        ["allowOther"] = new JsonObject { ["type"] = "boolean" }
                    },
                    ["required"] = new JsonArray("feedback", "question", "options", "allowOther"),
                    ["additionalProperties"] = false
                }.ToJsonString()));
        }

        ChatCompletionMessage? firstSystem = request.Messages.FirstOrDefault(m => m.Role == "system");
        if (firstSystem != null) firstSystem.Content = instruction + "\n\n" + firstSystem.Content;
        else request.Messages.Insert(0, new ChatCompletionMessage { Role = "system", Content = instruction });
    }

    internal static void ApplyPersonaPrompt(ChatCompletionRequest request, Persona persona)
    {
        if (string.IsNullOrWhiteSpace(persona.SystemPrompt)) return;
        ChatCompletionMessage? firstSystem = request.Messages.FirstOrDefault(m => m.Role == "system");
        if (firstSystem != null) firstSystem.Content = persona.SystemPrompt + "\n\n" + firstSystem.Content;
        else request.Messages.Insert(0, new ChatCompletionMessage { Role = "system", Content = persona.SystemPrompt });
    }

    internal static JsonObject BuildProviderPayload(ChatCompletionRequest request)
    {
        var messages = new JsonArray();
        foreach (ChatCompletionMessage message in request.Messages)
        {
            var item = new JsonObject { ["role"] = message.Role };
            if (message.Images.Count == 0) item["content"] = message.Content;
            else
            {
                var parts = new JsonArray();
                if (!string.IsNullOrWhiteSpace(message.Content))
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });
                foreach (ChatImageContent image in message.Images)
                {
                    if (!image.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Only image attachments are accepted by this endpoint.");
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = $"data:{image.MediaType};base64,{image.Base64Data}" }
                    });
                }
                item["content"] = parts;
            }
            messages.Add(item);
        }
        var built = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = messages,
            ["stream"] = true
        };
        ChatSamplingOptions.Apply(built, request);
        return built;
    }

    private static string Trim(string value)
    {
        value = value.Trim();
        return value.Length <= 300 ? value : value[..300] + "…";
    }
}
