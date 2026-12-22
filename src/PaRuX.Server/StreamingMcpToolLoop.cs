using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>
/// Streams an MCP tool-calling conversation to the client token by token. Every model turn is
/// requested with stream:true; text and reasoning deltas are forwarded the moment they arrive,
/// tool_call deltas are accumulated (never forwarded - the client has no use for half a JSON
/// argument string), and when a turn ends with tool calls they are executed, their results are
/// appended and the next turn is streamed the same way. A turn without tool calls ends the
/// stream. Previously the whole loop ran with stream:false and the finished answer was sent as a
/// single chunk, so the default chat path showed nothing until the last token was generated.
///
/// Trade-off (refusal heuristic): the old tool path returned the buffered answer directly and
/// never consulted <see cref="RefusalHeuristic"/>; only the no-tools path (StreamWithFallback)
/// buffers a bounded prefix for it. This loop keeps that exact contract - streaming a tool turn
/// cannot also hold its text back for a post-hoc refusal retry without re-introducing the very
/// latency this class removes, so no escalation is attempted here and none is silently claimed.
/// </summary>
internal sealed class StreamingMcpToolLoop
{
    internal const int MaxToolRounds = 5;

    /// <summary>Rounds in which a malformed/schema-invalid call is bounced back to the model with the validation error.</summary>
    internal const int MaxRepairRounds = 2;

    /// <summary>A tool that already failed this many times in one turn is not executed again.</summary>
    internal const int MaxExecutionFailuresPerTool = 2;

    /// <summary>
    /// Agent loop guard: the exact same call (tool name and arguments) is never executed twice in one turn - the result is
    /// already in the conversation, so a repeat only burns the tool budget. After this many rounds that tried to repeat,
    /// the loop stops offering tools and tells the model to answer with what it has.
    /// </summary>
    internal const int MaxLoopStrikes = 2;

    /// <summary>Sends one provider request (after any prompt-growth check) and returns the response with headers read.</summary>
    internal delegate Task<HttpResponseMessage> OpenRound(JsonObject payload, CancellationToken cancellationToken);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpResponseMessage, object>
        RoundsWithObservedUserText = new();
    private static readonly object PositiveInput = new();

    // Evidence only: inspect the very JSON sent by the final HTTP dispatch.
    // Unknown, unusual and oversized request shapes keep existing accounting.
    // A reply from another round never inherits this one-bit observation.
    internal static bool ObservesSentUserText(string wireJson)
    {
        if (wireJson.Length is 0 or > 256 * 1024) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(wireJson, new JsonDocumentOptions
            {
                MaxDepth = 24, AllowDuplicateProperties = false
            });
            if (!TryExact(document.RootElement, "messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
                return false;
            for (int i = messages.GetArrayLength() - 1; i >= 0; i--)
            {
                if (!TryExact(messages[i], "role", out var role) || role.ValueKind != JsonValueKind.String) return false;
                if (!role.ValueEquals("user")) continue;
                if (!TryExact(messages[i], "content", out var content)) return false;
                if (HasText(content)) return true;
                if (content.ValueKind != JsonValueKind.Array) return false;
                foreach (JsonElement part in content.EnumerateArray())
                    if (TryExact(part, "type", out var kind) && kind.ValueKind == JsonValueKind.String && kind.ValueEquals("text")
                        && TryExact(part, "text", out var text) && HasText(text))
                        return true;
                return false;
            }
        }
        catch (JsonException) { }
        return false;

        static bool HasText(JsonElement value) =>
            value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString());

        static bool TryExact(JsonElement obj, string name, out JsonElement value)
        {
            value = default;
            if (obj.ValueKind != JsonValueKind.Object) return false;
            bool found = false;
            foreach (JsonProperty property in obj.EnumerateObject())
            {
                if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (found || !property.NameEquals(name)) return false;
                found = true;
                value = property.Value;
            }
            return found;
        }
    }

    internal static void BindSentUserText(HttpResponseMessage response, bool observed)
    {
        if (observed) RoundsWithObservedUserText.AddOrUpdate(response, PositiveInput);
        else RoundsWithObservedUserText.Remove(response);
    }

    private readonly JsonObject _payload;
    private readonly JsonArray _tools;
    private readonly IReadOnlySet<string> _advertisedToolNames;
    private readonly OpenRound _open;
    private readonly Func<string, string, CancellationToken, Task<string>> _invokeTool;
    private readonly Func<string, CancellationToken, Task> _writeFrame;
    private readonly Action<CancellationToken>? _verifyRoute;
    private const int MaxPendingCallsPerRound = 64;
    private const int MaxToolNameCharacters = 128;
    private readonly int _maxCallsPerRound;
    private readonly int _maxCallsPerTurn;
    private int _toolCallsUsed;
    private int _toolResultCharactersRemaining;
    private readonly Dictionary<string, JsonObject?> _schemas;
    private readonly Dictionary<string, int> _executionFailures = new(StringComparer.Ordinal);
    private int _repairRoundsUsed;
    private bool _forceNoTools;
    private readonly HashSet<string> _executedSignatures = new(StringComparer.Ordinal);
    private int _loopStrikes;

    public StreamingMcpToolLoop(
        JsonObject payload,
        JsonArray tools,
        OpenRound open,
        Func<string, string, CancellationToken, Task<string>> invokeTool,
        Func<string, CancellationToken, Task> writeFrame,
        int maxCallsPerRound,
        int maxCallsPerTurn,
        int maxToolResultCharactersPerTurn,
        Action<CancellationToken>? verifyRoute = null)
    {
        _payload = payload;
        _tools = tools;
        _advertisedToolNames = McpToolCallAdmission.AdvertisedNames(tools);
        _open = open;
        _invokeTool = invokeTool;
        _writeFrame = writeFrame;
        _verifyRoute = verifyRoute;
        _maxCallsPerRound = maxCallsPerRound;
        _maxCallsPerTurn = maxCallsPerTurn;
        _toolResultCharactersRemaining = maxToolResultCharactersPerTurn;
        _schemas = ToolCallRepair.SchemasOf(tools);
        _payload["tools"] = tools;
        _payload["stream"] = true;
    }

