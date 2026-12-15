using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;

namespace PaRuX.Server.Workflow;

internal enum GoalResearchStage { ExtractEvidence, SynthesizeDraft, DesignObject, SynthesizeSocialDraft, DraftComicStory, DiscussComicStory, RewriteComicNarrative, RewriteComicPanel, RewriteComicEnding, DiscussComicPanel, RewriteComicCaption, DiscussTextStoryboard }

/// <summary>Local text inference for a single research step. No tools, provider fallback or public requests.</summary>
internal sealed class GoalResearchLocalStage(SmartRouterService router, LocalRuntimeService runtime)
{
    /// <summary>Current model-size floor for open-ended design; passing it does not prove quality.</summary>
    internal const long MinimumDesignModelBytes = 9L * 1000 * 1000 * 1000;

    internal Task<GoalResearchStageOutput?> RunAsync(GoalResearchStage stage, string goal,
        string systemInstruction, string prompt, CancellationToken ct) =>
        RunCoreAsync(stage, goal, systemInstruction, prompt, 0, TimeSpan.FromMinutes(5), ct);

    // Comic requests keep the normal Chat automatic profile without making it part of the untrusted prompt.
    internal Task<GoalResearchStageOutput?> RunComicAsync(GoalResearchStage stage, string subject,
        string systemInstruction, string prompt, string profile, Func<bool> profileIsCurrent, CancellationToken ct,
        int? draftPanelCount = null) =>
        stage == GoalResearchStage.DraftComicStory && !IsComicDraftPanelCountValid(draftPanelCount)
            ? Task.FromResult<GoalResearchStageOutput?>(null)
            : RunCoreAsync(stage, subject, systemInstruction, prompt, 0, TimeSpan.FromMinutes(5), ct,
                profile, profileIsCurrent, draftPanelCount);

    internal static bool IsReviewedComicText(GoalResearchStage stage) =>
        stage is GoalResearchStage.RewriteComicCaption or GoalResearchStage.RewriteComicPanel
            or GoalResearchStage.DiscussComicPanel or GoalResearchStage.DraftComicStory
            or GoalResearchStage.RewriteComicEnding or GoalResearchStage.DiscussComicStory
            or GoalResearchStage.RewriteComicNarrative;

    // A bounded reviewed comic text stage may reuse a resident exact selection,
    // never load a candidate, move profiles, or use the Automatic router as a fallback.
    internal Task<GoalResearchStageOutput?> RunReviewedComicTextAsync(GoalResearchStage stage,
        ChatRoutingPreferenceStore.ReviewedLocalSelection reviewed, string subject, string systemInstruction,
        string prompt, Func<bool> reviewIsCurrent, CancellationToken ct, int? draftPanelCount = null) =>
        IsReviewedComicText(stage) && (stage != GoalResearchStage.DraftComicStory || IsComicDraftPanelCountValid(draftPanelCount))
            ? RunCoreAsync(stage, subject, systemInstruction, prompt, 0,
                TimeSpan.FromMinutes(5), ct, profileIsCurrent: reviewIsCurrent, draftPanelCount: draftPanelCount, reviewedComic: reviewed)
            : Task.FromResult<GoalResearchStageOutput?>(null);

    internal Task<GoalResearchStageOutput?> RunReviewedStoryboardDiscussionAsync(string question, string instruction,
        string prompt, ChatRoutingPreferenceStore.ReviewedLocalSelection reviewed, Func<bool> isCurrent, CancellationToken ct) =>
        RunCoreAsync(GoalResearchStage.DiscussTextStoryboard, question, instruction, prompt, 0, TimeSpan.FromMinutes(5),
            ct, profileIsCurrent: isCurrent, reviewedComic: reviewed);

    /// <summary>An object design; empty content means the routed model is too small for it.</summary>
    internal Task<GoalResearchStageOutput?> RunDesignAsync(string systemInstruction, string prompt, CancellationToken ct) =>
        RunCoreAsync(GoalResearchStage.DesignObject, "Design a printable 3D object.", systemInstruction, prompt,
            MinimumDesignModelBytes, TimeSpan.FromMinutes(5), ct);

