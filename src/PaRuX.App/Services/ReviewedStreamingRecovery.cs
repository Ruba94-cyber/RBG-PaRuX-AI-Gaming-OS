using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed record ReviewedStreamingRecovery(WorkflowQueueIdentity Core, StreamingRecoveryObservation Observation)
{
    internal static async Task<ReviewedStreamingRecovery?> ReadAsync(CancellationToken ct)
    {
        if (PaRuXServerController.TryReadReviewedCoreIdentity() is not { } core) return null;
        return await ReadAsync(core, ct).ConfigureAwait(false);
    }

    private static async Task<ReviewedStreamingRecovery?> ReadAsync(WorkflowQueueIdentity core, CancellationToken ct)
    {
        if (!IsCurrentCore(core)) return null;
        StreamingRecoveryObservation? result = await SendAsync(core, HttpMethod.Get, null, ct).ConfigureAwait(false);
        return IsCurrentCore(core) && result is not null ? new(core, result) : null;
    }

    internal bool OwnsCurrentCore() => IsCurrentCore(Core);

    // Empty, refused, contradictory and retired replies remain unconfirmed. Never send a legacy Stop.
    internal async Task<StreamingRecoveryObservation?> StopAsync(Func<bool> ownsView, CancellationToken ct)
    {
        if (!ownsView() || !OwnsCurrentCore() || !Observation.CanStop) return null;
        StreamingRecoveryObservation? action = await SendAsync(Core, HttpMethod.Post,
            new StreamingRecoveryRequest(Observation.Revision), ct);
        if (!ownsView() || !OwnsCurrentCore() || action is null || action.Revision == Observation.Revision
            || action.State is not ("Idle" or "Failed") || action.Recovering) return null;

        var observed = await ReadAsync(Core, ct);
        return ownsView() && observed?.Observation == action ? action : null;
    }

    private static bool IsCurrentCore(WorkflowQueueIdentity core) =>
        PaRuXServerController.TryReadReviewedCoreIdentity() == core;

    private static async Task<StreamingRecoveryObservation?> SendAsync(WorkflowQueueIdentity core, HttpMethod verb,
        StreamingRecoveryRequest? request, CancellationToken ct)
    {
        try
        {
            return await MediaCheckpointsClient.SendReviewedAsync<StreamingRecoveryObservation>(core,
                StreamingRecoveryObservation.Route, request, ct, method: verb, maximumResponseBytes: 4096,
                timeout: verb == HttpMethod.Post ? TimeSpan.FromSeconds(35) : TimeSpan.FromSeconds(5),
                readResponse: ReadResponseAsync).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or LocalAiException or JsonException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<StreamingRecoveryObservation> ReadResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json"
            || response.Headers.NonValidated.Contains("Content-Range") || response.Content.Headers.NonValidated.Contains("Content-Range")
            || response.Content.Headers.ContentEncoding.Count != 0 || response.Headers.CacheControl?.NoStore != true)
            throw new LocalAiException("Core did not confirm the reviewed streaming recovery status.");
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(body);
        return Parse(document.RootElement) ?? throw new LocalAiException("Unconfirmed streaming recovery status.");
    }

    internal static StreamingRecoveryObservation? Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        Guid revision = Guid.Empty;
        string? state = null;
        bool? display = null, owned = null, recovering = null;
        foreach (var field in body.EnumerateObject())
        {
            switch (field.Name)
            {
                case "revision" when revision == Guid.Empty && field.Value.ValueKind == JsonValueKind.String
                    && field.Value.TryGetGuid(out var received) && received != Guid.Empty: revision = received; break;
                case "state" when state is null && field.Value.ValueKind == JsonValueKind.String: state = field.Value.GetString(); break;
                case "displayRestorePending" when display is null && IsBoolean(field.Value): display = field.Value.GetBoolean(); break;
                case "ownedCleanupPending" when owned is null && IsBoolean(field.Value): owned = field.Value.GetBoolean(); break;
                case "recovering" when recovering is null && IsBoolean(field.Value): recovering = field.Value.GetBoolean(); break;
                default: return null;
            }
        }
        if (state is null || display is null || owned is null || recovering is null) return null;
        var observation = new StreamingRecoveryObservation(revision, state, display.Value, owned.Value, recovering.Value);
        return observation.IsKnown ? observation : null;
    }

    private static bool IsBoolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False;
}
