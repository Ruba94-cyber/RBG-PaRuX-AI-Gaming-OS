using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>A passive status read only. The return watcher remains the owner of the launch epoch and close decision.</summary>
internal static class PlayniteReturnObservation
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(8);

    internal static async Task<PlayniteStatusDto?> ReadAsync(
        Func<CancellationToken, Task<ServerBootstrap?>> readAlreadyRunning,
        HttpClient client, CancellationToken ct)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(ReadBudget);
        CancellationToken readToken = attempt.Token;
        try
        {
            readToken.ThrowIfCancellationRequested();
            ServerBootstrap? core = await readAlreadyRunning(readToken).ConfigureAwait(false);
            readToken.ThrowIfCancellationRequested();
            if (core is null) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get,
                core.Endpoint.TrimEnd('/') + "/api/v1/gaming/playnite/status?live=true");
            request.Headers.Add("X-PaRuX-Token", core.Token);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, readToken)
                .ConfigureAwait(false);
            readToken.ThrowIfCancellationRequested();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.NonValidated.Contains("Content-Range"))
                return null;
            await response.Content.LoadIntoBufferAsync(128 * 1024, readToken).ConfigureAwait(false);
            var result = await response.Content.ReadFromJsonAsync<PlayniteStatusDto>(Wire, readToken).ConfigureAwait(false);
            readToken.ThrowIfCancellationRequested();
            return result is { Component: not null, Session: not null, Settings: not null } ? result : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // An idle read timeout cannot confirm that any process exited.
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
    internal const int ForegroundResponseLimit = 128 * 1024;
    private static readonly TimeSpan ForegroundQueueBudget = TimeSpan.FromSeconds(1);

    internal static async Task<PlayniteStatusDto> ReadForegroundResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Headers.NonValidated.Contains("Content-Range") || response.Content.Headers.ContentEncoding.Count != 0)
            throw InvalidForegroundStatus();
        var body = await ReviewedAuditHttpBody.ReadAsync<JsonElement>(response, ForegroundResponseLimit, ct)
            .ConfigureAwait(false);
        return ParseForegroundStatus(body) ?? throw InvalidForegroundStatus();
    }

    internal static PlayniteStatusDto? ParseForegroundStatus(JsonElement root)
    {
        var component = ExactProperty(root, "component");
        var settings = ExactProperty(root, "settings");
        var session = ExactProperty(root, "session");
        if (!TryBoolean(component, "running", out bool componentRunning)
            || !TryBoolean(settings, "returnToPaRuXOnClose", out bool preference)
            || !TryBoolean(session, "playniteRunning", out bool running)
            || !TryBoolean(session, "paRuXLaunchedPlaynite", out bool owned)
            || !TryBoolean(session, "gameSessionActive", out bool game)
            || !TryBoolean(session, "processSnapshotUnavailable", out bool unavailable)
            || ExactProperty(session, "trackedProcessCount") is not { ValueKind: JsonValueKind.Number } processCount
            || !processCount.TryGetInt32(out int processes) || processes < 0
            || ExactProperty(session, "processObservationSequence") is not { ValueKind: JsonValueKind.Number } observation
            || !observation.TryGetInt64(out long sequence) || sequence <= 0
            || ExactProperty(session, "paRuXLaunchedClosedCounter") is not { ValueKind: JsonValueKind.Number } closed
            || !closed.TryGetInt64(out long counter) || counter < 0
            || ExactProperty(session, "launcherEpoch") is not { ValueKind: JsonValueKind.String } epoch
            || !epoch.TryGetGuid(out var identity) || identity == Guid.Empty
            || ExactProperty(session, "gameProcessName") is not { ValueKind: JsonValueKind.Null or JsonValueKind.String } processName)
            return null;

        return new()
        {
            Component = new() { Running = componentRunning },
            Settings = new() { ReturnToPaRuXOnClose = preference },
            Session = new()
            {
                PlayniteRunning = running, PaRuXLaunchedPlaynite = owned, GameSessionActive = game,
                ProcessSnapshotUnavailable = unavailable, TrackedProcessCount = processes,
                ProcessObservationSequence = sequence, PaRuXLaunchedClosedCounter = counter,
                LauncherEpoch = identity, GameProcessName = processName.GetString()
            }
        };
    }

    private static JsonElement ExactProperty(JsonElement parent, string required)
    {
        if (parent.ValueKind != JsonValueKind.Object) return default;
        JsonElement found = default;
        foreach (var member in parent.EnumerateObject())
        {
            if (!string.Equals(member.Name, required, StringComparison.OrdinalIgnoreCase)) continue;
            if (member.Name != required || found.ValueKind != JsonValueKind.Undefined) return default;
            found = member.Value;
        }
        return found;
    }

    private static bool TryBoolean(JsonElement parent, string name, out bool value)
    {
        value = false;
        var found = ExactProperty(parent, name);
        if (found.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = found.GetBoolean();
        return true;
    }

    private static LocalAiException InvalidForegroundStatus() => new("Playnite return status could not be confirmed.");

    internal static async Task<PlayniteReturnAdmission> QueueForegroundAsync(PlayniteReturnWitness witness,
        Func<Action, bool> tryEnqueue, Func<bool> scopeCurrent, Func<bool> admitForeground,
        TimeProvider clock, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!witness.IsFresh(clock)) return PlayniteReturnAdmission.Retry;
        var completion = new TaskCompletionSource<PlayniteReturnAdmission>(TaskCreationOptions.RunContinuationsAsynchronously);
        long enqueuedAt = clock.GetTimestamp();
        int admission = 0; // 0 pending, 1 retired, 2 committed on the UI thread
        bool FreshQueue()
        {
            long now = clock.GetTimestamp();
            return now >= enqueuedAt && clock.GetElapsedTime(enqueuedAt, now) <= ForegroundQueueBudget;
        }
        if (!tryEnqueue(() =>
        {
            try
            {
                if (ct.IsCancellationRequested || !witness.IsFresh(clock) || !FreshQueue() || !scopeCurrent()
                    || !witness.IsFresh(clock) || !FreshQueue() || ct.IsCancellationRequested
                    || Interlocked.CompareExchange(ref admission, 2, 0) != 0)
                {
                    completion.TrySetResult(PlayniteReturnAdmission.Retry);
                    return;
                }
                completion.TrySetResult(admitForeground() ? PlayniteReturnAdmission.Dispatched : PlayniteReturnAdmission.Retry);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A failed post-admission UI operation may have already moved
                // the window. Do not retry an uncertain native effect.
                completion.TrySetResult(Volatile.Read(ref admission) == 2
                    ? PlayniteReturnAdmission.Dispatched : PlayniteReturnAdmission.Retry);
            }
        })) return PlayniteReturnAdmission.Retry;

        try { return await completion.Task.WaitAsync(ForegroundQueueBudget, ct).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            return Interlocked.CompareExchange(ref admission, 1, 0) == 2
                ? PlayniteReturnAdmission.Dispatched : PlayniteReturnAdmission.Retry;
        }
        finally { Interlocked.CompareExchange(ref admission, 1, 0); }
    }
}
