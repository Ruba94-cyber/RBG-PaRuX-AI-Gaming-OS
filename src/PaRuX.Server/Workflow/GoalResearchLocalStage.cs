using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;

namespace PaRuX.Server.Workflow;

internal enum GoalResearchStage { ExtractEvidence, SynthesizeDraft }

/// <summary>Local text inference for a single research step. No tools, provider fallback or public requests.</summary>
internal sealed class GoalResearchLocalStage(SmartRouterService router, LocalRuntimeService runtime)
{
    internal async Task<GoalResearchStageOutput?> RunAsync(GoalResearchStage stage, string goal,
        string systemInstruction, string prompt, CancellationToken ct)
    {
        if (runtime.UsesExternalProvider || !CanRun() || string.IsNullOrWhiteSpace(goal)
            || string.IsNullOrWhiteSpace(systemInstruction) || systemInstruction.Length > 4096
            || string.IsNullOrWhiteSpace(prompt) || prompt.Length > 32_768)
            return null;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, runtime.GamingCancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        CancellationToken token = limit.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            // The router may need an exclusive transition. Acquire the shared inference
            // lease afterwards, then verify the exact routed file still serves this process.
            RouteDecisionDto route = await router.ResolveAsync(BuildRoute(stage, goal), token).ConfigureAwait(false);
            if (!route.Success || !CanRun() || runtime.UsesExternalProvider) return null;
            await using MediaExecutionCoordinator.Lease lease =
                await runtime.AcquireTextInferenceAsync("goal-research:local-stage", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            string endpoint = LocalRuntimeService.CurrentManagedProviderEndpoint;
            TextLaunchBinding? launch = LocalAiProcessManager.GetVerifiedTextLaunchBinding();
            if (!TryAdmit(route, launch, out string alias) || launch is null || !StillCurrent()) return null;

            bool StillCurrent() => CanRun() && !token.IsCancellationRequested && !runtime.UsesExternalProvider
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
                Content = JsonContent.Create(new
                {
                    model = alias, stream = false, max_tokens = 1536,
                    chat_template_kwargs = new { enable_thinking = false },
                    messages = new[] { new { role = "system", content = systemInstruction },
                        new { role = "user", content = prompt } }
                })
            };
            using HttpResponseMessage response =
                await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || !StillCurrent()) return null;
            await response.Content.LoadIntoBufferAsync(65_536, token).ConfigureAwait(false);
            using JsonDocument json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token)
                .ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
            string? content = ReadResponse(json.RootElement, alias);
            token.ThrowIfCancellationRequested();
            return content is not null && StillCurrent()
                ? new(content, Path.GetFileName(launch.Descriptor!.ModelPath), route.ResolvedRole, route.FellBackToStandard)
                : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException) { return null; }
    }

    private bool CanRun() => !runtime.GamingMode && !runtime.IsGamingEpochClosed && !GamingHardOffWatch.MarkerActive();

    internal static RouteRequest BuildRoute(GoalResearchStage stage, string goal) =>
        AgentStepRouteRequest.Create(stage switch
        {
            GoalResearchStage.ExtractEvidence => "fast",
            GoalResearchStage.SynthesizeDraft => "reasoning",
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        }, goal);

    internal static bool TryAdmit(RouteDecisionDto route, TextLaunchBinding? launch, out string alias)
    {
        alias = string.Empty;
        if (!route.Success || launch?.Descriptor is not { ModelAlias: { Length: > 0 and <= 128 } recordedAlias } facts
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

    internal static string? ReadResponse(JsonElement root, string alias)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String
            || !string.Equals(model.GetString(), alias, StringComparison.Ordinal)
            || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() != 1 || choices[0].ValueKind != JsonValueKind.Object
            || !choices[0].TryGetProperty("finish_reason", out var end) || end.ValueKind != JsonValueKind.String
            || end.GetString() != "stop"
            || !choices[0].TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || message.TryGetProperty("tool_calls", out _) || message.TryGetProperty("function_call", out _)
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
            return null;
        string? text = content.GetString();
        return text is { Length: <= 16_384 } && !string.IsNullOrWhiteSpace(text) ? text : null;
    }
}

internal sealed record GoalResearchStageOutput(string Content, string ModelFile, string Role, bool UsedStandardFallback);