    /// <summary>
    /// Opens the first round before the HTTP response has started, so a prompt-growth or transport
    /// failure still maps to a real status code. Returns null when the provider rejected the request
    /// (the caller then falls back to the plain, tool-less stream exactly as the buffered loop did).
    /// </summary>
    public async Task<HttpResponseMessage?> OpenFirstAsync(CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await _open(_payload, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        return null;
    }

    /// <summary>Runs the loop to completion. Once called the response has started: failures become a terminal error event.</summary>
    public async Task<bool> RunAsync(HttpResponseMessage first, CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = first;
        // At most MaxToolRounds + 1 completed provider rounds per user reply.
        var roundUsage = new List<ChatTokenUsage?>();
        var aggregateScope = new McpUsageAggregateScope();
        try
        {
            for (int round = 0; ; round++)
            {
                _verifyRoute?.Invoke(cancellationToken);
                bool toolsAllowed = round < MaxToolRounds && !_forceNoTools;
                if (response == null)
                {
                    if (!toolsAllowed) { _payload.Remove("tools"); _payload.Remove("tool_choice"); }
                    response = await _open(_payload, cancellationToken).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        string detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        int status = (int)response.StatusCode;
                        response.Dispose();
                        response = null;
                        await WriteTerminalErrorAsync(
                            "The model provider returned HTTP " + status + ": " + Trim(detail), cancellationToken).ConfigureAwait(false);
                        return false;
                    }
                }

                TurnResult turn;
                using (response)
                {
                    turn = await StreamTurnAsync(response, toolsAllowed, cancellationToken).ConfigureAwait(false);
                }
                response = null;

                if (turn.Failed)
                {
                    await WriteTerminalErrorAsync(turn.FailureMessage!, cancellationToken).ConfigureAwait(false);
                    return false;
                }
                if (turn.Errored) return false; // the provider's own error line was already forwarded, [DONE] sent
                aggregateScope.Observe(turn.CompletionId, turn.ReportedModel);
                roundUsage.Add(turn.GetUsage());
                if (turn.ToolCalls.Count == 0 || !toolsAllowed)
                {
                    // The route may retire while the final stream is draining.
                    // Already displayed text can remain, but its old rounds
                    // must not publish aggregate usage or a successful turn.
                    try { _verifyRoute?.Invoke(cancellationToken); }
                    catch (McpRouteChangedException)
                    {
                        await WriteTerminalErrorAsync(
                            "The chat runtime changed while finalizing this turn. Review the partial response "
                            + "and any tool activity before deciding whether to retry.",
                            cancellationToken, McpRouteChangedException.ErrorCode).ConfigureAwait(false);
                        return false;
                    }
                    string? usageFrame = aggregateScope.CanPublish ? BuildUsageFrame(roundUsage) : null;
                    if (usageFrame != null)
                        await _writeFrame(usageFrame, cancellationToken).ConfigureAwait(false);
                    await _writeFrame("data: [DONE]\n\n", cancellationToken).ConfigureAwait(false);
                    return true;
                }

                await ExecuteToolsAsync(turn, round, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (McpRouteChangedException changed)
        {
            await WriteTerminalErrorAsync(changed.Message, cancellationToken, McpRouteChangedException.ErrorCode)
                .ConfigureAwait(false);
            return false;
        }
        catch (PromptExceedsContextException refusal)
        {
            await WriteTerminalErrorAsync(refusal.Message, cancellationToken, PromptExceedsContextException.ErrorCode)
                .ConfigureAwait(false);
            return false;
        }
        catch (Exception failure)
        {
            // Headers are already on the wire: a rethrow would end the stream with a clean-looking 200.
            await WriteTerminalErrorAsync(Trim(failure.Message), cancellationToken).ConfigureAwait(false);
            return false;
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task ExecuteToolsAsync(TurnResult turn, int round, CancellationToken cancellationToken)
    {
        // 1. Inspect every call before anything runs: repair what is unambiguous, reject the rest with the reason.
        // Layers: provider IDs made unique, 64 KiB bound, strict JSON admission (exact advertised name, no duplicate keys),
        // then schema validation and bounded local repair.
        var prepared = new List<PreparedCall>();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (PendingToolCall call in turn.ToolCalls)
        {
            string id = call.Id;
            // A malformed provider can repeat or omit tool IDs. All tool messages in an
            // assistant turn must have unique IDs for reliable result correlation.
            if (id.Length is 0 or > 128 || !usedIds.Add(id))
            {
                int suffix = 0;
                do { id = "call_" + round + "_" + call.Index + "_" + suffix++; }
                while (!usedIds.Add(id));
            }
            string rawArguments = call.Arguments.Length == 0 ? "{}" : call.Arguments.ToString();
            ToolCallRepair.Outcome outcome;
            if (call.ArgumentsTooLarge)
                outcome = new ToolCallRepair.Outcome(ToolCallRepair.Status.Invalid, call.Name, "{}",
                    "The tool arguments exceeded the 64 KiB model-output limit.", Array.Empty<string>());
            else if (call.ParseError != null)
                outcome = new ToolCallRepair.Outcome(ToolCallRepair.Status.Invalid, call.Name, "{}", call.ParseError, Array.Empty<string>());
            else
            {
                outcome = ToolCallRepair.Inspect(call.Name, rawArguments, _schemas);
                if (outcome.Status != ToolCallRepair.Status.Invalid)
                {
                    McpToolCallAdmission.Result admission = McpToolCallAdmission.Inspect(outcome.Name, rawArguments, _advertisedToolNames);
                    if (!admission.Allowed)
                        outcome = new ToolCallRepair.Outcome(ToolCallRepair.Status.Invalid, outcome.Name, "{}", admission.Error, Array.Empty<string>());
                }
            }
            if (outcome.Status != ToolCallRepair.Status.Valid) McpToolUseTelemetry.RecordRepair("detected");
            if (outcome.Status == ToolCallRepair.Status.LocallyRepaired) McpToolUseTelemetry.RecordRepair("fixed-locally");
            prepared.Add(new PreparedCall(id, outcome, outcome.Name.Length == 0 ? call.Name : outcome.Name));
        }

        var callsArray = new JsonArray();
        foreach (PreparedCall p in prepared) callsArray.Add(CallJson(p));

        var assistant = new JsonObject { ["role"] = "assistant", ["content"] = turn.Content.ToString(), ["tool_calls"] = callsArray };
        if (turn.Reasoning.Length > 0) assistant["reasoning_content"] = turn.Reasoning.ToString();
        _payload["messages"]!.AsArray().Add(assistant);

        // 2. Bounded repair budget: the first MaxRepairRounds rounds that contain an invalid call bounce it back;
        // after that the call fails for good and the model is told to answer without tools.
        bool anyInvalid = prepared.Any(p => p.Outcome.Status == ToolCallRepair.Status.Invalid);
        bool repairAvailable = anyInvalid && _repairRoundsUsed < MaxRepairRounds;
        if (anyInvalid)
        {
            if (repairAvailable) _repairRoundsUsed++;
            else _forceNoTools = true;
        }

        var messageById = new Dictionary<string, string>(StringComparer.Ordinal);
        var admittedCalls = new JsonArray();
        int roundAllowance = Math.Min(_maxCallsPerRound, Math.Max(0, _maxCallsPerTurn - _toolCallsUsed));
        int slot = 0;
        int loopBlocked = 0;
        var repairEvents = new List<object>();
        foreach (PreparedCall p in prepared)
        {
            if (p.Outcome.Status == ToolCallRepair.Status.Invalid)
            {
                string schemaHint = _schemas.TryGetValue(p.Name, out JsonObject? sch)
                    ? " Expected arguments: " + ToolCallRepair.DescribeSchema(sch) + "." : string.Empty;
                if (repairAvailable)
                {
                    McpToolUseTelemetry.RecordRepair("reprompted");
                    messageById[p.Id] = "Tool call rejected and NOT executed: " + p.Outcome.Error + schemaHint
                        + " Send the call again with corrected arguments (" + (MaxRepairRounds - _repairRoundsUsed)
                        + " repair attempt(s) left), or answer without the tool.";
                    repairEvents.Add(new { id = p.Id, tool = p.Name, status = "reprompted", error = p.Outcome.Error });
                }
                else
                {
                    McpToolUseTelemetry.RecordRepair("exhausted");
                    messageById[p.Id] = "Tool call failed and was NOT executed: " + p.Outcome.Error
                        + " Repair attempts are exhausted. Do not call tools again; tell the user plainly that this tool call could not be completed.";
                    repairEvents.Add(new { id = p.Id, tool = p.Name, status = "exhausted", error = p.Outcome.Error });
                }
                continue;
            }

            if (_executionFailures.TryGetValue(p.Name, out int failed) && failed >= MaxExecutionFailuresPerTool)
            {
                messageById[p.Id] = "Tool call not executed: \"" + p.Name + "\" already failed " + failed
                    + " times in this turn. Do not retry it; tell the user it failed.";
                continue;
            }
            string signature = p.Name + "\u0001" + CanonicalArguments(p.Outcome.ArgumentsJson);
            if (_executedSignatures.Contains(signature))
            {
                loopBlocked++;
                McpToolUseTelemetry.RecordRepair("loop-blocked");
                messageById[p.Id] = "Tool call not executed: this exact call (same tool, same arguments) already ran in this turn and its result is above. Do not repeat it.";
                continue;
            }
            if (slot++ < roundAllowance)
            {
                _executedSignatures.Add(signature);
                admittedCalls.Add(CallJson(p));
            }
            else messageById[p.Id] = "Tool call skipped: the per-turn tool-call limit was reached.";
        }

        if (loopBlocked > 0)
        {
            _loopStrikes++;
            bool stop = _loopStrikes >= MaxLoopStrikes;
            if (stop) _forceNoTools = true;
            string guardNote = stop
                ? " The tool-call loop was stopped: answer the user now with the information you already have, and say plainly what could not be done."
                : " Use the earlier result, or call a different tool or different arguments.";
            foreach (PreparedCall p in prepared)
                if (messageById.TryGetValue(p.Id, out string? m) && m.StartsWith("Tool call not executed: this exact call", StringComparison.Ordinal))
                    messageById[p.Id] = m + guardNote;
            repairEvents.Add(new { id = "*", tool = "*", status = stop ? "loop-stopped" : "loop-blocked", error = loopBlocked + " repeated call(s) were not executed." });
        }

        string[] names = prepared.Select(p => p.Name).ToArray();
        await _writeFrame("data: " + JsonSerializer.Serialize(new { parux_event = "tool_calls", round, names }) + "\n\n",
            cancellationToken).ConfigureAwait(false);
        foreach (object repairEvent in repairEvents)
            await _writeFrame("data: " + JsonSerializer.Serialize(new { parux_event = "tool_repair", repair = repairEvent }) + "\n\n",
                cancellationToken).ConfigureAwait(false);

        // 3. Execute what is valid.
        _verifyRoute?.Invoke(cancellationToken);
        IReadOnlyList<McpToolCallBatchExecutor.Result> results = await McpToolCallBatchExecutor.ExecuteAsync(
            admittedCalls, _invokeTool, cancellationToken).ConfigureAwait(false);
        // The executor maps ordinary tool exceptions to result text. A witnessed route
        // change stays latched and stops the turn here rather than forwarding that result.
        _verifyRoute?.Invoke(cancellationToken);
        _toolCallsUsed += admittedCalls.Count;

        var nameById = prepared.ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
        foreach (McpToolCallBatchExecutor.Result result in results)
        {
            string resultText = result.Content;
            if (IsExecutionFailure(resultText) && nameById.TryGetValue(result.Id, out string? failedTool))
            {
                int count = _executionFailures.GetValueOrDefault(failedTool) + 1;
                _executionFailures[failedTool] = count;
                McpToolUseTelemetry.RecordRepair("execution-failure");
                resultText += count >= MaxExecutionFailuresPerTool
                    ? " (This tool has now failed " + count + " times this turn and will not run again; tell the user it failed.)"
                    : " (If this was caused by the arguments, correct them and retry once; otherwise answer without it.)";
            }
            if (_toolResultCharactersRemaining <= 0)
                resultText = "Tool result omitted: the cumulative tool-result budget is exhausted.";
            else
            {
                int limit = Math.Min(8_000, _toolResultCharactersRemaining);
                if (resultText.Length > limit)
                    resultText = resultText[..limit] + "\n[tool result truncated by the Context Engine budget]";
                _toolResultCharactersRemaining = Math.Max(0, _toolResultCharactersRemaining - resultText.Length);
            }
            messageById[result.Id] = resultText;
        }

        // 4. Exactly one tool message per tool_call_id, in the model's original call order, refused siblings included.
        foreach (PreparedCall p in prepared)
        {
            _payload["messages"]!.AsArray().Add(new JsonObject
            {
                ["role"] = "tool", ["tool_call_id"] = p.Id,
                ["content"] = messageById.GetValueOrDefault(p.Id) ?? "Tool call NOT executed: no result was returned."
            });
        }
    }

    private static string CanonicalArguments(string argumentsJson)
    {
        try { return JsonNode.Parse(argumentsJson)?.ToJsonString() ?? argumentsJson; }
        catch (JsonException) { return argumentsJson; }
    }

    private static JsonObject CallJson(PreparedCall p) => new()
    {
        ["id"] = p.Id,
        ["type"] = "function",
        ["function"] = new JsonObject { ["name"] = p.Name, ["arguments"] = p.Outcome.ArgumentsJson }
    };

    private static bool IsExecutionFailure(string result) =>
        result.StartsWith("Tool call failed:", StringComparison.Ordinal)
        || result.StartsWith("Tool reported an error:", StringComparison.Ordinal);

    private sealed record PreparedCall(string Id, ToolCallRepair.Outcome Outcome, string Name);

    private async Task<TurnResult> StreamTurnAsync(HttpResponseMessage response, bool toolsAllowed, CancellationToken cancellationToken)
    {
        var turn = new TurnResult
        {
            ObservedSentUserText = RoundsWithObservedUserText.Remove(response)
        };
        var calls = new SortedDictionary<int, PendingToolCall>();
        bool sawDone = false, sawFinish = false, sawAccountingFinish = false;
        string? finalFinishReason = null;
        var accountingDispatch = new McpUsageDispatchFence();
        var accountingIdentity = new McpUsageIdentityFence();
        McpUsageIdentityFence.Observation pendingIdentity = default;
        (JsonObject Metrics, bool SawFinish, bool HasChoiceEvidence)? pendingUsage = null;

        // A model that writes its call as text (<tool_call>... or <function=...>) must not have that raw markup
        // shown as the answer: while the start of the reply could still become such a call, frames are held back.
        var held = new List<string>();
        bool holding = false, holdDecided = false;
        async Task Emit(string frame, CancellationToken ct)
        {
            if (holding) held.Add(frame);
            else await _writeFrame(frame, ct).ConfigureAwait(false);
        }
        async Task ReleaseHeldAsync(CancellationToken ct)
        {
            holding = false;
            foreach (string frame in held) await _writeFrame(frame, ct).ConfigureAwait(false);
            held.Clear();
        }
        try
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var bounded = new BoundedSseLineReader(reader);
            while (await bounded.ReadFramedLineAsync(cancellationToken).ConfigureAwait(false) is { } frame)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string line = frame.Text;
                if (frame.IsTerminated)
                {
                    switch (accountingDispatch.Observe(line))
                    {
                        case McpUsageDispatchFence.Dispatch.StandardSingleData:
                            bool matchedObservedIdentity = accountingIdentity.MatchesObserved(pendingIdentity);
                            accountingIdentity.Observe(pendingIdentity);
                            pendingIdentity = default;
                            if (pendingUsage is { } pending)
                                turn.CaptureUsage(pending.Metrics, pending.SawFinish, pending.HasChoiceEvidence, matchedObservedIdentity);
                            pendingUsage = null;
                            break;
                        case McpUsageDispatchFence.Dispatch.AmbiguousData:
                            turn.InvalidateAccounting();
                            pendingIdentity = default;
                            pendingUsage = null;
                            break;
                    }
                }
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string data = line[5..].Trim();
                if (!frame.IsTerminated)
                {
                    // EOF alone is not a delimiter for accounting updates, text,
                    // or a provider marker that could complete a pending tool turn.
                    if (data.Length > 0) turn.InvalidateAccounting();
                    break;
                }
                if (data.Length == 0) continue;
                if (data == "[DONE]")
                {
                    // Do not delay legacy text/tool completion after its terminal line.
                    // An unclosed prior usage event or a non-message terminal cannot certify counts.
                    if (!accountingDispatch.IsPlainSingleData || pendingUsage is not null)
                        turn.InvalidateAccounting();
                    sawDone = true;
                    break;
                }

                string forwardLine = line;
                JsonNode? parsed;
                try { parsed = JsonNode.Parse(data, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }); }
                catch (JsonException)
                {
                    turn.InvalidateAccounting();
                    continue;
                }
                if (parsed is not JsonObject chunk)
                {
                    turn.InvalidateAccounting();
                    continue;
                }

                if (chunk.ContainsKey("error"))
                {
                    if (holding) await ReleaseHeldAsync(cancellationToken).ConfigureAwait(false);
                    await Emit(line + "\n\n", cancellationToken).ConfigureAwait(false);
                    await Emit("data: [DONE]\n\n", cancellationToken).ConfigureAwait(false);
                    turn.Errored = true;
                    return turn;
                }

                // This is an accounting-only observation. Leave the existing
                // first-choice rendering and tool processing unchanged.
                pendingIdentity = McpUsageIdentityFence.ReadFrame(chunk);
                bool dedicatedUsageBeforeFrame = turn.HasDedicatedUsage;
                // The client treats each reply's usage as a snapshot, not an increment.
                // Keep provider metrics per round, never forward intermediate counts.
                // Preserve mixed content/finish frames after removing only the metrics.
                if (chunk.ContainsKey("usage") || chunk.ContainsKey("timings"))
                {
                    pendingUsage = (ExtractAccountingFields(chunk), sawAccountingFinish, pendingIdentity.HasChoice);
                    chunk.Remove("usage");
                    chunk.Remove("timings");
                    if (chunk["choices"] is not JsonArray { Count: > 0 }) continue;
                    forwardLine = "data: " + chunk.ToJsonString();
                }

                JsonObject? choice = chunk["choices"] is JsonArray { Count: > 0 } choices
                    ? choices[0] as JsonObject : null;
                JsonObject? delta = choice?["delta"] as JsonObject;
                string? finishReason = StringOf(choice?["finish_reason"]);
                // A filtered terminal can account for withheld output, even
                // after a visible prefix. Preserve rendering and prompt usage.
                if (finishReason is "function_call" or "content_filter" || ContainsOpaqueCompletionOutput(delta))
                    turn.WithholdOpaqueCompletion();
                bool hasFinish = finishReason is not null;
                bool hasToolDelta = false;

                if (delta?["tool_calls"] is JsonArray toolDeltas)
                {
                    hasToolDelta = true;
                    foreach (JsonNode? tdNode in toolDeltas)
                    {
                        if (tdNode is not JsonObject td) continue;
                        if (td["index"] is not JsonValue iv || !iv.TryGetValue(out int idx) || idx < 0)
                        {
                            turn.Failed = true;
                            turn.FailureMessage = "The model emitted a tool call without a valid index; no tools were executed.";
                            return turn;
                        }
                        if (!calls.TryGetValue(idx, out PendingToolCall? pending))
                        {
                            if (calls.Count >= MaxPendingCallsPerRound)
                            {
                                turn.Failed = true;
                                turn.FailureMessage = "The model emitted too many tool calls in one turn; no tools were executed.";
                                return turn;
                            }
                            calls[idx] = pending = new PendingToolCall { Index = idx };
                        }
                        if (td["id"] is JsonValue idv && idv.TryGetValue(out string? callId) && !string.IsNullOrEmpty(callId))
                            pending.Id = callId;
                        if (td["function"] is JsonObject fn)
                        {
                            if (fn["name"] is JsonValue nv && nv.TryGetValue(out string? nm) && !string.IsNullOrEmpty(nm))
                            {
                                if (nm.Length > MaxToolNameCharacters - pending.Name.Length)
                                {
                                    turn.Failed = true;
                                    turn.FailureMessage = "The model emitted an oversized tool name; no tools were executed.";
                                    return turn;
                                }
                                pending.Name += nm;
                            }
                            if (fn["arguments"] is JsonValue av && av.TryGetValue(out string? args) && args is not null &&
                                !pending.ArgumentsTooLarge)
                            {
                                // Bound memory while receiving SSE chunks, before the JSON preflight.
                                // Do not retain partial executable arguments if the bound is exceeded.
                                if (args.Length > McpToolCallAdmission.MaxArgumentsCharacters - pending.Arguments.Length)
                                {
                                    pending.Arguments.Clear();
                                    pending.ArgumentsTooLarge = true;
                                }
                                else pending.Arguments.Append(args);
                            }
                        }
                    }
                }

                string? content = StringOf(delta?["content"]);
                string? reasoning = StringOf(delta?["reasoning_content"]);
                // A previous snapshot cannot certify a later output fragment,
                // including a tool argument that is not forwarded as text.
                if (!string.IsNullOrEmpty(content) || !string.IsNullOrEmpty(reasoning)
                    || delta?["tool_calls"] is JsonArray { Count: > 0 })
                {
                    turn.ObservedGeneratedOutput = true;
                    sawAccountingFinish = false;
                    if (dedicatedUsageBeforeFrame) turn.RetireDedicatedUsage();
                    turn.RetireMixedCompletion();
                }
                if (!string.IsNullOrEmpty(content)) turn.Content.Append(content);
                if (!string.IsNullOrEmpty(reasoning)) turn.Reasoning.Append(reasoning);
                if (hasFinish)
                {
                    sawFinish = true;
                    sawAccountingFinish = finishReason is "stop" or "length" or "tool_calls" or "content_filter" or "function_call";
                    finalFinishReason = finishReason;
                }

                if (toolsAllowed && calls.Count == 0 && !holdDecided && !string.IsNullOrEmpty(content))
                {
                    string lead = turn.Content.ToString().TrimStart();
                    if (lead.Length > 0)
                    {
                        if (ToolCallRepair.StartsTextualCall(lead)) { holding = true; holdDecided = true; }
                        else if (ToolCallRepair.CouldStartTextualCall(lead)) holding = true;
                        else { if (holding) await ReleaseHeldAsync(cancellationToken).ConfigureAwait(false); holdDecided = true; }
                    }
                }

                bool turnHasTools = calls.Count > 0;
                if (hasToolDelta && string.IsNullOrEmpty(content) && string.IsNullOrEmpty(reasoning) && !hasFinish)
                    continue; // pure tool_call delta: accumulated, never shown
                if (hasFinish && turnHasTools && toolsAllowed)
                    continue; // finish_reason=tool_calls ends the TURN, not the client's stream
                if (hasToolDelta)
                {
                    // Mixed chunk: forward only the text half.
                    delta!.Remove("tool_calls");
                    await Emit("data: " + chunk!.ToJsonString() + "\n\n", cancellationToken).ConfigureAwait(false);
                    continue;
                }
                await Emit(forwardLine + "\n\n", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (SseLineTooLongException)
        {
            turn.Failed = true;
            turn.FailureMessage = "The model emitted an oversized SSE message; no tools were executed.";
            return turn;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
        {
            turn.Failed = true;
            turn.FailureMessage = "The model provider stream was interrupted: " + Trim(ex.Message);
            return turn;
        }

        if (!sawDone && (accountingDispatch.HasPendingData || turn.HasNullablePromptOnly))
            turn.InvalidateAccounting();
        if (!accountingIdentity.CanPublish)
            turn.WithholdUnboundAccounting();
        else
        {
            turn.CompletionId = accountingIdentity.CompletionId;
            turn.ReportedModel = accountingIdentity.ReportedModel;
        }
        if (!sawDone && !sawFinish)
        {
            turn.Failed = true;
            turn.FailureMessage = "The model provider closed the stream before the answer was complete.";
            return turn;
        }

        // A bare [DONE] or a text/length finish marker does not commit pending
        // side-effecting calls. Only the provider's explicit "tool_calls"
        // finish_reason authorizes this turn's tool batch.
        if (toolsAllowed && calls.Count > 0 && finalFinishReason != "tool_calls")
        {
            turn.Failed = true;
            turn.FailureMessage = "The provider ended a tool turn without a tool_calls finish marker; no tools were executed.";
            return turn;
        }
        if (toolsAllowed && calls.Count == 0 && finalFinishReason == "tool_calls")
        {
            turn.Failed = true;
            turn.FailureMessage = "The provider declared tool_calls but sent no tool calls; no tools were executed.";
            return turn;
        }
        if (toolsAllowed && calls.Count == 0 && turn.Content.Length > 0)
        {
            List<ToolCallRepair.TextualCall> textual = ToolCallRepair.ParseTextualCalls(turn.Content.ToString(), out string remaining);
            if (textual.Count > 0)
            {
                // Recovered: the markup is not shown, the calls go through the same inspect/execute path.
                held.Clear();
                holding = false;
                turn.Content.Clear().Append(remaining);
                int i = 0;
                foreach (ToolCallRepair.TextualCall t in textual)
                {
                    var pending = new PendingToolCall { Index = i++, Name = t.Name, ParseError = t.ParseError };
                    pending.Arguments.Append(t.RawArguments);
                    turn.ToolCalls.Add(pending);
                    McpToolUseTelemetry.RecordRepair("textual-recovered");
                }
                return turn;
            }
        }
        if (holding) await ReleaseHeldAsync(cancellationToken).ConfigureAwait(false);

        if (toolsAllowed) foreach (PendingToolCall call in calls.Values) turn.ToolCalls.Add(call);
        return turn;
    }

    private static readonly string[] OpaqueCompletionFields = ["function_call", "audio", "refusal", "thinking", "reasoning"];

    private static bool ContainsOpaqueCompletionOutput(JsonObject? delta) =>
        delta is not null && (delta.Any(field => ExternalChatTokenUsage.IsCaseAlias(field.Key, OpaqueCompletionFields))
            || ExternalChatUsageIdentity.HasOpaqueCompletionOutput(delta, alternateReasoningIsOpaque: true));

    private static JsonObject ExtractAccountingFields(JsonObject frame)
    {
        // Retain only metrics while awaiting dispatch. The choice marker
        // preserves mixed or explicit empty semantics without copying generated text.
        var metrics = new JsonObject();
        if (frame["usage"] is { } usage) metrics["usage"] = usage.DeepClone();
        if (frame["timings"] is { } timings) metrics["timings"] = timings.DeepClone();
        if (frame["choices"] is JsonArray choices)
            metrics["choices"] = choices.Count > 0 ? new JsonArray(new JsonObject()) : new JsonArray();
        return metrics;
    }

    /// <summary>
    /// Count all completed provider requests in one user reply, including the repeated
    /// context and tool output sent back to the model. A missing count in ANY round
    /// makes that total unknown; never present a partial total as an exact one.
    /// </summary>
    private static string? BuildUsageFrame(IReadOnlyList<ChatTokenUsage?> rounds)
    {
        if (rounds.Count == 0) return null;
        static int? Sum(IReadOnlyList<ChatTokenUsage?> items, Func<ChatTokenUsage, int?> select)
        {
            long sum = 0;
            foreach (ChatTokenUsage? item in items)
            {
                if (item == null || select(item) is not int count) return null;
                sum += count;
                if (sum > int.MaxValue) return null;
            }
            return (int)sum;
        }

        int? prompt = Sum(rounds, u => u.PromptTokens);
        int? completion = Sum(rounds, u => u.CompletionTokens);
        int? cached = Sum(rounds, u => u.CachedPromptTokens);
        var usage = new JsonObject();
        if (prompt is int p) usage["prompt_tokens"] = p;
        if (completion is int c) usage["completion_tokens"] = c;
        if (prompt is int pp && completion is int cc && (long)pp + cc <= int.MaxValue)
            usage["total_tokens"] = pp + cc;

        var timings = new JsonObject();
        if (prompt is int totalPrompt && cached is int k && k <= totalPrompt)
            timings["cache_n"] = k;
        // A single provider rate is meaningful only for a single round.
        // Averaging per-round rates without durations would be misleading.
        if (rounds.Count == 1 && rounds[0] is { } single)
        {
            if (single.CompletionTokensPerSecond is double gen) timings["predicted_per_second"] = gen;
            if (single.PromptTokensPerSecond is double prefill) timings["prompt_per_second"] = prefill;
        }
        if (usage.Count == 0 && timings.Count == 0) return null;
        var frame = new JsonObject { ["choices"] = new JsonArray() };
        if (usage.Count > 0) frame["usage"] = usage;
        if (timings.Count > 0) frame["timings"] = timings;
        return "data: " + frame.ToJsonString() + "\n\n";
    }

    private async Task WriteTerminalErrorAsync(string message, CancellationToken cancellationToken, string? code = null)
    {
        try
        {
            string json = code == null
                ? JsonSerializer.Serialize(new { error = new { message, type = "provider_error" } })
                : JsonSerializer.Serialize(new { error = new { message, type = "provider_error", code } });
            await _writeFrame("data: " + json + "\n\n",
                cancellationToken).ConfigureAwait(false);
            await _writeFrame("data: [DONE]\n\n", cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { /* connection already gone */ }
    }

    private static string? StringOf(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static string Trim(string text) => text.Length <= 400 ? text : text[..400] + "...";

    private sealed class PendingToolCall
    {
        public int Index;
        public string Id = string.Empty;
        public string Name = string.Empty;
        public StringBuilder Arguments { get; } = new();
        public bool ArgumentsTooLarge;
        /// <summary>Set for a text-form call that could not be parsed; the call is rejected, not run.</summary>
        public string? ParseError;
    }

    private sealed class TurnResult
    {
        private ExplicitUsageSnapshot _terminalUsage = new();
        private bool _retiredDedicatedUsage;
        private readonly ExplicitUsageSnapshot _mixedUsage = new();
        private bool _retiredMixedCompletion;
        private ChatTokenUsage? _reportedTimings;
        private int? _timingCache;
        private bool _cacheTimingConflict;
        private bool _timingPromptInvalid;
        private bool _timingCompletionInvalid;
        private bool _timingPromptWithoutCache;
        private bool _invalidAccounting;
        private bool _unboundAccounting;
        private bool _opaqueCompletion;
        private int? _nullablePromptOnly;

        public string? CompletionId { get; set; }
        public string? ReportedModel { get; set; }
        public bool ObservedSentUserText { get; init; }
        public bool HasNullablePromptOnly => _nullablePromptOnly.HasValue;
        public bool HasDedicatedUsage => _terminalUsage.Observed || HasNullablePromptOnly;
        public bool ObservedGeneratedOutput { get; set; }
        public void InvalidateAccounting() => _invalidAccounting = true;
        public void WithholdUnboundAccounting() => _unboundAccounting = true;
        public void WithholdOpaqueCompletion() => _opaqueCompletion = true;

        public void RetireDedicatedUsage()
        {
            _retiredDedicatedUsage = true;
            if (HasNullablePromptOnly) InvalidateAccounting();
            _terminalUsage = new();
        }

        public void RetireMixedCompletion()
        {
            if (!_mixedUsage.Observed) return;
            _retiredMixedCompletion = true;
            _mixedUsage.RetireCompletion();
        }

        public void CaptureUsage(JsonObject frame, bool sawAccountingFinish, bool hasChoiceEvidence, bool matchedObservedIdentity)
        {
            // OpenAI-style dedicated usage frames take precedence over a
            // snapshot carried with a content/finish delta. Do not combine
            // counts across those two phases or hide conflicting final frames.
            if (frame["usage"] is JsonNode usage)
            {
                if (HasNullablePromptOnly)
                    InvalidateAccounting(); // The nullable shape is a single complete observation, never merged.
                else if (matchedObservedIdentity && sawAccountingFinish && frame["choices"] is JsonArray { Count: 0 }
                    && !_terminalUsage.Observed && !_mixedUsage.Observed && !_retiredDedicatedUsage
                    && ReadNullablePromptOnly(usage) is int prompt)
                    _nullablePromptOnly = prompt;
                else if (frame["choices"] is JsonArray { Count: > 0 })
                    _mixedUsage.Capture(usage, !_retiredMixedCompletion || hasChoiceEvidence || sawAccountingFinish);
                // After a stale dedicated snapshot, require a new terminal
                // report after the last output and its own observed finish.
                else if ((!_retiredDedicatedUsage && !_retiredMixedCompletion) || sawAccountingFinish)
                    _terminalUsage.Capture(usage);
            }
            if (frame["timings"] is JsonObject timings)
            {
                // A malformed cache field is not equivalent to an absent one.
                var timingEvidence = (JsonObject)timings.DeepClone();
                if (timings.TryGetPropertyValue("cache_n", out JsonNode? cacheNode))
                {
                    if (cacheNode is not JsonValue value || !value.TryGetValue(out int cache) || cache < 0)
                    {
                        _cacheTimingConflict = true;
                        timingEvidence.Remove("cache_n");
                        // Without a trustworthy cached prefix, prompt_n alone
                        // does not measure the total prompt.
                        timingEvidence.Remove("prompt_n");
                    }
                    else if (_timingCache is int prior && prior != cache)
                        _cacheTimingConflict = true;
                    else
                        _timingCache = cache;
                }

                // A timing-derived prompt must not infer a zero cached
                // prefix when another frame reports a positive cache count.
                if (!TryReadCount(timings, "prompt_n", out int? promptN))
                    _timingPromptInvalid = true;
                else if (promptN is int fresh)
                {
                    if (!timings.ContainsKey("cache_n"))
                        _timingPromptWithoutCache = true;
                    if ((long)fresh + (_timingCache ?? 0) > int.MaxValue)
                        _timingPromptInvalid = true;
                }
                if (!TryReadCount(timings, "predicted_n", out _))
                    _timingCompletionInvalid = true;

                // The shared parser emits rates and directional counts; a
                // standalone cache count can still constrain this round.
                if (ChatTokenUsageParser.TryParse(new JsonObject { ["timings"] = timingEvidence }.ToJsonString()) is { } rates)
                {
                    _timingPromptInvalid |= Conflicts(_reportedTimings?.PromptTokens, rates.PromptTokens);
                    _timingCompletionInvalid |= Conflicts(_reportedTimings?.CompletionTokens, rates.CompletionTokens);
                    _reportedTimings = ChatTokenUsageParser.Merge(_reportedTimings, rates);
                }
            }
            else if (frame["timings"] is not null)
                _cacheTimingConflict = true;
        }

        public ChatTokenUsage? GetUsage()
        {
            if (_unboundAccounting) return null;
            if (_nullablePromptOnly is int providerPrompt)
                return _invalidAccounting ? null : new ChatTokenUsage { PromptTokens = providerPrompt };
            var snapshot = _terminalUsage.Observed || _retiredDedicatedUsage ? _terminalUsage : _mixedUsage;
            ChatTokenUsage? timings = _reportedTimings;
            if (timings is not null)
                timings = timings with
                {
                    PromptTokens = _retiredDedicatedUsage || _timingPromptInvalid || _cacheTimingConflict
                        || (_timingPromptWithoutCache && _timingCache > 0) ? null : timings.PromptTokens,
                    CompletionTokens = _retiredDedicatedUsage || _retiredMixedCompletion || _timingCompletionInvalid
                        ? null : timings.CompletionTokens,
                    CachedPromptTokens = _retiredDedicatedUsage ? null : timings.CachedPromptTokens
                };
            ChatTokenUsage? usage = snapshot.ApplyTo(timings);
            if (usage == null) return null;
            if (_invalidAccounting)
                return usage with { PromptTokens = null, CompletionTokens = null, CachedPromptTokens = null };
            // Capture output at the provider frame, before textual tool repair
            // can consume content or local permissions can withhold a native call.
            // The aggregate cannot certify completion tokens for a round
            // that carried recognized output this adapter did not interpret.
            // A later clean usage snapshot does not erase the observation.
            if (_opaqueCompletion || ObservedGeneratedOutput && usage.CompletionTokens == 0)
                usage = usage with { CompletionTokens = null };
            // The input/cache columns depend on this same dispatched prompt.
            // A contradictory zero is unknown for this round, not a smaller sum.
            if (ObservedSentUserText && usage.PromptTokens == 0)
                usage = usage with { PromptTokens = null, CachedPromptTokens = null };
            if (_retiredDedicatedUsage)
                // No counters or cache from the older mixed/timing evidence
                // may fill missing fields in a replacement dedicated snapshot.
                return usage with { CachedPromptTokens = snapshot.CacheInvalid || usage.PromptTokens is null ? null : snapshot.Cache };

            // Validate each round before summing: another round's larger
            // prompt cannot make an out-of-range count look plausible.
            int? timingCache = _timingCache;
            int? explicitCache = snapshot.Cache;
            int? cache = explicitCache ?? timingCache;
            if (_cacheTimingConflict || _terminalUsage.CacheInvalid || snapshot.CacheInvalid
                || (_terminalUsage.Observed && (_mixedUsage.CacheInvalid
                    || (_mixedUsage.Cache is int mixed && cache is int selected && mixed != selected)))
                || (explicitCache is int stated && timingCache is int measured && stated != measured)
                || usage.PromptTokens is not int prompt || cache > prompt)
                cache = null;
            return usage with { CachedPromptTokens = cache };
        }

        private static int? ReadNullablePromptOnly(JsonNode node)
        {
            // An explicit null output or total is meaningful as omission
            // only in this isolated canonical terminal prompt-only shape.
            if (node is not JsonObject usage
                || !TryReadCount(usage, "prompt_tokens", out int? prompt) || prompt is not > 0
                || usage["completion_tokens"] is not null || usage["total_tokens"] is not null
                || (!usage.ContainsKey("completion_tokens") && !usage.ContainsKey("total_tokens"))
                || usage.Any(property => property.Key is not ("prompt_tokens" or "completion_tokens" or "total_tokens")))
                return null;
            return prompt;
        }

        private static bool Conflicts(int? first, int? second) => first.HasValue && second.HasValue && first != second;

        private static bool TryReadCount(JsonObject entry, string name, out int? count)
        {
            count = null;
            if (!entry.TryGetPropertyValue(name, out JsonNode? field)) return true;
            if (field is not JsonValue value || !value.TryGetValue(out int number) || number < 0) return false;
            count = number;
            return true;
        }

        private sealed class ExplicitUsageSnapshot
        {
            private ChatTokenUsage? _reportedUsage;
            private int? _reportedTotal;
            private int? _reportedReasoning;
            private bool _completionDetailsInvalid;
            private bool _invalid;

            public bool Observed { get; private set; }
            public int? Cache { get; private set; }
            public bool CacheInvalid => _invalid || _cacheInvalid;
            private bool _cacheInvalid;

            public void RetireCompletion()
            {
                if (_reportedUsage is not null)
                    _reportedUsage = _reportedUsage with { CompletionTokens = null };
                _reportedTotal = null; // No longer the same output; never constrain a new snapshot by this total.
                _reportedReasoning = null;
                _completionDetailsInvalid = false;
            }

            public void Capture(JsonNode node, bool acceptCompletion = true)
            {
                // A present, non-null report governs this phase even when it contains no counts.
                Observed = true;
                if (_invalid) return;
                try
                {
                    if (node is not JsonObject usage
                        || !TryReadCount(usage, "prompt_tokens", out int? prompt)
                        || !TryReadCount(usage, "completion_tokens", out int? completion)
                        || !TryReadCount(usage, "total_tokens", out int? total)
                        || Conflicts(_reportedUsage?.PromptTokens, prompt)
                        || Conflicts(_reportedUsage?.CompletionTokens, completion)
                        || Conflicts(_reportedTotal, total))
                    {
                        _invalid = true;
                        return;
                    }

                    CaptureCache(usage, prompt);
                    if (acceptCompletion) CaptureCompletionDetails(usage, completion);

                    // A role/empty indexed frame before a new finish cannot
                    // re-certify an output direction retired by later content.
                    if (!acceptCompletion)
                    {
                        completion = null;
                        total = null;
                    }
                    prompt ??= _reportedUsage?.PromptTokens;
                    completion ??= _reportedUsage?.CompletionTokens;
                    total ??= _reportedTotal;
                    long known = (long)(prompt ?? 0) + (completion ?? 0);
                    if (total is int reported && (known > reported
                        || (prompt.HasValue && completion.HasValue && known != reported)))
                    {
                        _invalid = true;
                        return;
                    }
                    if (prompt.HasValue || completion.HasValue)
                        _reportedUsage = new ChatTokenUsage { PromptTokens = prompt, CompletionTokens = completion };
                    _reportedTotal = total;
                }
                catch (ArgumentException) // Duplicate object members cannot certify usage.
                {
                    _invalid = true;
                }
            }

            private static readonly string[] CompletionDetailsField = ["completion_tokens_details"];
            private static readonly string[] OutputSubsetFields = ["reasoning_tokens", "audio_tokens", "rejected_prediction_tokens"];

            private void CaptureCompletionDetails(JsonObject usage, int? sameFrameCompletion)
            {
                if (_completionDetailsInvalid) return;
                if (usage.Any(property => ExternalChatTokenUsage.IsCaseAlias(property.Key, CompletionDetailsField)))
                {
                    _completionDetailsInvalid = true;
                    return;
                }
                if (usage["completion_tokens_details"] is not { } node) return;
                if (node is not JsonObject details
                    || details.Any(property => ExternalChatTokenUsage.IsCaseAlias(property.Key, OutputSubsetFields))
                    // Audio and rejected predictions are never relayed by this bridge.
                    || HasUnrelayedSubset(details, "audio_tokens")
                    || HasUnrelayedSubset(details, "rejected_prediction_tokens"))
                {
                    _completionDetailsInvalid = true;
                    return;
                }
                if (details["reasoning_tokens"] is null) return;
                // Reasoning is a subset of provider output, not an extra
                // count. A positive subset needs the total from its own report.
                if (!TryReadCount(details, "reasoning_tokens", out int? reasoning)
                    || (reasoning > 0 && (sameFrameCompletion is not int completion || reasoning > completion))
                    || Conflicts(_reportedReasoning, reasoning))
                    _completionDetailsInvalid = true;
                else
                    _reportedReasoning = reasoning;
            }

            private static bool HasUnrelayedSubset(JsonObject details, string field) =>
                details[field] is not null && (!TryReadCount(details, field, out int? count) || count != 0);

            private static readonly string[] CacheDetailsField = ["prompt_tokens_details"];
            private static readonly string[] CachedTokensField = ["cached_tokens"];

            private void CaptureCache(JsonObject usage, int? sameFramePrompt)
            {
                if (_cacheInvalid) return;
                // Case aliases cannot stand in for omission, which could
                // otherwise promote an ambiguous cache count from timings.
                if (usage.Any(property => ExternalChatTokenUsage.IsCaseAlias(property.Key, CacheDetailsField)))
                {
                    _cacheInvalid = true;
                    return;
                }
                if (!usage.TryGetPropertyValue("prompt_tokens_details", out JsonNode? node)) return;
                if (node is not JsonObject details
                    || details.Any(property => ExternalChatTokenUsage.IsCaseAlias(property.Key, CachedTokensField))
                    || !TryReadCount(details, "cached_tokens", out int? cache)
                    || (cache is int count && (sameFramePrompt is not int prompt || count > prompt
                        || Conflicts(Cache, count))))
                    _cacheInvalid = true;
                else if (cache.HasValue)
                    Cache = cache;
            }

            public ChatTokenUsage? ApplyTo(ChatTokenUsage? timings)
            {
                // A conflicting explicit count is unknown, not permission to
                // use another source. An explicit snapshot, even without a
                // total, cannot be completed by timing counters; independent
                // rates can remain.
                if (Observed && timings != null)
                    timings = timings with { PromptTokens = null, CompletionTokens = null,
                        CachedPromptTokens = _invalid ? null : timings.CachedPromptTokens };
                if (_invalid || _reportedUsage is null) return timings;
                ChatTokenUsage counts = _completionDetailsInvalid
                    ? _reportedUsage with { CompletionTokens = null } : _reportedUsage;
                return ChatTokenUsageParser.Merge(timings, counts);
            }
        }

        public StringBuilder Content { get; } = new();
        public StringBuilder Reasoning { get; } = new();
        public List<PendingToolCall> ToolCalls { get; } = new();
        public bool Failed;
        public bool Errored;
        public string? FailureMessage;
    }
}


// Accounting observes SSE event framing independently of the existing MCP
// text/tool line parser. Multiple data fields are conservatively non-accountable;
// this observer never dispatches text, completions, or tool calls.
internal sealed class McpUsageDispatchFence
{
    internal enum Dispatch { None, StandardSingleData, AmbiguousData }
    private int _dataFields;
    private bool _isMessage = true;

    internal bool HasPendingData => _dataFields > 0;
    internal bool IsPlainSingleData => _dataFields == 1 && _isMessage;

    internal Dispatch Observe(string physicallyTerminatedLine)
    {
        ReadOnlySpan<char> line = physicallyTerminatedLine;
        if (line.IsEmpty)
        {
            Dispatch dispatched = !HasPendingData ? Dispatch.None
                : IsPlainSingleData ? Dispatch.StandardSingleData : Dispatch.AmbiguousData;
            _dataFields = 0;
            _isMessage = true;
            return dispatched;
        }

        int colon = line.IndexOf(':');
        ReadOnlySpan<char> field = colon < 0 ? line : line[..colon];
        ReadOnlySpan<char> value = colon < 0 ? [] : line[(colon + 1)..];
        if (!value.IsEmpty && value[0] == ' ') value = value[1..];
        if (field.SequenceEqual("event")) _isMessage = value.IsEmpty || value.SequenceEqual("message");
        else if (field.SequenceEqual("data") && _dataFields < 2) _dataFields++;
        return Dispatch.None;
    }
}

// Exact round association for token counts and rates; not a provider routing or
// tool authorization policy. Dedicated and mixed-report legacy shapes are retained.
internal sealed class McpUsageIdentityFence
{
    internal readonly record struct Observation(bool HasChoice, bool Associated, bool Invalid, string? Id, string? Model = null);

    private static readonly string[] FrameEvidenceFields = ["id", "model", "choices", "usage", "timings"];
    private static readonly string[] ChoiceEvidenceFields = ["index", "delta", "finish_reason"];
    private static readonly string[] DeltaEvidenceFields = ["content", "reasoning_content", "tool_calls"];
    private static readonly string[] UsageEvidenceFields = ["prompt_tokens", "completion_tokens", "total_tokens"];
    private static readonly string[] TimingEvidenceFields =
        ["cache_n", "prompt_n", "predicted_n", "prompt_per_second", "predicted_per_second"];
    private string? _id;
    private string? _observedModel;
    private bool _sawIdless;
    private bool _sawChoice;
    private bool _ambiguous;

    internal bool CanPublish => _sawChoice && !_ambiguous;
    internal string? CompletionId => _id;
    internal string? ReportedModel => _observedModel;

    internal static Observation ReadFrame(JsonObject frame)
    {
        try
        {
            // Alias-only evidence is not omission. A contradictory second
            // identity, selection, or accounting snapshot cannot qualify a round.
            if (HasAliases(frame, FrameEvidenceFields) || HasAliases(frame["usage"], UsageEvidenceFields)
                || HasAliases(frame["timings"], TimingEvidenceFields))
                return new(false, false, true, null);

            bool choiceFrame = false;
            bool choiceEvidence = false;
            if (frame.TryGetPropertyValue("choices", out JsonNode? choices))
            {
                if (choices is not JsonArray rows || rows.Count > 1) return new(false, false, true, null);
                if (rows.Count == 1)
                {
                    if (rows[0] is not JsonObject choice
                        || HasAliases(choice, ChoiceEvidenceFields) || HasAliases(choice["delta"], DeltaEvidenceFields)
                        || choice.TryGetPropertyValue("index", out JsonNode? index)
                        && (index is not JsonValue number || !number.TryGetValue(out int exact) || exact != 0))
                        return new(false, false, true, null);
                    choiceFrame = true;
                    var delta = choice["delta"] as JsonObject;
                    choiceEvidence = NonemptyString(delta?["content"]) || NonemptyString(delta?["reasoning_content"])
                        || delta?["tool_calls"] is JsonArray { Count: > 0 }
                        || (choice["finish_reason"] is JsonValue end && end.TryGetValue(out string? reason)
                            && reason is "stop" or "length" or "tool_calls" or "content_filter" or "function_call");
                }
            }

            // A heartbeat with no choices or accounting fields does not
            // establish identity. A role-only choice binds identity but cannot
            // establish that a reply choice actually generated or finished.
            if (!choiceFrame && frame["usage"] is null && frame["timings"] is null) return default;

            // Some providers omit the optional model label or resolve the request's
            // alias to a canonical label. Only observed response labels must agree.
            string? model = null;
            if (frame.TryGetPropertyValue("model", out JsonNode? modelProperty)
                && (modelProperty is not JsonValue literalModel || !literalModel.TryGetValue(out model)
                    || model is not { Length: > 0 and <= 256 }
                    || model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
                return new(false, false, true, null);

            if (!frame.TryGetPropertyValue("id", out JsonNode? property))
                return new(choiceEvidence, true, false, null, model);
            if (property is not JsonValue value || !value.TryGetValue(out string? id)
                || id is not { Length: > 0 and <= 256 }
                || id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return new(false, false, true, null);
            return new(choiceEvidence, true, false, id, model);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // Invalid accounting material must not interrupt answer text.
            return new(false, false, true, null);
        }
    }

    private static bool HasAliases(JsonNode? node, string[] names) =>
        node is JsonObject fields && fields.Any(property => ExternalChatTokenUsage.IsCaseAlias(property.Key, names));

    private static bool NonemptyString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrEmpty(text);

    internal bool MatchesObserved(Observation frame) =>
        CanPublish && frame.Associated && !frame.Invalid
        && frame.Id is not null && string.Equals(frame.Id, _id, StringComparison.Ordinal)
        && frame.Model is not null && string.Equals(frame.Model, _observedModel, StringComparison.Ordinal);

    internal void Observe(Observation frame)
    {
        if (_ambiguous) return;
        if (frame.Invalid)
        {
            _ambiguous = true;
            return;
        }
        if (!frame.Associated) return;
        if (frame.Model is { } model)
        {
            if (_observedModel is not null && !string.Equals(_observedModel, model, StringComparison.Ordinal))
            {
                _ambiguous = true;
                return;
            }
            _observedModel = model;
        }
        _sawChoice |= frame.HasChoice;
        if (frame.Id is null)
        {
            _sawIdless = true;
            _ambiguous = _id is not null;
        }
        else
        {
            _ambiguous = _sawIdless || _id is not null && !string.Equals(_id, frame.Id, StringComparison.Ordinal);
            _id ??= frame.Id;
        }
    }
}

/// <summary>Bind the total to separate completion receipts on one admitted model route.</summary>
internal sealed class McpUsageAggregateScope
{
    private readonly HashSet<string> _observedCompletionIds = new(StringComparer.Ordinal);
    private string? _observedModel;
    internal bool CanPublish { get; private set; } = true;

    internal void Observe(string? completionId, string? reportedModel)
    {
        if (!CanPublish) return;
        // A missing label keeps older wire compatibility but never clears
        // earlier evidence. Do not equate reported and requested model aliases.
        if ((completionId is not null && !_observedCompletionIds.Add(completionId))
            || (reportedModel is not null && _observedModel is not null
                && !string.Equals(reportedModel, _observedModel, StringComparison.Ordinal)))
        {
            CanPublish = false;
            return;
        }
        _observedModel ??= reportedModel;
    }
}
