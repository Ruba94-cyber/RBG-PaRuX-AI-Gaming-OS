using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

public sealed record LocalInferenceChatPreparation(
    LocalInferenceEngineSelection? Selection,
    string Workload,
    AdaptiveReasoningPolicy.Decision Reasoning,
    string? FallbackReason);

public sealed record LocalInferenceChatStreamResult(
    bool Completed,
    bool CanFallbackToBaseline,
    string? Error);

/// <summary>
/// Adapts the engine-neutral serving boundary to PaRuX's existing OpenAI-compatible SSE Chat
/// contract. Runtime mutation and inference are deliberately different scheduling domains:
/// loading/switching a direct engine owns the process-wide exclusive GPU writer, while an already
/// resident engine streams under a shared text-reader lease. This preserves batching/concurrent
/// turns without ever replacing an engine underneath an admitted response.
/// </summary>
public sealed class LocalInferenceChatBridge
{
    private readonly LocalInferenceEngineCoordinator _engines;
    private readonly LocalRuntimeService _runtime;

    public LocalInferenceChatBridge(
        LocalInferenceEngineCoordinator engines,
        LocalRuntimeService runtime)
    {
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    public Task<LocalInferenceChatPreparation> PrepareAsync(
        ChatCompletionRequest request,
        string? selectedGgufPath,
        bool manualModelLock,
        bool hasVisualInput,
        bool requiresToolCalling,
        bool requiresProviderFallback,
        bool hasRetrievalContext,
        CancellationToken cancellationToken) =>
        PrepareAsync(
            request,
            selectedGgufPath,
            manualModelLock,
            hasVisualInput,
            requiresToolCalling,
            requiresProviderFallback,
            hasRetrievalContext,
            requiresStructuredOutput: false,
            cancellationToken);

    public async Task<LocalInferenceChatPreparation> PrepareAsync(
        ChatCompletionRequest request,
        string? selectedGgufPath,
        bool manualModelLock,
        bool hasVisualInput,
        bool requiresToolCalling,
        bool requiresProviderFallback,
        bool hasRetrievalContext,
        bool requiresStructuredOutput,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AdaptiveReasoningPolicy.Decision reasoning = AdaptiveReasoningPolicy.Decide(request);
        string workload = InferWorkload(request, hasRetrievalContext);

        LocalInferenceEngineSelection? selection = null;
        if (!_runtime.UsesExternalProvider)
        {
            selection = await _engines.TrySelectAutoAsync(
                selectedGgufPath,
                workload,
                manualModelLock,
                hasVisualInput,
                requiresToolCalling,
                requiresProviderFallback,
                requiresStructuredOutput,
                cancellationToken).ConfigureAwait(false);
        }

        if (selection == null)
        {
            await _runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
            return new LocalInferenceChatPreparation(null, workload, reasoning, null);
        }

        try
        {
            // Engine EnsureReady can stop llama.cpp and make a different resident claim VRAM. That
            // is a runtime transition, never shared inference. Existing text readers drain first;
            // once this writer queues, new readers wait instead of being admitted onto an engine
            // that is about to disappear.
            await using MediaExecutionCoordinator.Lease transition = await MediaExecutionCoordinator.Current
                .AcquireAsync("text-transition:" + selection.Engine.Descriptor.Id, cancellationToken)
                .ConfigureAwait(false);
            await selection.Engine.EnsureReadyAsync(selection.Variant.StableKey, cancellationToken)
                .ConfigureAwait(false);
            return new LocalInferenceChatPreparation(selection, workload, reasoning, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            await _engines.ReportServingFailureAsync(selection, ex.Message, CancellationToken.None).ConfigureAwait(false);
            try { await selection.Engine.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            await _runtime.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
            return new LocalInferenceChatPreparation(
                null,
                workload,
                reasoning,
                "Alternative local engine load failed; PaRuX restored llama.cpp: " + Trim(ex.Message));
        }
    }

    public async Task<LocalInferenceChatStreamResult> StreamAsync(
        LocalInferenceChatPreparation preparation,
        ChatCompletionRequest request,
        HttpResponse downstream,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(downstream);
        LocalInferenceEngineSelection selection = preparation.Selection
            ?? throw new InvalidOperationException("Direct-engine stream requested without an engine selection.");

        LocalInferenceRequest localRequest = BuildEngineRequest(preparation, request, stream: true);

        bool emittedModelDelta = false;
        try
        {
            // There is intentionally a small gap between PrepareAsync's transition and here so
            // unrelated work is not blocked while context/tool preparation happens. Acquire a read
            // lease now, then verify the exact resident again under that lease. If another legitimate
            // transition won the gap, fail before emitting bytes and let the baseline retry rather
            // than accidentally generating on the wrong model.
            await using MediaExecutionCoordinator.Lease inference = await _runtime
                .AcquireTextInferenceAsync("direct-engine:" + selection.Engine.Descriptor.Id, cancellationToken)
                .ConfigureAwait(false);
            LocalInferenceEngineStatus resident = await selection.Engine.GetStatusAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!resident.Healthy
                || !string.Equals(resident.ActiveModelVariantId, selection.Variant.StableKey, StringComparison.OrdinalIgnoreCase))
            {
                string changed = "The selected direct engine was replaced before inference began; no output was emitted.";
                await _engines.ReportServingFailureAsync(selection, changed, CancellationToken.None).ConfigureAwait(false);
                return new LocalInferenceChatStreamResult(false, true, changed);
            }

            await foreach (LocalInferenceChunk chunk in selection.Engine.StreamAsync(
                localRequest, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(chunk.Error))
                {
                    await _engines.ReportServingFailureAsync(selection, chunk.Error, CancellationToken.None).ConfigureAwait(false);
                    if (!emittedModelDelta)
                        return new LocalInferenceChatStreamResult(false, true, chunk.Error);
                    await WriteErrorAsync(downstream, chunk.Error, cancellationToken).ConfigureAwait(false);
                    return new LocalInferenceChatStreamResult(false, false, chunk.Error);
                }

                if (!string.IsNullOrEmpty(chunk.Reasoning))
                {
                    emittedModelDelta = true;
                    await WriteDeltaAsync(downstream, "reasoning_content", chunk.Reasoning, cancellationToken).ConfigureAwait(false);
                }
                if (!string.IsNullOrEmpty(chunk.Content))
                {
                    emittedModelDelta = true;
                    await WriteDeltaAsync(downstream, "content", chunk.Content, cancellationToken).ConfigureAwait(false);
                }
                if (chunk.Completed)
                {
                    await _engines.ReportServingSuccessAsync(selection, CancellationToken.None).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (selection.Engine.Descriptor.Id is (LocalInferenceEngineRegistry.WindowsMlGenAiId or LocalInferenceEngineRegistry.ExLlamaV3Id)
                        && chunk.OwnedUsage is { } usage
                        // A terminal zero can describe an empty reply, not output already relayed to Chat.
                        && (usage.Completion > 0 || usage.Completion == 0 && !emittedModelDelta))
                    {
                        // A failed wire write may already have exposed a partial usage frame.
                        // Never let a baseline fallback follow that response.
                        emittedModelDelta = true;
                        await WriteUsageAsync(downstream, usage.Prompt, usage.Completion, cancellationToken).ConfigureAwait(false);
                    }
                    else if (selection.Engine.Descriptor.Id == LocalInferenceEngineRegistry.ExLlamaV3Id
                        && chunk.OwnedUsage is null && chunk.OwnedPromptOnlyTokens is int promptOnly && promptOnly > 0)
                    {
                        emittedModelDelta = true;
                        string promptUsage = "data: " + JsonSerializer.Serialize(new
                        {
                            choices = Array.Empty<object>(),
                            usage = new { prompt_tokens = promptOnly }
                        }) + "\n\n";
                        await downstream.WriteAsync(promptUsage, cancellationToken).ConfigureAwait(false);
                    }
                    await WriteDoneAsync(downstream, cancellationToken).ConfigureAwait(false);
                    return new LocalInferenceChatStreamResult(true, false, null);
                }
            }

            const string premature = "The selected local inference engine ended before a completion marker.";
            await _engines.ReportServingFailureAsync(selection, premature, CancellationToken.None).ConfigureAwait(false);
            if (!emittedModelDelta)
                return new LocalInferenceChatStreamResult(false, true, premature);
            await WriteErrorAsync(downstream, premature, cancellationToken).ConfigureAwait(false);
            return new LocalInferenceChatStreamResult(false, false, premature);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            await _engines.ReportServingFailureAsync(selection, ex.Message, CancellationToken.None).ConfigureAwait(false);
            try { await selection.Engine.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            if (!emittedModelDelta)
                return new LocalInferenceChatStreamResult(false, true, ex.Message);
            await WriteErrorAsync(downstream, ex.Message, cancellationToken).ConfigureAwait(false);
            return new LocalInferenceChatStreamResult(false, false, ex.Message);
        }
    }

    /// <summary>
    /// Streams a turn to a USER_MANAGED OpenAI-compatible server the user switched on for chat. Unlike a direct
    /// PaRuX engine there is no baseline fallback: silently answering from a different model than the one the user
    /// chose would hide the failure, so every problem is reported as an error event and the stream ends. No GPU lease
    /// is taken because the work does not run on PaRuX's runtime.
    /// </summary>
    public static async Task<LocalInferenceChatStreamResult> StreamExternalProviderAsync(
        ILocalInferenceEngine engine,
        LocalInferenceRequest localRequest,
        HttpResponse downstream,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(localRequest);
        ArgumentNullException.ThrowIfNull(downstream);
        const string errorType = "openai_compatible_provider_error";
        try
        {
            await foreach (LocalInferenceChunk chunk in engine.StreamAsync(localRequest, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(chunk.Error))
                {
                    await WriteErrorAsync(downstream, chunk.Error, cancellationToken, errorType).ConfigureAwait(false);
                    return new LocalInferenceChatStreamResult(false, false, chunk.Error);
                }
                if (!string.IsNullOrEmpty(chunk.Reasoning))
                    await WriteDeltaAsync(downstream, "reasoning_content", chunk.Reasoning, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(chunk.Content))
                    await WriteDeltaAsync(downstream, "content", chunk.Content, cancellationToken).ConfigureAwait(false);
                if (chunk.Completed)
                {
                    if (chunk.ExternalUsage is { } usage)
                        await downstream.WriteAsync(usage.ToUsageFrame(), cancellationToken).ConfigureAwait(false);
                    await WriteDoneAsync(downstream, cancellationToken).ConfigureAwait(false);
                    return new LocalInferenceChatStreamResult(true, false, null);
                }
            }
            const string premature = "The server ended the answer before a completion marker.";
            await WriteErrorAsync(downstream, premature, cancellationToken, errorType).ConfigureAwait(false);
            return new LocalInferenceChatStreamResult(false, false, premature);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // An unexpected exception's text can carry paths or addresses; the caller gets a fixed sentence instead.
            const string unexpected = "The external server stream failed unexpectedly.";
            await WriteErrorAsync(downstream, unexpected, CancellationToken.None, errorType).ConfigureAwait(false);
            return new LocalInferenceChatStreamResult(false, false, unexpected);
        }
    }

    /// <summary>
    /// Maps the chat request to the engine boundary for an external server. Output length and temperature are sent
    /// only when the caller set them (0 / NaN mean "leave the server's own default"), because a fixed PaRuX default
    /// can exceed another server's context and be refused.
    /// </summary>
    internal static LocalInferenceRequest BuildExternalProviderRequest(ChatCompletionRequest request, string model)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new LocalInferenceRequest(
            ModelVariantId: model,
            Messages: request.Messages.Select(message => (message.Role, message.Content ?? string.Empty)).ToList(),
            MaxOutputTokens: request.MaxCompletionTokens ?? request.MaxTokens ?? 0,
            Temperature: request.Temperature ?? double.NaN,
            Stream: true);
    }

    internal static string InferWorkload(ChatCompletionRequest request, bool hasRetrievalContext)
    {
        string prompt = request.Messages.LastOrDefault(message =>
            string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content ?? string.Empty;
        if (string.Equals(AdaptiveReasoningPolicy.InferRole(prompt), "coding", StringComparison.Ordinal))
            return "coding";
        return hasRetrievalContext ? "long-context" : "chat";
    }

    internal static int RecommendMaxOutputTokens(
        string workload,
        AdaptiveReasoningPolicy.Decision reasoning)
    {
        workload = RuntimePerformanceTuner.NormalizeWorkload(workload);
        int answerBudget = workload == "chat" ? 4096 : 8192;
        return Math.Clamp(answerBudget + Math.Max(0, reasoning.Budget), 4096, 24_576);
    }

    internal static int EffectiveDirectOutputCap(
        LocalInferenceChatPreparation preparation, ChatCompletionRequest request)
    {
        int recommended = RecommendMaxOutputTokens(preparation.Workload, preparation.Reasoning);
        return ChatSamplingOptions.EffectiveMaxTokens(request) is { } explicitCap
            ? Math.Min(recommended, explicitCap)
            : recommended;
    }

    internal static LocalInferenceRequest BuildEngineRequest(
        LocalInferenceChatPreparation preparation,
        ChatCompletionRequest request,
        bool stream)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(request);
        LocalInferenceEngineSelection selection = preparation.Selection
            ?? throw new InvalidOperationException("Direct-engine request built without an engine selection.");
        return new LocalInferenceRequest(
            ModelVariantId: selection.Variant.StableKey,
            Messages: request.Messages.Select(message => (message.Role, message.Content ?? string.Empty)).ToList(),
            MaxOutputTokens: EffectiveDirectOutputCap(preparation, request),
            Temperature: request.PreferLowLatency ? 0.2 : 0.7,
            Stream: stream,
            Workload: preparation.Workload,
            EnableThinking: preparation.Reasoning.Budget > 0,
            StructuredOutput: StructuredOutputRequestTransport.TryRead(request));
    }

    private static async Task WriteDeltaAsync(
        HttpResponse downstream,
        string property,
        string value,
        CancellationToken cancellationToken)
    {
        object delta = property == "reasoning_content"
            ? new { reasoning_content = value }
            : new { content = value };
        string line = "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta } }
        }) + "\n\n";
        await downstream.WriteAsync(line, cancellationToken).ConfigureAwait(false);
        await downstream.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteErrorAsync(
        HttpResponse downstream,
        string? error,
        CancellationToken cancellationToken,
        string errorType = "local_inference_engine_error")
    {
        string bounded = Trim(error);
        string line = "data: " + JsonSerializer.Serialize(new
        {
            error = new { message = bounded, type = errorType }
        }) + "\n\n";
        await downstream.WriteAsync(line, cancellationToken).ConfigureAwait(false);
        await WriteDoneAsync(downstream, cancellationToken).ConfigureAwait(false);
    }

    private static Task WriteUsageAsync(HttpResponse downstream, int prompt, int completion, CancellationToken cancellationToken)
    {
        string frame = "data: " + JsonSerializer.Serialize(new
        {
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = prompt, completion_tokens = completion, total_tokens = (long)prompt + completion }
        }) + "\n\n";
        return downstream.WriteAsync(frame, cancellationToken);
    }

    private static async Task WriteDoneAsync(HttpResponse downstream, CancellationToken cancellationToken)
    {
        await downstream.WriteAsync("data: [DONE]\n\n", cancellationToken).ConfigureAwait(false);
        await downstream.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Trim(string? value)
    {
        value = (value ?? string.Empty).Trim();
        return value.Length <= 700 ? value : value[..700] + "…";
    }
}