    private async Task<GoalResearchStageOutput?> RunCoreAsync(GoalResearchStage stage, string goal,
        string systemInstruction, string prompt, long minimumModelBytes, TimeSpan timeLimit, CancellationToken ct,
        string? profile = null, Func<bool>? profileIsCurrent = null, int? draftPanelCount = null,
        ChatRoutingPreferenceStore.ReviewedLocalSelection? reviewedComic = null)
    {
        if ((stage == GoalResearchStage.DiscussTextStoryboard && reviewedComic is null)
            || runtime.UsesExternalProvider || !CanRun() || profileIsCurrent?.Invoke() == false || string.IsNullOrWhiteSpace(goal)
            || string.IsNullOrWhiteSpace(systemInstruction) || systemInstruction.Length > 4096
            || string.IsNullOrWhiteSpace(prompt) || prompt.Length > 32_768)
            return null;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, runtime.GamingCancellationToken);
        limit.CancelAfter(timeLimit);
        CancellationToken token = limit.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            // The router may need an exclusive transition. Acquire the shared inference
            // lease afterwards, then verify the exact routed file still serves this process.
            RouteDecisionDto? route = null;
            if (reviewedComic is null)
            {
                route = await router.ResolveAsync(BuildRoute(stage, goal, profile), token,
                    minimumAutomaticCandidateBytes: minimumModelBytes).ConfigureAwait(false);
                if (!CanRun() || runtime.UsesExternalProvider || profileIsCurrent?.Invoke() == false) return null;
                if (!route.Success)
                    return minimumModelBytes > 0 && route.FailureReasonCode == SmartRouterService.NoCandidateForStageSize
                        ? new(string.Empty, string.Empty, route.ResolvedRole, route.FellBackToStandard) : null;
            }
            await using MediaExecutionCoordinator.Lease lease =
                await runtime.AcquireTextInferenceAsync("goal-research:local-stage", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            string endpoint = LocalRuntimeService.CurrentManagedProviderEndpoint;
            TextLaunchBinding? launch = LocalAiProcessManager.GetVerifiedTextLaunchBinding();
            if (launch is null || !StillCurrent()) return null;
            string alias;
            using FileStream? reviewedFile = reviewedComic is null ? null
                : ChatRoutingPreferenceStore.TryHoldReviewedLocalSelection(reviewedComic, token);
            if (reviewedComic is not null)
            {
                if (reviewedFile is null || !TryAdmitReviewedLocalText(stage, reviewedComic, launch, out alias)
                    || !StillCurrent()) return null;
            }
            else if (route is null || !TryAdmit(stage, route, launch, out alias)) return null;
            string resolvedRole = route?.ResolvedRole ?? "standard";
            bool fellBack = route?.FellBackToStandard ?? false;
            // Verify the currently bound local path before contacting the engine.
            if (!SmartRouterService.HasObservedStageModelSize(launch.Descriptor!.ModelPath, minimumModelBytes))
                return new(string.Empty, Path.GetFileName(launch.Descriptor.ModelPath),
                    resolvedRole, fellBack);

            bool StillCurrent() => CanRun() && !token.IsCancellationRequested && !runtime.UsesExternalProvider
                && profileIsCurrent?.Invoke() != false
                && string.Equals(endpoint, LocalRuntimeService.CurrentManagedProviderEndpoint, StringComparison.Ordinal)
                && ReferenceEquals(launch, LocalAiProcessManager.GetVerifiedTextLaunchBinding());

            var uri = new Uri(endpoint);
            using var client = new HttpClient(new ManagedRuntimeKeyHandler(AttestedLoopbackHttp.CreateHandler(
                server => server.Address.Equals(IPAddress.Loopback) && server.Port == uri.Port && StillCurrent()
                    ? [launch.Identity] : Array.Empty<ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false,
                connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy)));
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(uri, "/v1/chat/completions"))
            {
                Content = JsonContent.Create(BuildBody(stage, alias, systemInstruction, prompt, draftPanelCount))
            };
            using HttpResponseMessage response =
                await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || !StillCurrent()) return null;
            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, token).ConfigureAwait(false);
            string? content = ParseResponse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false), alias);
            token.ThrowIfCancellationRequested();
            return content is not null && StillCurrent()
                ? new(content, Path.GetFileName(launch.Descriptor!.ModelPath), resolvedRole, fellBack,
                    launch.Descriptor.Backend, launch.Descriptor.Fingerprint,
                    LocalAiProcessManager.VerifiedTextModelDigestForLaunch(launch))
                : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException) { return null; }
    }

    private bool CanRun() => !runtime.GamingMode && !runtime.IsGamingEpochClosed && !GamingHardOffWatch.MarkerActive();

    // Keep the high-quality AUTO profile, but rank the installed pool for the operation the
    // worker will actually perform. The private goal can refine difficulty, not the text role.
    internal static RouteRequest BuildRoute(GoalResearchStage stage, string goal, string? profile = null)
    {
        RouteRequest request = AgentStepRouteRequest.Create(ExpectedRole(stage), goal);
        request.AutoProfile = profile is null ? AutoIntelligenceProfile.MaxIntelligence : AutoIntelligenceProfile.Normalize(profile);
        return request;
    }

    private static bool IsComicDraftPanelCountValid(int? count) =>
        count is >= 1 and <= ComicStoryDraft.MaximumPanels;

    private static string ExactComicDraftSchema(int? count)
    {
        if (!IsComicDraftPanelCountValid(count)) throw new ArgumentOutOfRangeException(nameof(count));

        // The count is a validated integer, not a string from the subject or any model output.
        return ComicDraftSchema.Replace("EXACT_PANEL_COUNT", count!.Value.ToString(CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    // Low temperature and a JSON grammar: without them the 4B model wrapped answers in code fences or drifted from
    // the shape the pipeline accepts. The pipeline still validates every field.
    internal static object BuildBody(GoalResearchStage stage, string alias, string systemInstruction, string prompt,
        int? draftPanelCount = null)
    {
        bool picking = stage == GoalResearchStage.ExtractEvidence;
        string schema = stage switch
        {
            GoalResearchStage.ExtractEvidence => PickSchema,
            GoalResearchStage.SynthesizeDraft => IdeaSchema,
            GoalResearchStage.SynthesizeSocialDraft => SocialSchema,
            GoalResearchStage.DesignObject => DesignSchema,
            GoalResearchStage.DraftComicStory => ExactComicDraftSchema(draftPanelCount),
            GoalResearchStage.DiscussComicStory or GoalResearchStage.DiscussComicPanel or GoalResearchStage.DiscussTextStoryboard => ComicDiscussionSchema,
            GoalResearchStage.RewriteComicNarrative => ComicNarrativeSchema,
            GoalResearchStage.RewriteComicPanel => ComicPanelSchema(ComicPanelField.ImagePrompt),
            GoalResearchStage.RewriteComicCaption => ComicPanelSchema(ComicPanelField.Caption),
            GoalResearchStage.RewriteComicEnding => ComicEndingSchema,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };
        var body = new
        {
            model = alias, stream = false,
            max_tokens = stage switch
            {
                GoalResearchStage.ExtractEvidence => 256,
                GoalResearchStage.RewriteComicPanel or GoalResearchStage.RewriteComicCaption => 512,
                GoalResearchStage.RewriteComicEnding => 1024,
                GoalResearchStage.DiscussComicPanel or GoalResearchStage.DiscussTextStoryboard => 1536,
                GoalResearchStage.DesignObject or GoalResearchStage.DraftComicStory => 4096,
                _ => 2560
            },
            temperature = picking ? 0.2 : 0.4,
            response_format = new
            {
                type = "json_schema",
                json_schema = new { name = "rows", schema = JsonSerializer.Deserialize<JsonElement>(schema) }
            },
            chat_template_kwargs = new { enable_thinking = false },
            messages = new[] { new { role = "system", content = systemInstruction },
                new { role = "user", content = prompt } }
        };
        if (stage != GoalResearchStage.DiscussTextStoryboard) return body;
        var textOnly = JsonSerializer.SerializeToNode(body)!.AsObject();
        textOnly["cache_prompt"] = false;
        textOnly["n_cache_reuse"] = 0;
        return textOnly;
    }

    private const string PickSchema = """{"type":"array","maxItems":12,"items":{"type":"integer","minimum":1}}""";
    private const string IdeaSchema = """
        {"type":"array","maxItems":10,"items":{"type":"object","additionalProperties":false,
         "required":["idea","uncertainty","evidence"],"properties":{
          "idea":{"type":"string","minLength":1,"maxLength":360},
          "uncertainty":{"type":"string","minLength":1,"maxLength":240},
          "evidence":{"type":"array","minItems":1,"maxItems":4,"items":{"type":"integer","minimum":1,"maximum":12}}}}}
        """;

    private const string SocialSchema = """
        {"type":"array","maxItems":10,"items":{"type":"object","additionalProperties":false,
         "required":["hook","body","callToAction","uncertainty","evidence"],"properties":{
          "hook":{"type":"string","minLength":1,"maxLength":65},
          "body":{"type":"string","minLength":1,"maxLength":230},
          "callToAction":{"type":"string","minLength":1,"maxLength":60},
          "uncertainty":{"type":"string","minLength":1,"maxLength":240},
          "evidence":{"type":"array","minItems":1,"maxItems":4,"items":{"type":"integer","minimum":1,"maximum":12}}}}}
        """;

    private const string ComicDraftSchema = """
        {"type":"object","additionalProperties":false,"required":["title","narrative","continuity","panels"],"properties":{
         "title":{"type":"string","minLength":1,"maxLength":96},
         "narrative":{"type":"string","minLength":1,"maxLength":2200},
         "continuity":{"type":"string","minLength":1,"maxLength":400},
         "panels":{"type":"array","minItems":EXACT_PANEL_COUNT,"maxItems":EXACT_PANEL_COUNT,"items":{
          "type":"object","additionalProperties":false,"required":["number","caption","imagePrompt"],"properties":{
           "number":{"type":"integer","minimum":1,"maximum":EXACT_PANEL_COUNT},
           "caption":{"type":"string","minLength":1,"maxLength":280},
           "imagePrompt":{"type":"string","minLength":1,"maxLength":360}}}}}}
        """;
    private const string ComicNarrativeSchema = """
        {"type":"object","additionalProperties":false,"required":["reply"],
         "properties":{"reply":{"type":"string","minLength":1,"maxLength":2200}}}
        """;

    private static string ComicPanelSchema(ComicPanelField field) => $$$$"""
        {"type":"object","additionalProperties":false,"required":["reply"],
         "properties":{"reply":{"type":"string","minLength":1,"maxLength":{{{{ComicStoryDraft.PanelFieldLimit(field).ToString(CultureInfo.InvariantCulture)}}}} }}}
        """;

    private static readonly string ComicEndingSchema = $$$$"""
        {"type":"object","additionalProperties":false,"required":["reply"],
         "properties":{"reply":{"type":"string","minLength":1,"maxLength":{{{{ComicStoryDraft.MaximumEndingLength}}}} }}}
        """;

    private const string ComicDiscussionSchema = """
        {"type":"object","additionalProperties":false,"required":["reply"],
         "properties":{"reply":{"type":"string","minLength":1,"maxLength":1600}}}
        """;

    private const string DesignSchema = """
        {"type":"object","additionalProperties":false,"required":["title","use","parts"],"properties":{
         "title":{"type":"string","minLength":1,"maxLength":60},"use":{"type":"string","minLength":1,"maxLength":200},
         "parts":{"type":"array","minItems":1,"maxItems":30,"items":{"type":"object","additionalProperties":false,
          "required":["op","shape","x","y","z","width","depth","height","rx","ry","rz"],"properties":{
           "op":{"enum":["add","cut"]},"shape":{"enum":["box","rounded_box","cylinder_z","cylinder_x","cylinder_y","sphere"]},
           "x":{"type":"number"},"y":{"type":"number"},"z":{"type":"number"},"width":{"type":"number"},
           "depth":{"type":"number"},"height":{"type":"number"},"rx":{"type":"number"},"ry":{"type":"number"},
           "rz":{"type":"number"}}}}}}
        """;

    internal static GoalResearchStageRouteView? StageRoute(GoalResearchStage stage, GoalResearchStageOutput output)
    {
        if (output.Backend is not { } backend) return null;
        var trace = new GoalResearchStageRouteView(ExpectedRole(stage), output.Role, backend,
            output.LaunchConfigurationFingerprint, output.VerifiedAtLaunchModelSha256);
        return ValidStageRoute(trace, stage, output.UsedStandardFallback) ? trace : null;
    }

    internal static bool ValidStageRoute(GoalResearchStageRouteView? trace, GoalResearchStage stage, bool usedStandardFallback) =>
        trace is null || (trace.RequestedRole == ExpectedRole(stage)
            && IsSupportedLocalRole(trace.ResolvedRole)
            && (!usedStandardFallback || trace.ResolvedRole == "standard")
            && IsSupportedLocalBackend(trace.RuntimeBackend)
            && (trace.LaunchConfigurationFingerprint is null
                ? trace.VerifiedAtLaunchModelSha256 is null
                : TextLaunchDescriptor.IsActualLaunchFingerprint(trace.LaunchConfigurationFingerprint)
                  && (trace.VerifiedAtLaunchModelSha256 is null
                      || ModelDiscoveryIdentity.NormalizeSha256(trace.VerifiedAtLaunchModelSha256) is { } sha
                          && sha == trace.VerifiedAtLaunchModelSha256)));

    private static string ExpectedRole(GoalResearchStage stage) => stage switch
    {
        GoalResearchStage.ExtractEvidence or GoalResearchStage.DiscussComicPanel or GoalResearchStage.DiscussTextStoryboard
            or GoalResearchStage.RewriteComicCaption => "standard",
        GoalResearchStage.SynthesizeDraft or GoalResearchStage.SynthesizeSocialDraft
            or GoalResearchStage.DraftComicStory or GoalResearchStage.DiscussComicStory or GoalResearchStage.RewriteComicNarrative
            or GoalResearchStage.RewriteComicPanel or GoalResearchStage.RewriteComicEnding => "reasoning",
        GoalResearchStage.DesignObject => "coding",
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    private static bool IsSupportedLocalRole(string role) => role is "standard" or "reasoning" or "coding" or "fast";

    private static bool IsSupportedLocalBackend(string backend) => backend is "text-cuda" or "text-vulkan";

    internal static bool TryAdmitReviewedComicText(GoalResearchStage stage,
        ChatRoutingPreferenceStore.ReviewedLocalSelection reviewed, TextLaunchBinding? launch, out string alias)
    {
        alias = string.Empty;
        return IsReviewedComicText(stage) && TryAdmitReviewedLocalText(stage, reviewed, launch, out alias);
    }

    private static bool TryAdmitReviewedLocalText(GoalResearchStage stage,
        ChatRoutingPreferenceStore.ReviewedLocalSelection reviewed, TextLaunchBinding? launch, out string alias)
    {
        alias = string.Empty;
        if (!(IsReviewedComicText(stage) || stage == GoalResearchStage.DiscussTextStoryboard)
            || launch?.Descriptor is not { ModelAlias: { Length: > 0 and <= 128 } recordedAlias } descriptor
            || !IsSupportedLocalBackend(descriptor.Backend)
            || !recordedAlias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            || Path.GetFileName(descriptor.ModelPath) != reviewed.Review.FileName
            || !ExactTextModelProof.SameAbsolutePath(Path.Combine(reviewed.Directory, reviewed.Review.FileName),
                descriptor.ModelPath)) return false;
        alias = recordedAlias;
        return true;
    }

    internal static bool TryAdmit(GoalResearchStage stage, RouteDecisionDto route, TextLaunchBinding? launch, out string alias)
    {
        alias = string.Empty;
        // A matching file can serve several roles. It is not sufficient proof
        // that the router admitted this operation or a supported fallback.
        if (!route.Success || route.Mode != RouteMode.Auto || route.RequestedRole is not null
            || route.TaskType != ExpectedRole(stage) || !IsSupportedLocalRole(route.ResolvedRole)
            || route.FellBackToStandard && route.ResolvedRole != "standard"
            || launch?.Descriptor is not { ModelAlias: { Length: > 0 and <= 128 } recordedAlias } facts
            || !IsSupportedLocalBackend(facts.Backend)
            || !recordedAlias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            || string.IsNullOrWhiteSpace(route.ModelPath) || string.IsNullOrWhiteSpace(facts.ModelPath)
            || !Path.IsPathFullyQualified(route.ModelPath) || !Path.IsPathFullyQualified(facts.ModelPath))
            return false;
        try
        {
            if (!string.Equals(Path.GetFullPath(route.ModelPath), Path.GetFullPath(facts.ModelPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return false;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
        alias = recordedAlias;
        return true;
    }

    private const int MaximumResponseBytes = 65_536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string? ParseResponse(byte[] bytes, string alias)
    {
        if (bytes.Length is 0 or > MaximumResponseBytes) return null;
        try
        {
            StrictUtf8.GetCharCount(bytes);
            using JsonDocument document = JsonDocument.Parse(bytes,
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            return ReadResponse(document.RootElement, alias);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
        { return null; }
    }

    private static string? ReadResponse(JsonElement root, string alias)
    {
        if (root.ValueKind != JsonValueKind.Object
            || (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            || !root.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String
            || !string.Equals(model.GetString(), alias, StringComparison.Ordinal)
            || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() != 1 || choices[0].ValueKind != JsonValueKind.Object
            || (choices[0].TryGetProperty("index", out var index)
                && (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int ordinal) || ordinal != 0))
            || !choices[0].TryGetProperty("finish_reason", out var end) || end.ValueKind != JsonValueKind.String
            || end.GetString() != "stop"
            || !choices[0].TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || (message.TryGetProperty("role", out var role)
                && (role.ValueKind != JsonValueKind.String || role.GetString() != "assistant"))
            || message.TryGetProperty("tool_calls", out _) || message.TryGetProperty("function_call", out _)
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
            return null;
        string? text = content.GetString();
        return text is { Length: <= 16_384 } && !string.IsNullOrWhiteSpace(text) ? text : null;
    }
}

internal sealed record GoalResearchStageOutput(string Content, string ModelFile, string Role, bool UsedStandardFallback,
    string? Backend = null, string? LaunchConfigurationFingerprint = null, string? VerifiedAtLaunchModelSha256 = null);
